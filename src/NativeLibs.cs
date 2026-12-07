using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Mrdp
{
    // Makes the build a single, copy-anywhere exe for x86, x64 AND ARM64: the exe is AnyCPU, and one
    // gzip-compressed sqlite3.dll per architecture is embedded as a resource (lib\<arch>\sqlite3.dll.gz).
    // At startup the one matching THIS process is unpacked and preloaded by full path, so the bare-name
    // [DllImport("sqlite3.dll")] binds to it. (mstscax/bcrypt/crypt32 ship with Windows in every
    // architecture, so sqlite3 is the only native library we must carry.)
    internal static class NativeLibs
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        public static void EnsureSqlite()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                string[] names = asm.GetManifestResourceNames();
                // Try the architecture this process reports first, then the others: a wrong-architecture dll
                // simply fails LoadLibrary (ERROR_BAD_EXE_FORMAT), so the fallback can never load a bad match.
                foreach (string arch in Candidates())
                {
                    string res = names.FirstOrDefault(n => n.EndsWith("." + arch + ".sqlite3.dll.gz", StringComparison.OrdinalIgnoreCase));
                    if (res == null) continue;
                    string path = Unpack(asm, res, arch);
                    if (path != null && LoadLibrary(path) != IntPtr.Zero) return;
                }
            }
            catch { /* leave it to the default DllImport search; Program.Main surfaces a clean error */ }
        }

        private static IEnumerable<string> Candidates()
        {
            if (IntPtr.Size == 4) return new[] { "x86" };   // .NET Framework has no 32-bit ARM
            string first = "x64";
            try { if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64) first = "arm64"; } catch { }
            return first == "arm64" ? new[] { "arm64", "x64" } : new[] { "x64", "arm64" };
        }

        // Unpack to %LOCALAPPDATA%\mrdp\native\<arch>-<hash>\sqlite3.dll. The folder is keyed by the resource
        // CONTENT, so a new sqlite version never overwrites a dll an older running instance still has loaded,
        // and a file that already exists with the right size is the right file. The file must be NAMED
        // sqlite3.dll — the DllImport binds by module base name — so a lost race never falls back to loading a
        // differently-named temp file; it uses a private subfolder instead.
        private static string Unpack(Assembly asm, string res, string arch)
        {
            byte[] gz;
            using (Stream s = asm.GetManifestResourceStream(res))
            using (var ms = new MemoryStream()) { s.CopyTo(ms); gz = ms.ToArray(); }
            string tag;
            using (var sha = SHA256.Create())
                tag = BitConverter.ToString(sha.ComputeHash(gz), 0, 4).Replace("-", "").ToLowerInvariant();
            byte[] raw;
            using (var z = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress))
            using (var ms = new MemoryStream()) { z.CopyTo(ms); raw = ms.ToArray(); }

            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                      "mrdp", "native", arch + "-" + tag);
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, "sqlite3.dll");
            if (IsComplete(target, raw.Length)) return target;

            // Write a private temp copy, then swap it in, so the file only ever appears complete: another
            // instance starting mid-write must never see (and LoadLibrary) a truncated dll.
            string tmp = Path.Combine(dir, "sqlite3." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(tmp, raw);
            try { File.Move(tmp, target); return target; }
            catch
            {
                // Typically another instance won the race and the target is now complete.
                if (IsComplete(target, raw.Length)) { TryDelete(tmp); return target; }
                TryDelete(tmp);
                string own = Path.Combine(dir, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(own);
                string alt = Path.Combine(own, "sqlite3.dll");
                File.WriteAllBytes(alt, raw);
                return alt;
            }
        }

        private static bool IsComplete(string path, long len)
        {
            try { return File.Exists(path) && new FileInfo(path).Length == len; } catch { return false; }
        }

        private static void TryDelete(string path) { try { File.Delete(path); } catch { } }
    }
}
