using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Mrdp
{
    // One LAUNCHER per logon session. Session children (--session) and --selftest never take part: any number
    // of RDP windows can be open, and they keep running after the launcher closes.
    //
    // A second launcher doesn't open — it asks the running one to come forward and exits. "Come forward" is a
    // registered window message broadcast to top-level windows; the running launcher catches it in a message
    // filter (so it works whether the 启动密码 gate, the card list, or a modal dialog is what's on screen).
    internal static class SingleInstance
    {
        // Local\ = per logon session: on a multi-user RDS host every user still gets their own launcher.
        private const string MutexName = @"Local\mrdp-launcher-3b8e1f6a";
        private const string ActivateMsgName = "mrdp-launcher-activate-3b8e1f6a";

        private static Mutex _mutex;
        private static int _activateMsg;

        // true → this process is THE launcher (keep going). false → another launcher is already running; it
        // has been asked to come to the front and this process should just exit.
        public static bool Acquire()
        {
            _activateMsg = RegisterWindowMessage(ActivateMsgName);
            bool createdNew;
            _mutex = new Mutex(true, MutexName, out createdNew);
            if (createdNew) return true;

            bool owned;
            try { owned = _mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }   // previous holder died while holding it
            if (owned) return true;

            _mutex.Dispose();
            _mutex = null;
            // We are the process the user just started, so we hold the foreground right; pass it on, or
            // Windows would only flash the other launcher's taskbar button instead of activating it.
            AllowSetForegroundWindow(ASFW_ANY);
            if (_activateMsg != 0) PostMessage(HWND_BROADCAST, _activateMsg, IntPtr.Zero, IntPtr.Zero);
            return false;
        }

        // Start answering activation requests from later launches. Call on the UI thread before the first form.
        public static void Listen()
        {
            if (_activateMsg != 0) Application.AddMessageFilter(new ActivateFilter());
        }

        public static void Release()
        {
            if (_mutex == null) return;
            try { _mutex.ReleaseMutex(); } catch { }
            _mutex.Dispose();
            _mutex = null;
        }

        private sealed class ActivateFilter : IMessageFilter
        {
            public bool PreFilterMessage(ref Message m)
            {
                if (m.Msg != _activateMsg) return false;
                BringToFront();   // the broadcast lands once per top-level window of ours; this is idempotent
                return true;
            }
        }

        private static void BringToFront()
        {
            // OpenForms[0]-first = the root window (the unlock gate, or the card list once it's up). Modal
            // dialogs are reached from it via GetLastActivePopup, so an open 设置/编辑 box comes up on top.
            Form root = null;
            foreach (Form f in Application.OpenForms)
                if (f.Visible && f.IsHandleCreated) { root = f; break; }
            if (root == null) return;
            if (IsIconic(root.Handle)) ShowWindow(root.Handle, SW_RESTORE);
            IntPtr target = GetLastActivePopup(root.Handle);
            if (target == IntPtr.Zero) target = root.Handle;
            SetForegroundWindow(target);
        }

        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
        private const int ASFW_ANY = -1;
        private const int SW_RESTORE = 9;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string lpString);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        private static extern IntPtr GetLastActivePopup(IntPtr hWnd);
    }
}
