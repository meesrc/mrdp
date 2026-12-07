using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;

namespace Mrdp
{
    // Tiny append-only logger. Writes mrdp.log next to the exe (or %LOCALAPPDATA%\mrdp\ if that's read-only).
    // Both the launcher and the session children write here so a failed connect leaves a trail to read.
    internal static class Log
    {
        private static readonly object Gate = new object();
        private static string _path;

        // Off by default — logging is opt-in via the settings checkbox (persisted in app_meta, and passed to
        // session children with --log). When false, Line() is a no-op so no mrdp.log is created or written.
        public static bool Enabled;

        public static string PathOf()
        {
            if (_path != null) return _path;
            string p = null;
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string cand = Path.Combine(dir, "mrdp.log");
                // Probe with the SAME sharing mode Line() writes with. File.AppendAllText asks for
                // FileShare.Read, which collides with another mrdp process mid-write — the probe would then
                // fail and this process would silently log to %LOCALAPPDATA% for its whole lifetime (_path
                // is cached), scattering one session's trail across two files.
                using (new FileStream(cand, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { }
                p = cand;
            }
            catch { }
            if (p == null)
            {
                try
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mrdp");
                    Directory.CreateDirectory(dir);
                    p = Path.Combine(dir, "mrdp.log");
                }
                catch { p = Path.Combine(Path.GetTempPath(), "mrdp.log"); }
            }
            _path = p;
            return _path;
        }

        public static void Line(string s)
        {
            if (!Enabled) return;
            try
            {
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  [pid " +
                              Process.GetCurrentProcess().Id + "]  " + s + Environment.NewLine;
                byte[] bytes = Encoding.UTF8.GetBytes(line);
                // The launcher and every session child append to the SAME file. File.AppendAllText opens with
                // FileShare.Read, so concurrent writers hit a sharing violation that the outer catch swallowed
                // — lines vanished from the one artifact we debug with. FileShare.ReadWrite lets them coexist
                // (FileMode.Append writes are atomic at this size); the retry covers the remaining slivers.
                // The lock only orders writers inside this process; the share mode handles the other processes.
                lock (Gate)
                    for (int i = 0; ; i++)
                    {
                        try
                        {
                            using (var fs = new FileStream(PathOf(), FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                            {
                                // Keep the UTF-8 BOM the old File.AppendAllText(…, Encoding.UTF8) wrote on
                                // creation — without it editors read this Chinese-heavy log as ANSI mojibake.
                                if (fs.Length == 0) { var bom = Encoding.UTF8.GetPreamble(); fs.Write(bom, 0, bom.Length); }
                                fs.Write(bytes, 0, bytes.Length);
                            }
                            return;
                        }
                        catch (IOException) when (i < 4) { System.Threading.Thread.Sleep(15); }
                    }
            }
            catch { }
        }
    }
}
