using System;
using System.Runtime.InteropServices;

namespace Mrdp.Store
{
    // AES-256-GCM via Windows CNG (bcrypt.dll). .NET Framework 4.8 has no System.Security.Cryptography.AesGcm
    // (that arrived in .NET Core 3 / .NET 5), so we drive the OS primitive directly. The byte layout this
    // produces — separate ciphertext + 16-byte tag — is what the `v2:` on-disk format is built on.
    internal static class BCryptGcm
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO
        {
            public int cbSize;
            public int dwInfoVersion;
            public IntPtr pbNonce; public int cbNonce;
            public IntPtr pbAuthData; public int cbAuthData;
            public IntPtr pbTag; public int cbTag;
            public IntPtr pbMacContext; public int cbMacContext;
            public int cbAAD;
            public long cbData;
            public int dwFlags;
        }

        private const int BCRYPT_AUTH_MODE_INFO_VERSION = 1;
        private const uint STATUS_SUCCESS = 0;

        // BCrypt string params are LPCWSTR — must marshal as Unicode, or "AES"/"ChainingMode" arrive garbled.
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        private static extern uint BCryptOpenAlgorithmProvider(out IntPtr phAlgorithm, string pszAlgId, string pszImplementation, int dwFlags);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptCloseAlgorithmProvider(IntPtr hAlgorithm, int dwFlags);
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        private static extern uint BCryptSetProperty(IntPtr hObject, string pszProperty, byte[] pbInput, int cbInput, int dwFlags);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptGenerateSymmetricKey(IntPtr hAlgorithm, out IntPtr phKey, IntPtr pbKeyObject, int cbKeyObject, byte[] pbSecret, int cbSecret, int dwFlags);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptDestroyKey(IntPtr hKey);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptEncrypt(IntPtr hKey, byte[] pbInput, int cbInput, ref BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO pPaddingInfo, byte[] pbIV, int cbIV, byte[] pbOutput, int cbOutput, out int pcbResult, int dwFlags);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptDecrypt(IntPtr hKey, byte[] pbInput, int cbInput, ref BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO pPaddingInfo, byte[] pbIV, int cbIV, byte[] pbOutput, int cbOutput, out int pcbResult, int dwFlags);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptDeriveKeyPBKDF2(IntPtr hPrf, byte[] pbPassword, int cbPassword, byte[] pbSalt, int cbSalt, ulong cIterations, byte[] pbDerivedKey, int cbDerivedKey, int dwFlags);
        private const int BCRYPT_ALG_HANDLE_HMAC_FLAG = 0x00000008;

        // PBKDF2-HMAC-SHA256 via CNG. Native, ~3x faster than .NET Framework's managed Rfc2898DeriveBytes for
        // SHA256 (~950ms vs ~3.1s for 600k iters), and byte-identical output — so password-wrapped DEKs stay
        // compatible with existing databases.
        public static byte[] Pbkdf2Sha256(string password, byte[] salt, int iters, int dkLen)
        {
            IntPtr hAlg;
            if (BCryptOpenAlgorithmProvider(out hAlg, "SHA256", null, BCRYPT_ALG_HANDLE_HMAC_FLAG) != STATUS_SUCCESS)
                throw new InvalidOperationException("BCryptOpenAlgorithmProvider(SHA256/HMAC) failed");
            try
            {
                byte[] pw = System.Text.Encoding.UTF8.GetBytes(password);
                byte[] dk = new byte[dkLen];
                uint s = BCryptDeriveKeyPBKDF2(hAlg, pw, pw.Length, salt, salt.Length, (ulong)iters, dk, dkLen, 0);
                if (s != STATUS_SUCCESS) throw new InvalidOperationException("BCryptDeriveKeyPBKDF2 failed: 0x" + s.ToString("X8"));
                return dk;
            }
            finally { BCryptCloseAlgorithmProvider(hAlg, 0); }
        }

        private static IntPtr OpenAesGcm()
        {
            IntPtr hAlg;
            if (BCryptOpenAlgorithmProvider(out hAlg, "AES", null, 0) != STATUS_SUCCESS)
                throw new InvalidOperationException("BCryptOpenAlgorithmProvider(AES) failed");
            byte[] gcm = System.Text.Encoding.Unicode.GetBytes("ChainingModeGCM\0");
            if (BCryptSetProperty(hAlg, "ChainingMode", gcm, gcm.Length, 0) != STATUS_SUCCESS)
            {
                BCryptCloseAlgorithmProvider(hAlg, 0);
                throw new InvalidOperationException("BCryptSetProperty(GCM) failed");
            }
            return hAlg;
        }

