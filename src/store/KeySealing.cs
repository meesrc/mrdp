using System.Security.Cryptography;

namespace Mrdp.Store
{
    // DEK machine-unsealing via DPAPI (CryptUnprotectData, current-user scope). Read-only: used only to
    // open the legacy no-password `dek_v2` form, which is then migrated to the portable obf1$ form on open.
    internal static class KeySealing
    {
        public static byte[] UnsealMachine(byte[] sealedBlob)
        {
            try { return ProtectedData.Unprotect(sealedBlob, null, DataProtectionScope.CurrentUser); }
            catch { return null; }
        }
    }
}
