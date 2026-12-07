using System;
using System.IO;
using System.Windows.Forms;
using Mrdp.Launcher;
using Mrdp.Session;
using Mrdp.Store;

namespace Mrdp
{
    internal static class Program
    {
        // Per-thread DPI awareness override (Win10 1607+): windows created while the thread context is
        // UNAWARE get classic DPI virtualization (96-DPI layout, DWM bitmap stretch) even though the
        // manifest declares PerMonitorV2 for the process. Used by --session --nodpi (see Main).
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
        private static readonly IntPtr DPI_AWARENESS_CONTEXT_UNAWARE = new IntPtr(-1);

        private static string AppDir => Path.GetDirectoryName(Application.ExecutablePath);

        // Portable by default: DB lives in <exe>\data so copying the folder carries the connections.
        // If the exe sits somewhere read-only (e.g. Program Files), fall back to %LOCALAPPDATA%\mrdp\data.
        private static string ResolveDbPath()
        {
            string beside = Path.Combine(AppDir, "data");
            try
            {
                Directory.CreateDirectory(beside);
                string probe = Path.Combine(beside, ".write_test");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return Path.Combine(beside, "connections.db");
            }
            catch
            {
                string la = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mrdp", "data");
                Directory.CreateDirectory(la);
                return Path.Combine(la, "connections.db");
            }
        }

        // Single-executable dispatch (self-respawn process isolation):
        //   mrdp                       → launcher (connection manager)
        //   mrdp --session <args...>   → one RDP session window (child process)
        [STAThread]
        private static int Main(string[] argv)
        {
            // Only ONE launcher per logon session; a second launch brings the running one forward and exits.
            // Session children and --selftest are exempt (many RDP windows may be open at once). Checked first,
            // before any work, so the duplicate exits instantly.
            bool isLauncher = argv.Length == 0 || (argv[0] != "--session" && argv[0] != "--selftest");
            if (isLauncher && !SingleInstance.Acquire()) return 0;

            // unpack/load embedded sqlite3.dll → single-file portable. Skipped for --session: the session
            // child never opens the DB, so loading the dll there is pure waste (per-session memory + startup).
            if (argv.Length == 0 || argv[0] != "--session")
                NativeLibs.EnsureSqlite();

            // The mode switch is argv[0] ONLY. Scanning the whole argv let a *value* trip it: a connection
            // named "--selftest" is spawned as `--session … --name "--selftest" …`, and the child would run
            // the headless self test and exit instead of opening its session window.
            if (argv.Length > 0 && argv[0] == "--selftest")
                return SelfTest.Run();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) =>
                MessageBox.Show(e.Exception.ToString(), "mrdp — 未处理异常", MessageBoxButtons.OK, MessageBoxIcon.Error);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                MessageBox.Show(e.ExceptionObject.ToString(), "mrdp — 致命错误", MessageBoxButtons.OK, MessageBoxIcon.Error);

            if (argv.Length > 0 && argv[0] == "--session")
            {
                var sa = SessionArgs.FromCommandLine(argv);
                // --log is parsed in the same single pass as everything else, so a *value* can't trip it
                // either (a connection named "--log" is consumed by its own --name key).
                Log.Enabled = sa.LogEnabled;
                // The DPI compat shim (__COMPAT_LAYER=DPIUNAWARE, set by the launcher for 自适应DPI-off
                // sessions) already applied to THIS process at creation; clear the variable so precmd
                // children don't inherit it (a GUI tool started by precmd would go needlessly blurry).
                Environment.SetEnvironmentVariable("__COMPAT_LAYER", null);
                // Belt-and-suspenders for the 100%拉伸 mode: also flip the UI thread to DPI-unaware in
                // case the shim didn't apply (e.g. compat engine disabled by policy). With the shim
                // active this is a no-op; alone it still virtualizes every window created on this
                // thread — GetDpiForWindow reports 96, no scale is pushed, the connect resolution is
                // physical÷scale automatically, and DWM stretches the window (mRemoteNG-style; the
                // launcher stays PerMonitorV2-crisp). Win10 1607+ API — on failure we quietly stay
                // PMv2, which degrades to "remote 100%, crisp but small", never breaks the session.
                if (sa.DpiMode == Store.ConnectionRecord.DpiMode100Stretch)
                    try { SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_UNAWARE); } catch { }
                return SessionForm.Run(sa);
            }

            SingleInstance.Listen();   // answer "come forward" from later launches (unlock gate included)

            string dbPath = ResolveDbPath();
            Db db;
            // sqlite3.dll can fail to load (unpack race lost, %LOCALAPPDATA% locked down, …). That surfaces
            // as a DllNotFoundException out of the very first P/Invoke — catch it here so the user gets a
            // readable message instead of the raw "致命错误" stack dump.
            try { db = Db.Open(dbPath); }
            catch (Exception ex)
            {
                MessageBox.Show("无法加载 SQLite 引擎:\n" + ex.Message, "mrdp", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            if (db == null)
            {
                MessageBox.Show("无法打开数据库:\n" + dbPath, "mrdp", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            Log.Enabled = db.LoggingEnabled();   // opt-in; default off

            // Launch-password gate: locked DBs must be unlocked before the manager opens.
            if (db.LaunchPasswordEnabled())
            {
                using (var u = new UnlockForm(db))
                    if (u.ShowDialog() != DialogResult.OK) return 0;
            }

            // Refuse to run keyless. In no-password mode the DEK can fail to load (corrupted dek_v2_obf, or a
            // legacy DPAPI-sealed DB copied to another machine/user) without tripping the unlock gate above.
            // Opening the manager anyway would show every field blank, and one 保存 would overwrite good
            // ciphertext with "" (or store new secrets in plaintext) — refuse instead of destroying data.
            if (!db.IsUnlocked)
            {
                MessageBox.Show("无法加载数据库加密密钥，已保存的连接信息暂时无法解密。\n\n"
                    + "为避免损坏数据，程序将退出。\n数据库: " + dbPath,
                    "mrdp", MessageBoxButtons.OK, MessageBoxIcon.Error);
                db.Dispose();
                return 1;
            }

            Application.Run(new LauncherForm(db));
            db.Dispose();
            SingleInstance.Release();   // early-return paths above just exit; the OS drops the mutex with the process
            return 0;
        }
    }
}
