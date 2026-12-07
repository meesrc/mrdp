using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Mrdp
{
    // Makes the build a single, copy-anywhere exe: sqlite3.dll is embedded as a resource and unpacked +
    // loaded at startup, so [DllImport("sqlite3.dll")] resolves even when no loose dll sits next to the
    // exe. (mstscax/bcrypt/crypt32 are part of Windows, so the only thing we must carry is sqlite3.)
    internal static class NativeLibs
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        public static void EnsureSqlite()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

                // If a loose sqlite3.dll already sits beside the exe, the default loader finds it — done.
                if (File.Exists(Path.Combine(exeDir, "sqlite3.dll"))) return;

                var asm = Assembly.GetExecutingAssembly();
                string res = asm.GetManifestResourceNames()
                                .FirstOrDefault(n => n.EndsWith("sqlite3.dll", StringComparison.OrdinalIgnoreCase));
                if (res == null) return;  // not embedded → fall back to OS search

                // Unpack to a stable per-user cache and preload by full path; once loaded, the bare-name
                // DllImport binds to this already-resident module.
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mrdp", "native");
                Directory.CreateDirectory(dir);
                string target = Path.Combine(dir, "sqlite3.dll");

                using (Stream s = asm.GetManifestResourceStream(res))
                {
                    if (!File.Exists(target) || new FileInfo(target).Length != s.Length)
                    {
                        // NEVER write straight to `target`: File.Create truncates it to 0 first, so a second
                        // instance starting in that window sees a half-written file, decides it's stale, fails
                        // to open it (we hold it), swallows the IOException and then LoadLibrary's the partial
                        // dll — which fails, and the bare-name DllImport later dies with DllNotFoundException.
                        // Write a private temp copy, then swap it in; the file only ever appears complete.
                        string tmp = Path.Combine(dir, "sqlite3." + Guid.NewGuid().ToString("N") + ".tmp");
                        try
                        {
                            using (var f = File.Create(tmp)) s.CopyTo(f);
                            try { File.Delete(target); } catch { }   // may be loaded by another instance
                            try { File.Move(tmp, target); }
                            catch { target = tmp; tmp = null; }      // couldn't swap → load our own copy instead
                        }
                        catch { }
                        // Only reached when the swap succeeded (tmp is gone) or the write failed outright.
                        if (tmp != null) { try { File.Delete(tmp); } catch { } }
                    }
                }
                LoadLibrary(target);   // failure → fall through to the OS search; Program.Main reports it cleanly
            }
            catch { /* leave it to the default DllImport search; Db.Open will surface a clean error */ }
        }
    }
}