        // Returns ciphertext (same length as plain); `tag` receives the 16-byte GCM auth tag.
        public static byte[] Encrypt(byte[] key, byte[] nonce, byte[] plain, out byte[] tag)
        {
            tag = new byte[16];
            byte[] ct = new byte[plain.Length];
            IntPtr hAlg = IntPtr.Zero, hKey = IntPtr.Zero;
            GCHandle nh = default(GCHandle), th = default(GCHandle);
            try
            {
                hAlg = OpenAesGcm();
                if (BCryptGenerateSymmetricKey(hAlg, out hKey, IntPtr.Zero, 0, key, key.Length, 0) != STATUS_SUCCESS)
                    throw new InvalidOperationException("BCryptGenerateSymmetricKey failed");
                nh = GCHandle.Alloc(nonce, GCHandleType.Pinned);
                th = GCHandle.Alloc(tag, GCHandleType.Pinned);
                var info = new BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO
                {
                    cbSize = Marshal.SizeOf(typeof(BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO)),
                    dwInfoVersion = BCRYPT_AUTH_MODE_INFO_VERSION,
                    pbNonce = nh.AddrOfPinnedObject(), cbNonce = nonce.Length,
                    pbTag = th.AddrOfPinnedObject(), cbTag = tag.Length
                };
                int written;
                byte[] input = plain.Length == 0 ? new byte[0] : plain;
                uint s = BCryptEncrypt(hKey, input, input.Length, ref info, null, 0, ct, ct.Length, out written, 0);
                if (s != STATUS_SUCCESS) throw new InvalidOperationException("BCryptEncrypt failed: 0x" + s.ToString("X8"));
                return ct;
            }
            finally
            {
                if (nh.IsAllocated) nh.Free();
                if (th.IsAllocated) th.Free();
                if (hKey != IntPtr.Zero) BCryptDestroyKey(hKey);
                if (hAlg != IntPtr.Zero) BCryptCloseAlgorithmProvider(hAlg, 0);
            }
        }

        // Returns plaintext, or null if authentication fails (wrong key / tampered data / bad tag).
        public static byte[] Decrypt(byte[] key, byte[] nonce, byte[] cipher, byte[] tag)
        {
            byte[] pt = new byte[cipher.Length];
            IntPtr hAlg = IntPtr.Zero, hKey = IntPtr.Zero;
            GCHandle nh = default(GCHandle), th = default(GCHandle);
            try
            {
                hAlg = OpenAesGcm();
                if (BCryptGenerateSymmetricKey(hAlg, out hKey, IntPtr.Zero, 0, key, key.Length, 0) != STATUS_SUCCESS)
                    return null;
                nh = GCHandle.Alloc(nonce, GCHandleType.Pinned);
                th = GCHandle.Alloc(tag, GCHandleType.Pinned);
                var info = new BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO
                {
                    cbSize = Marshal.SizeOf(typeof(BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO)),
                    dwInfoVersion = BCRYPT_AUTH_MODE_INFO_VERSION,
                    pbNonce = nh.AddrOfPinnedObject(), cbNonce = nonce.Length,
                    pbTag = th.AddrOfPinnedObject(), cbTag = tag.Length
                };
                int written;
                byte[] input = cipher.Length == 0 ? new byte[0] : cipher;
                uint s = BCryptDecrypt(hKey, input, input.Length, ref info, null, 0, pt, pt.Length, out written, 0);
                if (s != STATUS_SUCCESS) return null;   // STATUS_AUTH_TAG_MISMATCH (0xC000A002) etc.
                if (written != pt.Length) Array.Resize(ref pt, written);
                return pt;
            }
            finally
            {
                if (nh.IsAllocated) nh.Free();
                if (th.IsAllocated) th.Free();
                if (hKey != IntPtr.Zero) BCryptDestroyKey(hKey);
                if (hAlg != IntPtr.Zero) BCryptCloseAlgorithmProvider(hAlg, 0);
            }
        }
    }
}
