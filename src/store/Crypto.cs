using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Mrdp.Store
{
    // Portable `v2:` credential-at-rest encryption. The exact wire formats:
    //   field cipher : "v2:" + hex(nonce[12] || AES-256-GCM(ct || tag[16]))
    //   DEK wrap     : "pbkdf2-sha256$<iters>$<salt_hex>$<nonce+ct+tag_hex>"
    //   obfuscation  : "obf1$" + hex(nonce[12] || AES-256-GCM(dek || tag[16])) under a fixed public key
    // All hex is lowercase; these formats define the on-disk layout the DB depends on, so don't change them.
    internal static class Crypto
    {
        public const int Pbkdf2Iters = 600000;
        public const string V2Prefix = "v2:";
        private const string ObfPrefix = "obf1$";
        private const int NonceLen = 12;
        private const int TagLen = 16;
        private const int KeyLen = 32;

        // Fixed, PUBLIC obfuscation key, derived as SHA-256 of a constant label (gives the exact 32 bytes
        // AES-256 needs, regardless of label length). NOT a secret — it only provides the "no password but
        // still portable" wrapping of the DEK; real protection requires a launch password. The label must
        // stay constant: changing it makes every existing obf1$-wrapped DB un-openable.
        private static readonly byte[] ObfKey = DeriveObfKey();
        private static byte[] DeriveObfKey()
        {
            using (var sha = SHA256.Create())
                return sha.ComputeHash(Encoding.ASCII.GetBytes("rdp-obfuscation-dek-wrap-key"));
        }

        private static readonly RNGCryptoServiceProvider Rng = new RNGCryptoServiceProvider();

        public static byte[] RandomBytes(int n)
        {
            var b = new byte[n];
            if (n > 0) Rng.GetBytes(b);
            return b;
        }

        public static string ToHex(byte[] bytes)
        {
            const string d = "0123456789abcdef";
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) { sb.Append(d[b >> 4]); sb.Append(d[b & 0x0f]); }
            return sb.ToString();
        }

        public static byte[] FromHex(string s)
        {
            if (s == null || (s.Length % 2) != 0) return null;
            Func<char, int> nib = c =>
            {
                if (c >= '0' && c <= '9') return c - '0';
                if (c >= 'a' && c <= 'f') return c - 'a' + 10;
                if (c >= 'A' && c <= 'F') return c - 'A' + 10;
                return -1;
            };
            var outp = new byte[s.Length / 2];
            for (int i = 0; i < s.Length; i += 2)
            {
                int hi = nib(s[i]), lo = nib(s[i + 1]);
                if (hi < 0 || lo < 0) return null;
                outp[i / 2] = (byte)((hi << 4) | lo);
            }
            return outp;
        }

        // AES-256-GCM. seal -> nonce(12) || ciphertext || tag(16); open reverses it (null on auth fail).
        public static byte[] AeadSeal(byte[] key, byte[] plain, byte[] nonce12)
        {
            if (key.Length != KeyLen || nonce12.Length != NonceLen) return null;
            byte[] tag;
            byte[] ct = BCryptGcm.Encrypt(key, nonce12, plain, out tag);
            var outp = new byte[NonceLen + ct.Length + TagLen];
            Buffer.BlockCopy(nonce12, 0, outp, 0, NonceLen);
            Buffer.BlockCopy(ct, 0, outp, NonceLen, ct.Length);
            Buffer.BlockCopy(tag, 0, outp, NonceLen + ct.Length, TagLen);
            return outp;
        }

        public static byte[] AeadOpen(byte[] key, byte[] blob)
        {
            if (key.Length != KeyLen || blob.Length < NonceLen + TagLen) return null;
            var nonce = new byte[NonceLen];
            int ctLen = blob.Length - NonceLen - TagLen;
            var ct = new byte[ctLen];
            var tag = new byte[TagLen];
            Buffer.BlockCopy(blob, 0, nonce, 0, NonceLen);
            Buffer.BlockCopy(blob, NonceLen, ct, 0, ctLen);
            Buffer.BlockCopy(blob, NonceLen + ctLen, tag, 0, TagLen);
            return BCryptGcm.Decrypt(key, nonce, ct, tag);
        }

        // Field-level helpers operating on UTF-8 text under a 32-byte DEK.
        public static string V2Encrypt(byte[] dek, string plain)
        {
            byte[] nonce = RandomBytes(NonceLen);
            byte[] blob = AeadSeal(dek, Encoding.UTF8.GetBytes(plain), nonce);
            if (blob != null) return V2Prefix + ToHex(blob);
            return plain;  // never lose the value (only on an impossible crypto failure)
        }

        // Decode a "v2:<hex>" value. Returns empty string on any failure (lenient reads — never throws).
        public static string V2Decrypt(byte[] dek, string stored)
        {
            if (stored == null || !stored.StartsWith(V2Prefix)) return "";
            byte[] blob = FromHex(stored.Substring(V2Prefix.Length));
            if (blob == null) return "";
            byte[] plain = AeadOpen(dek, blob);
            return plain == null ? "" : Encoding.UTF8.GetString(plain);
        }

        public static string ObfuscateDek(byte[] dek)
        {
            byte[] nonce = RandomBytes(NonceLen);
            byte[] blob = AeadSeal(ObfKey, dek, nonce);
            return blob != null ? ObfPrefix + ToHex(blob) : "";
        }

        public static byte[] DeobfuscateDek(string stored)
        {
            if (stored == null || !stored.StartsWith(ObfPrefix)) return null;
            byte[] blob = FromHex(stored.Substring(ObfPrefix.Length));
            if (blob == null) return null;
            byte[] dek = AeadOpen(ObfKey, blob);
            return (dek != null && dek.Length == KeyLen) ? dek : null;
        }

        public static byte[] Pbkdf2Key(string password, byte[] salt, int iters)
        {
            // Prefer CNG (native, ~3x faster); fall back to the managed KDF if CNG is unavailable. Both
            // produce identical PBKDF2-SHA256 output, so the result is the same either way.
            try { return BCryptGcm.Pbkdf2Sha256(password, salt, iters, KeyLen); }
            catch
            {
                using (var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password), salt, iters, HashAlgorithmName.SHA256))
                    return kdf.GetBytes(KeyLen);
            }
        }

        public static string WrapDekPw(byte[] dek, string password)
        {
            byte[] salt = RandomBytes(16);
            byte[] nonce = RandomBytes(NonceLen);
            byte[] key = Pbkdf2Key(password, salt, Pbkdf2Iters);
            byte[] wrap = AeadSeal(key, dek, nonce);
            if (wrap == null) return null;
            return "pbkdf2-sha256$" + Pbkdf2Iters + "$" + ToHex(salt) + "$" + ToHex(wrap);
        }

        public static byte[] UnwrapDekPw(string blob, string password)
        {
            if (blob == null) return null;
            string[] parts = blob.Split('$');
            if (parts.Length != 4 || parts[0] != "pbkdf2-sha256") return null;
            int iters;
            if (!int.TryParse(parts[1], out iters) || iters <= 0) return null;
            byte[] salt = FromHex(parts[2]);
            byte[] wrap = FromHex(parts[3]);
            if (salt == null || wrap == null) return null;
            byte[] key = Pbkdf2Key(password, salt, iters);
            byte[] dek = AeadOpen(key, wrap);
            return (dek != null && dek.Length == KeyLen) ? dek : null;
        }
    }
}
