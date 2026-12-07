using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Mrdp;

namespace Mrdp.Session
{
    // A single RDP session window — title = connection name,
    // opens maximized, a black "正在连接 … " overlay until the desktop appears, and a "连接结束" message box
    // on a non-graceful disconnect. Hosts one MsTscAx ActiveX control and sinks its COM events for the
    // real disconnect reason (logged to mrdp.log).
    public sealed class SessionForm : Form
    {
        private static readonly Guid IMsTscAxEvents = new Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
        private const int DISPID_OnConnected = 2;
        private const int DISPID_OnDisconnected = 4;
        private const int DISPID_OnFatalError = 10;
        // OnNetworkStatusChanged(ULONG qualityLevel, LONG bandwidthKbps, LONG rttMs): the RDP protocol's own
        // network auto-detect result, measured over THIS session's connection (through the proxy, if any) —
        // the real session latency, shown in the fullscreen half-disc.
        private const int DISPID_OnNetworkStatusChanged = 0x20;

        private readonly SessionArgs _args;
        private RdpAxHost _host;
        private dynamic _rdp;
        private readonly Timer _poll = new Timer { Interval = 750 };
        private bool _everConnected;
        private bool _done;                 // guards against re-entrant disconnect / double message box
        private DateTime _startedUtc;
        private Label _overlay;             // black "正在连接 …" cover, hidden once the desktop shows
        private bool _fullscreen;
        private bool _preFsMaximized;     // state to restore when leaving borderless fullscreen
        private Rectangle _preFsBounds;
        private bool _neverWindowed;      // 无边框全屏启动 → 从没当过窗口，没有可还原的大小 → 退出全屏时按最大化还原
        private FsButtonPopup _fsButton;
        private int _capBtnW = 46;   // measured caption-button width, for placing the fullscreen ▼
        private bool _capBtnMeasured;   // false until WM_GETTITLEBARINFOEX has given us a real width
        private int _capRightOffset;    // Bounds.Right - minimizeButton.Left, constant as the window resizes →
                                        // lets us track the caption buttons from Bounds.Right during a live drag
        private int _capBtnHeight = 30; // measured caption-button height (caption visible height)
        private int _capTopOffset;      // button.Top - Bounds.Top, to track the top during a live drag
        private int _fsBtnEdge = -1;    // fullscreen ▼ docked edge: -1=auto, 0=top, 1=right
        private int _fsBtnAlong = -1;   // along-edge coordinate (screen px): X when docked top, Y when docked right
        private Action<int> _onDisc, _onFatal;
        private Action _onConn;   // OnConnected takes NO arguments — an Action<int> never gets invoked (arg-count mismatch)
        // object params: ComEventsHelper DynamicInvokes with the raw VARIANT values, and qualityLevel is a ULONG
        // (boxed uint) that would not bind to an int parameter.
        private Action<object, object, object> _onNet;
        private int _rttMs = -1;                            // last RTT from OnNetworkStatusChanged (-1 = none yet)
        private JobObject _precmdJob;                       // kills the pre-connect command tree on window close/crash
        private System.Diagnostics.Process _precmdProc;
        private ProxyRelay _relay;                          // 代理转发：本地回环监听，RDP 控件连它而不是真实主机

        public SessionForm(SessionArgs args)
        {
            _args = args;
            _neverWindowed = args.Borderless;   // launching straight into borderless: no windowed size exists yet
            // title = name, falling back to host, then a generic label.
            Text = !string.IsNullOrEmpty(args.Name) ? args.Name
                 : !string.IsNullOrEmpty(args.Host) ? args.Host
                 : "mrdp 会话";
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            BackColor = Color.Black;   // behind the RDP control; a brief re-blit reads as a dark blink
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1280, 800);
            MinimumSize = new Size(640, 480);
            KeyPreview = true;   // window is sized to 6/7 of the work area in OnShown (Normal state, no maximize)

            // Connecting screen: white background, centered dark-gray "连接中...".
            _overlay = new Label
            {
                Dock = DockStyle.Fill,
                BackColor = Color.White,
                ForeColor = Color.FromArgb(0x33, 0x33, 0x33),   // #333333
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Microsoft YaHei UI", 12f),
                Text = "连接中..."
            };
            Controls.Add(_overlay);

            _poll.Tick += Poll_Tick;
            KeyDown += SessionForm_KeyDown;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // 连接边框 (--winmode). 默认: a normal window sized to 6/7 of the monitor's work area, centered.
            // 全屏: an ordinary maximized window (caption + taskbar stay). 无边框全屏: left alone here — the
            // client is stretched over the whole monitor by ToggleFullscreen() at the end of ConnectRdp (the
            // same state the ▼ button / F11 toggle). Deliberately NOT maximized first: entering fullscreen has
            // to drop back to Normal to measure the borders, so maximizing here would just make the window
            // visibly jump twice before it settles. _neverWindowed carries the restore intent instead.
            if (_args.Maximized)
            {
                WindowState = FormWindowState.Maximized;
            }
            else if (!_args.Borderless)
            {
                WindowState = FormWindowState.Normal;
                ApplyDefaultWindowedGeometry();
            }
            try { ConnectRdp(); }
            catch (Exception ex)
            {
                Log.Line("ConnectRdp threw: " + ex);
                Fail("无法初始化 RDP 控件：" + ex.Message, -1, -1);
            }
            // Fail() (from the catch above, or from ConnectRdp itself when the OCX can't be created) runs
            // CloseQuiet → Close(), which DISPOSES this form synchronously — but OnShown keeps executing.
            // Creating the owned popup below would then hit `owner.Handle` on a disposed form and throw
            // ObjectDisposedException, stacking an ugly "未处理异常" box on top of the real error message.
            if (_done || IsDisposed) return;
            // The floating "切换无边框全屏" button. Created last so it floats above everything.
            _fsButton = new FsButtonPopup(this);
            _fsButton.ApplyState(_fullscreen);
            if (_rttMs >= 0) _fsButton.SetLatency(_rttMs);
            _fsButton.Show(this);
            RepositionFsButton();
        }

        private void ConnectRdp()
        {
            Log.Line("=== session start  id=" + _args.Id + " name=" + _args.Name + " host=" + _args.Host
                + " user=" + _args.Username + " domain=" + _args.Domain
                + " winmode=" + _args.WindowMode
                + " noclip=" + _args.DisableClipboard
                + " dpimode=" + _args.DpiMode
                + " password=" + (string.IsNullOrEmpty(_args.Password) ? "<empty>" : "<set>")
                + " proxy=" + (_args.UseProxy
                    ? ProxyRelay.KindName(_args.ProxyKind) + " " + _args.ProxyHost + ":" + _args.ProxyPort
                      + " user=" + (string.IsNullOrEmpty(_args.ProxyUsername) ? "<none>" : _args.ProxyUsername)
                    : "<direct>"));

            RunPrecmd();   // start the pre-connect command (bound to this session) before connecting

            _host = new RdpAxHost { Dock = DockStyle.Fill };   // control fills our window; its own FullScreen handles fullscreen
            Controls.Add(_host);
            _overlay.BringToFront();          // keep the black cover above the control until connected
            _host.CreateControl();
            _rdp = _host.GetControl();
            if (_rdp == null) { Log.Line("FATAL: GetControl() returned null"); Fail("RDP 控件创建失败", -1, -1); return; }
            Log.Line("OCX created: " + _rdp.GetType());

            try
            {
                _onConn = OnRdpConnected; _onDisc = OnRdpDisconnected; _onFatal = OnRdpFatalError;
                ComEventsHelper.Combine(_rdp, IMsTscAxEvents, DISPID_OnConnected, _onConn);
                ComEventsHelper.Combine(_rdp, IMsTscAxEvents, DISPID_OnDisconnected, _onDisc);
                ComEventsHelper.Combine(_rdp, IMsTscAxEvents, DISPID_OnFatalError, _onFatal);
                _onNet = OnRdpNetworkStatus;
                ComEventsHelper.Combine(_rdp, IMsTscAxEvents, DISPID_OnNetworkStatusChanged, _onNet);
                Log.Line("events wired");
            }
            catch (Exception ex) { Log.Line("event wiring failed (will rely on polling): " + ex.Message); }

            string server; int port;
            _args.SplitHostPort(out server, out port);
            int realPort = port == 0 ? 3389 : port;
            Log.Line("resolved server=" + server + " port=" + realPort);

            // 代理转发：起一个本地回环中转端口，把控件指过去。真实主机名一步都不在本地解析 —— 交给代理去解
            // （否则一个「只有代理能看见」的内网名根本连不上）。副作用见 ProxyRelay 的注释：
            // 控件此后认为服务器是 127.0.0.1，NLA 的 SPN 变成 TERMSRV/127.0.0.1，Kerberos 会退到 NTLM。
            if (_args.UseProxy)
            {
                try
                {
                    _relay = new ProxyRelay(_args.ProxyKind, _args.ProxyHost, _args.ProxyPort,
                                            _args.ProxyUsername, _args.ProxyPassword, server, realPort);
                    _relay.Start();
                    Log.Line("proxy relay 127.0.0.1:" + _relay.LocalPort + " -> "
                             + ProxyRelay.KindName(_args.ProxyKind) + " " + _args.ProxyHost + ":" + _args.ProxyPort
                             + " -> " + server + ":" + realPort);
                    server = "127.0.0.1";
                    realPort = _relay.LocalPort;
                }
                catch (Exception ex)
                {
                    Log.Line("proxy relay start failed: " + ex.Message);
                    Fail("代理转发启动失败：" + ex.Message, -1, -1);
                    return;
                }
            }

            Set("Server", () => _rdp.Server = server);
            Set("UserName", () => _rdp.UserName = _args.Username);
            if (!string.IsNullOrEmpty(_args.Domain)) Set("Domain", () => _rdp.Domain = _args.Domain);

            dynamic adv = null;
            Set("get AdvancedSettings", () => adv = _rdp.AdvancedSettings);
            if (adv != null)
            {
                Set("ClearTextPassword", () => adv.ClearTextPassword = _args.Password);
                Set("RDPPort", () => adv.RDPPort = realPort);   // explicit: no port entered → default 3389
                // SmartSizing ON: scale the remote desktop to fit the window → NO scrollbars and NO black
                // (it scales the cached bitmap; it never changes the session resolution, so the server never
                // re-renders to black). Connect at native res so fullscreen is pixel-perfect (scale 1.0).
                // Known cost: shrinking (exit fullscreen) can occasionally wait a moment for a server frame.
                // NOTE: SmartSizing only ever scales DOWN — a session smaller than the control sits 1:1 with
                // a gray border. That's why 自适应DPI-off is done via thread DPI virtualization (Program.cs),
                // not by connecting small and stretching here (ZoomLevel is accepted but has no visual effect).
                Set("SmartSizing", () => adv.SmartSizing = true);
                // Network auto-detect (mstsc's default "自动检测连接质量"): the server then measures RTT/bandwidth
                // over the session and raises OnNetworkStatusChanged → the latency in the fullscreen half-disc.
                // 7 = CONNECTION_TYPE_AUTODETECT; BandwidthDetection switches the detection itself on.
                Set("BandwidthDetection", () => adv.BandwidthDetection = true);
                Set("NetworkConnectionType", () => adv.NetworkConnectionType = 7u);
                // Keyboard ownership: while the session window is focused, send ALL Windows key combinations
                // (Win, Alt+Tab, Alt+Esc, Ctrl+Esc, PrtScn, …) to the REMOTE — not just in fullscreen. Default
                // is 2 (fullscreen-only), which lets the LOCAL machine grab those combos in windowed mode even
                // when the remote window is active. 1 = always apply on the remote when this control has focus,
                // so an active remote window behaves like a real session. (Focus moves away → combos go local
                // again, since the control no longer has focus.)
                Set("AcceleratorPassthrough", () => adv.AcceleratorPassthrough = 1);
                // KeyboardHookMode lives on SecuredSettings (NOT AdvancedSettings — setting it there silently
                // fails). 1 = send Windows key combinations (Win, Alt+Tab, Alt+Esc, Ctrl+Esc, …) to the REMOTE
                // whenever the session window has focus, not only in fullscreen (default 2).
                dynamic sec = null;
                Set("get SecuredSettings", () => sec = _rdp.SecuredSettings);
                if (sec != null) Set("KeyboardHookMode", () => sec.KeyboardHookMode = 1);
                Set("DisplayConnectionBar", () => adv.DisplayConnectionBar = false);
                Set("EnableAutoReconnect", () => adv.EnableAutoReconnect = true);
                Set("EnableCredSspSupport", () => adv.EnableCredSspSupport = true);   // NLA
                Set("NegotiateSecurityLayer", () => adv.NegotiateSecurityLayer = true);
                Set("AuthenticationLevel", () => adv.AuthenticationLevel = 0);
                // Clipboard redirection: on by default (copy-paste between remote and local). A per-connection
                // "禁止复制粘贴到本地" turns it off so nothing can be copied out to (or in from) the local box.
                Set("RedirectClipboard", () => adv.RedirectClipboard = !_args.DisableClipboard);
                Set("RedirectDrives=false", () => adv.RedirectDrives = false);
                Set("RedirectPrinters=false", () => adv.RedirectPrinters = false);
            }

            // 远端缩放 (SessionArgs.DpiMode):
            // 自适应 (0): tell the remote our display scale so its desktop renders at a sensible size (not tiny
            // icons on a high-DPI client). DesktopScaleFactor is the % (100/125/150/175/200…); DeviceScaleFactor
            // must be one of 100/140/180. Sent ONLY after the connection is up, via UpdateSessionDisplaySettings
            // (first poll tick + every resize — see Poll_Tick / PushResolution). Servers < RDP 8.1 ignore it.
            //   ⚠️ Do NOT push these via IMsRdpExtendedSettings before Connect. Connect-time scale in the
            //   negotiation made mstscax CRASH NATIVELY (process dies between Connect() and the first event,
            //   no OnDisconnected, no managed exception — the window just vanishes) when reconnecting to an
            //   existing session created by a client at a DIFFERENT scale (e.g. a 2.8K/180 laptop's session
            //   reopened from a 2K/125 desktop). The pre-connect push never drove the first frame anyway —
            //   the post-connect UpdateSessionDisplaySettings is what actually applies the scale — so
            //   dropping it loses nothing and removes the crash trigger. (2026-07-18.)
            // 100%拉伸 (1): the whole PROCESS runs DPI-unaware (compat shim from the launcher + thread fallback
            // in Program.cs), so GetDpiForWindow reports 96 here — the scale push naturally no-ops, the remote
            // stays 100%, every size below is a virtual (÷scale) pixel size, and DWM stretches the window back
            // up (mRemoteNG-style: same apparent size, interpolation blur).
            // 100%清晰 (2): PerMonitorV2 as usual but the scale push is SKIPPED — the remote stays 100% at the
            // full physical resolution, shown 1:1: pixel-perfect, remote UI just appears smaller.
            uint dpi = 96;
            try { uint d = GetDpiForWindow(Handle); if (d >= 48) dpi = d; } catch { }
            if (_args.DpiMode != Store.ConnectionRecord.DpiMode100Native)
            {
                _desktopScale = (uint)Math.Max(100, Math.Round(dpi * 100.0 / 96.0));
                _deviceScale = _desktopScale >= 170 ? 180u : _desktopScale >= 130 ? 140u : 100u;
            }

            // Connect at the size we'll actually display at — the windowed client (or the whole monitor if
            // launching straight into fullscreen). This makes the desktop crisp (1:1) from the very first
            // frame WITHOUT a post-connect UpdateSessionDisplaySettings call. That early call was unsafe:
            // ~30ms after connect the control isn't ready and it failed with "参数计数不匹配"
            // (DISP_E_BADPARAMCOUNT) and could stall the session for several seconds. The window is already
            // sized (6/7 of the work area, OnShown) and the Dock.Fill host is created above, so its ClientSize
            // is the real windowed client here.
            Rectangle mon = Screen.FromControl(this).Bounds;
            int cw = _args.Borderless ? mon.Width  : _host.ClientSize.Width;
            int ch = _args.Borderless ? mon.Height : _host.ClientSize.Height;
            cw = Math.Max(640, cw) & ~1; ch = Math.Max(480, ch);
            _lastPushed = new Size(cw, ch);   // so the first resize/fullscreen won't redundantly re-push this

            int depth = _args.ColorDepth;
            if (depth != 8 && depth != 15 && depth != 16 && depth != 24 && depth != 32) depth = 32;
            Set("ColorDepth", () => _rdp.ColorDepth = depth);
            Set("DesktopWidth", () => _rdp.DesktopWidth = cw);
            Set("DesktopHeight", () => _rdp.DesktopHeight = ch);
            Log.Line("connect resolution " + cw + "x" + ch + " colordepth=" + depth
                + (depth != _args.ColorDepth ? " (requested " + _args.ColorDepth + ", clamped)" : "")
                + " (winmode=" + _args.WindowMode + ")");

            _startedUtc = DateTime.UtcNow;
            Log.Line("calling Connect() …");
            // Not via Set(): a failed Connect() (e.g. a host name the control rejects) used to be only logged,
            // leaving the 连接中 overlay up for 30s and then a misleading 连接超时. Surface the real error now.
            try { _rdp.Connect(); }
            catch (Exception ex)
            {
                Log.Line("Connect() threw: " + ex.Message);
                Fail("连接失败：" + ex.Message, -1, -1);
                return;
            }
            _poll.Start();

            if (_args.Borderless) ToggleFullscreen();
        }

        // Run the pre-connect command as a child of THIS session process, bound to a kill-on-close Job Object,
        // so its whole process tree dies when this window closes (or this process crashes). The command text
        // arrives via the private MRDP_SESSION_PRECMD env var (it may contain secrets — kept off the command
        // line, like the password). We still wait up to 2s for one-shot commands (e.g. `net use`) to finish
        // before connecting; longer-lived commands (a tunnel/VPN) keep running, tracked by the job.
        private void RunPrecmd()
        {
            if (_args.Precmd == null || _args.Precmd.Trim().Length == 0) return;
            try
            {
                _precmdJob = new JobObject();
                // /S + one outer pair of quotes: cmd then strips exactly that pair and runs the rest verbatim.
                // Plain `/C <cmd>` strips the command's OWN first and last quote whenever it starts with a
                // quote and contains more than two — `"C:\Program Files\x.exe" "arg"` then fails with
                // 'C:\Program' is not recognized.
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/S /C \"" + _args.Precmd + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                _precmdProc = System.Diagnostics.Process.Start(psi);
                if (_precmdProc != null)
                {
                    // Assign to the job immediately so anything cmd.exe spawns is caught by the job too.
                    bool ok = false;
                    try { ok = _precmdJob.Assign(_precmdProc.Handle); }
                    catch (Exception ex) { Log.Line("precmd job-assign FAIL " + ex.Message); }
                    Log.Line("precmd started pid=" + _precmdProc.Id + " job=" + (ok ? "bound" : "UNBOUND"));
                    _precmdProc.WaitForExit(2000);
                    Log.Line(_precmdProc.HasExited
                        ? "precmd exited within 2s (rc=" + SafeExitCode(_precmdProc) + ")"
                        : "precmd still running → bound to session, killed on window close");
                }
            }
            catch (Exception ex) { Log.Line("precmd start FAIL " + ex.Message); }
        }

        private static string SafeExitCode(System.Diagnostics.Process p)
        { try { return p.ExitCode.ToString(); } catch { return "?"; } }

        private void Set(string name, Action a)
        {
            try { a(); }
            catch (Exception ex) { Log.Line("  set FAIL  " + name + " : " + ex.Message); }
        }

        private int Connected() { try { return (int)_rdp.Connected; } catch { return 0; } }

        // ── COM events (fire on the UI thread) ────────────────────────────────────
        private void OnRdpConnected()
        {
            // Deliberately does NOT set _everConnected: Poll_Tick owns that flag, and its two-tick sequence
            // (tick 1 notices Connected=1, tick 2 pushes the display settings) is what keeps the first
            // UpdateSessionDisplaySettings a safe distance after the connect. Setting it here
            // would let a poll tick landing milliseconds later push while the control isn't ready.
            Log.Line("OnConnected");
            if (IsHandleCreated) BeginInvoke((Action)(() =>
            {
                _overlay.Visible = false;
                // Read back the NEGOTIATED colour depth: the server may cap what we asked for (group policy
                // 限制最大颜色深度, or an RDP 8+ graphics pipeline that renders 32-bit regardless). Lets the
                // log answer "did 16-bit actually take effect" instead of guessing.
                try { Log.Line("negotiated ColorDepth=" + (int)_rdp.ColorDepth + " (requested " + _args.ColorDepth + ")"); }
                catch (Exception ex) { Log.Line("ColorDepth readback FAIL " + ex.Message); }
            }));
        }

        private void OnRdpDisconnected(int reason)
        {
            int ext = 0; string desc = "";
            try { ext = (int)_rdp.ExtendedDisconnectReason; } catch { }
            try { desc = (string)_rdp.GetErrorDescription(reason, ext); } catch (Exception ex) { desc = "(无描述: " + ex.Message + ")"; }
            Log.Line("OnDisconnected reason=" + reason + " ext=" + ext + " everConnected=" + _everConnected + " desc=" + desc);

            // Close silently only for intentional disconnects. Our own Disconnect() never reaches here
            // (_done is set in OnFormClosing first), so everything here is control- or server-initiated:
            // reason 1 = local/API disconnect; reason 2 is only graceful when its ext code says a user/API
            // meant it (1/2 API disconnect/logoff, 11/12 user-initiated disconnect/logoff). Anything else —
            // ext 5 replaced-by-another-connection (会话在别处被接管), 3/4 server timeouts, 7+ denials,
            // ext 0 no-info server drops (e.g. DPI renegotiation on reconnect) — must surface in the
            // 连接结束 box, not silently vanish (the "自适应重连窗口自动关" bug).
            bool graceful = reason == 1
                || (reason == 2 && (ext == 1 || ext == 2 || ext == 11 || ext == 12));
            if (!IsHandleCreated) return;
            BeginInvoke((Action)(() =>
            {
                if (graceful) { CloseQuiet(); return; }
                Fail(desc, reason, ext);
            }));
        }

        private void OnRdpFatalError(int code) { Log.Line("OnFatalError code=" + code); }

        // Show the "连接结束" message box once, then close.
        private void Fail(string desc, int reason, int ext)
        {
            if (_done) return;
            _done = true;
            _poll.Stop();
            if (string.IsNullOrWhiteSpace(desc)) desc = "连接已断开。";   // some servers give no description
            // A proxy handshake failure reaches the control only as a closed socket ("无法连接到远程计算机")，
            // so the relay's own message is the only place the real cause exists. Prepend it.
            string pe = _relay != null ? _relay.LastError : null;
            if (!string.IsNullOrEmpty(pe)) desc = "代理：" + pe + Environment.NewLine + Environment.NewLine + desc;
            string detail = reason >= 0 ? "\n\n(reason " + reason + " / ext " + ext + ")" : "";
            MessageBox.Show(this, desc + detail, "连接结束", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            CloseQuiet();
        }

        private void CloseQuiet() { _done = true; if (!IsDisposed) Close(); }

        private void Poll_Tick(object sender, EventArgs e)
        {
            int c = Connected();
            if (c == 1 && !_everConnected)
            {
                // No resolution push at first connect: we already connected at the windowed client size (see
                // ConnectRdp), so the desktop is crisp from the first frame. Calling UpdateSessionDisplaySettings
                // mid-connect is unsafe (control not ready → "参数计数不匹配" / multi-second stall).
                _everConnected = true; _overlay.Visible = false; Log.Line("poll: Connected=1");
                return;
            }
            // Once connected (control is ready — this fires a poll tick AFTER the connect, not mid-connect), re-send
            // the display settings WITH the DPI scale so the remote re-renders at the client's scale. Pushing the
            // scale via IMsRdpExtendedSettings before Connect doesn't drive the first frame; this does (it's the
            // same call a manual resize makes, which the user confirmed works). Forced (size unchanged from connect)
            // and retried each tick until it actually applies. Only at >100% so 100% is unchanged.
            // Wait out a minimize (PushResolution refuses then) instead of burning the 8 retries on it.
            if (c == 1 && _everConnected && !_scaleApplied && WindowState != FormWindowState.Minimized)
            {
                bool ok;
                if (_desktopScale > 100)
                {
                    _lastPushed = Size.Empty;   // bypass the dedup: the resolution is the same, only the scale changed
                    ok = PushResolution(_host != null ? _host.ClientSize.Width : 0,
                                        _host != null ? _host.ClientSize.Height : 0);
                    if (ok) Log.Line("post-connect DPI scale applied (" + _desktopScale + "/" + _deviceScale + ")");
                }
                else
                {
                    // 100%: no scale to re-send, but the window may have changed size while connecting (e.g.
                    // F11 into fullscreen during 连接中 — the connect-time resolution is stale then, and no
                    // other path re-pushes it). The _lastPushed dedup makes this a free no-op otherwise.
                    ok = PushResolution(_host != null ? _host.ClientSize.Width : 0,
                                        _host != null ? _host.ClientSize.Height : 0);
                }
                if (ok) _scaleApplied = true;
                else if (++_scaleRetries >= 8)
                {
                    // The server keeps rejecting the push (e.g. a non-standard DesktopScaleFactor from a
                    // custom Windows scale like 133%). Give up instead of retrying every tick forever.
                    _scaleApplied = true;
                    Log.Line("post-connect display push abandoned after " + _scaleRetries + " failures");
                }
            }
            // Fallback if no OnDisconnected ever arrives (rare): surface a timeout rather than hang on black.
            // `c != 1` (not `c == 0`): Connected reports 2 while the handshake is in flight, so a connect that
            // hangs mid-negotiation — the common "wrong host / firewall eats the SYN" case — used to sit on the
            // 连接中 overlay forever waiting for mstscax's own (much longer) timeout.
            // …but not while the control is waiting on the USER. With a wrong/expired saved password mstscax
            // pops its own Windows 安全中心 credential dialog ~1s into the connect and Connected stays 2 for
            // as long as it is open; the timeout used to fire on top of it 30s in and close the session while
            // the user was still typing (reproduced 2026-12-05 against a local RDP server). Hold the clock
            // while such a dialog is up, so the 30s only ever measures time spent waiting on the network.
            if (!_everConnected && !_done && ControlDialogShowing()) _startedUtc = DateTime.UtcNow;
            if (!_everConnected && c != 1 && !_done && (DateTime.UtcNow - _startedUtc).TotalSeconds > 30)
            {
                Log.Line("poll: 30s timeout, no connection and no disconnect event");
                Fail("连接超时（30 秒内未建立连接）", -1, -1);
            }
        }

        // True while a dialog raised by the RDP control itself is on screen: the credential prompt
        // ("Credential Dialog Xaml Host") or one of its classic #32770 dialogs. Matched by process id rather
        // than thread — mstscax may create them from its own threads. Our own 连接结束 box is #32770 too,
        // but the poll timer is already stopped by the time that one shows.
        private static bool ControlDialogShowing()
        {
            bool found = false;
            uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            try
            {
                EnumWindows((h, l) =>
                {
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (pid != me || !IsWindowVisible(h)) return true;
                    var cls = new System.Text.StringBuilder(64);
                    GetClassName(h, cls, cls.Capacity);
                    string c = cls.ToString();
                    if (c == "Credential Dialog Xaml Host" || c == "#32770") { found = true; return false; }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder s, int n);

        // OnNetworkStatusChanged — raised on the UI thread (STA ActiveX) whenever the server's network
        // auto-detect produces a new measurement. rtt is the session's own round trip in ms. The value is kept
        // even while windowed (the half-disc only shows in fullscreen) so entering fullscreen shows it at once.
        private void OnRdpNetworkStatus(object quality, object bandwidth, object rtt)
        {
            int ms;
            try { ms = (int)Convert.ToInt64(rtt); } catch { return; }
            if (ms < 0) return;
            // Every event is logged (not just changes): the timestamps show how often the server re-measures.
            Log.Line("network status: rtt=" + ms + "ms quality=" + quality + " bandwidth=" + bandwidth + "kbps");
            _rttMs = ms;
            if (_fsButton != null && !_fsButton.IsDisposed)
            {
                _fsButton.SetLatency(ms);
                RepositionFsButton();   // first reading → the windowed button grows its latency strip (no-op otherwise)
            }
        }

        private void SessionForm_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.F11) { ToggleFullscreen(); e.Handled = true; }
        }

        // Public entry for the floating button.
        internal void ToggleFullscreenExternal() => ToggleFullscreen();

        // The floating ▼ reports where the user dropped it (screen px). Snap to whichever edge — TOP or RIGHT —
        // it ended up nearest, and remember edge + along-position so later re-places keep it parked there.
        internal void SetFullscreenButtonPos(int screenX, int screenY)
        {
            Rectangle scr = Screen.FromControl(this).Bounds;
            int w = _fsButton != null ? _fsButton.Width : 0;
            int distTop = screenY - scr.Top;
            int distRight = scr.Right - (screenX + w);
            if (distTop <= distRight) { _fsBtnEdge = 0; _fsBtnAlong = screenX; }   // nearer the top edge
            else { _fsBtnEdge = 1; _fsBtnAlong = screenY; }                        // nearer the right edge
            RepositionFsButton();
        }

        private void ToggleFullscreen()
        {
            _fullscreen = !_fullscreen;
            // No border-style change (would flash the title-bar NC black), no hiding the control (would
            // blank-flash). Just move/resize: push the caption off-screen for fullscreen so the client fills
            // the monitor; back to the work area for windowed. SmartSizing is OFF so the control's resize is
            // instant (no server-frame wait → no freeze). DWM transitions are disabled (OnHandleCreated).
            if (_fullscreen)
            {
                // Remember the state to return to on exit, then drop to Normal so the off-screen-chrome
                // positioning is computed from real (normal) borders and isn't fighting the maximized style.
                // _neverWindowed (连接边框=无边框全屏, first toggle): the window has never actually been shown
                // as a window, so its Normal bounds are just the constructor's 1280×800 — restoring to that
                // would look arbitrary. Return to a maximized window instead.
                _preFsMaximized = WindowState == FormWindowState.Maximized || _neverWindowed;
                if (!_preFsMaximized) _preFsBounds = Bounds;
                if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
                ApplyFullscreenGeometry();
            }
            else
            {
                SetWindowPos(Handle, HWND_NOTOPMOST, 0, 0, 0, 0,
                             SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
                // Return to whatever state we were in before going borderless (maximized by default).
                if (_preFsMaximized) WindowState = FormWindowState.Maximized;
                else Bounds = _preFsBounds;
                _neverWindowed = false;   // from here on the real window state is what we restore to
                // Match the session to the restored client size.
                PushResolution(_host != null ? _host.ClientSize.Width : ClientSize.Width,
                               _host != null ? _host.ClientSize.Height : ClientSize.Height);
            }
            if (_fsButton != null) _fsButton.ApplyState(_fullscreen);
            RepositionFsButton();
            BeginInvoke((Action)RepositionFsButton);
        }

        // Size the windowed (Normal-state) session to 6/7 of the CURRENT monitor work area, centered. Used
        // both on first show and when the desktop we live on changes size under us (WM_DISPLAYCHANGE) — e.g. a
        // NESTED session: an OUTER mrdp maximizes/resizes the session hosting THIS one, growing our desktop.
        // Without re-fitting, this fixed-size normal window would sit small with a big empty (gray) desktop
        // around it. Caller must already be in Normal state.
        private void ApplyDefaultWindowedGeometry()
        {
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int w = Math.Max(MinimumSize.Width, wa.Width * 6 / 7);
            int h = Math.Max(MinimumSize.Height, wa.Height * 6 / 7);
            Bounds = new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2, w, h);
        }

        // Push the captioned (Normal-state) window partly off-screen and stretch it past every monitor edge so
        // the *client* covers the whole monitor, then adapt the remote resolution to the full monitor. Caller
        // must already be in Normal state and have captured _preFsMaximized/_preFsBounds. Reused both when
        // entering fullscreen and when the desktop geometry changes underneath us (WM_DISPLAYCHANGE) — e.g. a
        // NESTED session: this window shows a remote desktop whose resolution is changed out from under us when
        // an OUTER mrdp goes fullscreen and pushes ITS monitor size onto our host. Without re-applying, our
        // fixed-bounds borderless window no longer covers the resized desktop → gray border + the caption
        // (which Windows nudges back on-screen on a display change) reappears.
        private void ApplyFullscreenGeometry()
        {
            Rectangle wr = Bounds, cr = RectangleToScreen(ClientRectangle);
            int lb = cr.Left - wr.Left, tb = cr.Top - wr.Top, rb = wr.Right - cr.Right, bb = wr.Bottom - cr.Bottom;
            Rectangle mon = Screen.FromControl(this).Bounds;
            int X = mon.Left - lb, Y = mon.Top - tb, W = mon.Width + lb + rb, H = mon.Height + tb + bb;
            // Setting Bounds goes through WM_WINDOWPOSCHANGING, whose default handling clamps the window
            // to the system max-track height (proven: requested H=1121 → got 1102, leaving a 19px strip
            // of taskbar showing at the bottom). SetWindowPos with SWP_NOSENDCHANGING skips that message
            // entirely, so the off-screen-chrome rect lands EXACTLY → the client truly covers the whole
            // screen, taskbar included. HWND_TOPMOST also lifts it above the always-on-top taskbar.
            // _applyingFsGeom: this SetWindowPos still sends WM_WINDOWPOSCHANGED synchronously — flag it
            // so the fullscreen self-heal in WndProc doesn't react to our own reposition.
            _applyingFsGeom = true;
            try { SetWindowPos(Handle, HWND_TOPMOST, X, Y, W, H, SWP_NOACTIVATE | SWP_NOSENDCHANGING); }
            finally { _applyingFsGeom = false; }
            // Re-adapt the session to the FULL monitor. A prior windowed drag may have pushed a small
            // resolution; without this the small session sits with a gray border in fullscreen (session
            // < control, SmartSizing won't upscale). Push the monitor size explicitly so we don't depend
            // on the host's layout having settled yet. SmartSizing keeps the old frame scaled during the
            // server re-render → no black gap.
            PushResolution(mon.Width, mon.Height);
        }

        // Windowed: sit exactly one slot left of the system minimize button (rect from WM_GETTITLEBARINFOEX),
        // matching its size — a true 4th caption button that never overlaps min/max/close on any theme/DPI.
        // Fullscreen: a small ▼ pill near the top-right of the monitor.
        private void RepositionFsButton()
        {
            if (_fsButton == null || _fsButton.IsDisposed) return;
            float f = DpiScale();
            Rectangle target;
            if (!_fullscreen)
            {
                Rectangle cb;
                if (_inSizeMove && _capBtnMeasured)
                {
                    // Live resize: WM_GETTITLEBARINFOEX lags inside the modal loop (returns the previous step's
                    // button rect), which is why the full-size button used to land detached/outside the frame.
                    // Derive the slot from the window's CURRENT right edge (Bounds.Right is up to date) using the
                    // cached caption metrics, so the button tracks the shrinking caption — no white spilling out.
                    int right = Bounds.Right - _capRightOffset;   // = system minimize button's left edge
                    target = new Rectangle(right - _capBtnW, Bounds.Top + _capTopOffset, _capBtnW, _capBtnHeight);
                }
                else if (TryGetCaptionButtonBounds(out cb) && cb.Width > 0 && cb.Height > 0)
                {
                    target = cb;
                }
                else
                {
                    // Fallback (no caption info): client-area top-right, below the title bar.
                    var sz = new Size((int)(46 * f), (int)(30 * f));
                    target = new Rectangle(PointToScreen(new Point(ClientSize.Width - sz.Width - (int)(6 * f), (int)(6 * f))), sz);
                }
                // Session latency ("35ms") sits in front of the button: widen the popup to the LEFT by its strip.
                int lw = _fsButton.WindowedLabelWidth(f);
                if (lw > 0) target = new Rectangle(target.X - lw, target.Y, target.Width + lw, target.Height);
            }
            else
            {
                // A dark half-disc the user can park along the TOP edge or the RIGHT edge of the monitor (drawn
                // by FsButtonPopup; the corners outside the half-disc are magenta-keyed transparent).
                Rectangle scr = Screen.FromControl(this).Bounds;
                int lng = (int)(56 * f), shrt = (int)(28 * f);   // half-disc diameter (along the edge) / depth; room for "200ms"
                // When launched straight into fullscreen the caption width was never measured — fall back to a
                // DPI-scaled default instead of the raw 46px (which would be too small on a 150%/175% display).
                int capW = _capBtnMeasured ? _capBtnW : (int)(46 * f);
                int w, h, x, y;
                if (_fsBtnEdge == 1)        // right edge → VERTICAL pill (narrow & tall) so the triangle sits the
                {                           // same small distance from the right edge as the top pill does from the top
                    w = shrt; h = lng;
                    x = scr.Right - w;
                    y = _fsBtnAlong >= 0 ? Math.Max(scr.Top, Math.Min(_fsBtnAlong, scr.Bottom - h))
                                         : scr.Top + (scr.Height - h) / 2;
                }
                else                        // top edge (custom or auto) → HORIZONTAL pill (wide & short), flush top
                {
                    w = lng; h = shrt;
                    y = scr.Top;
                    x = (_fsBtnEdge == 0) ? Math.Max(scr.Left, Math.Min(_fsBtnAlong, scr.Right - w))
                                          : scr.Right - 3 * capW - w;
                }
                if (_fsButton != null) _fsButton.SetDockEdge(_fsBtnEdge);
                target = new Rectangle(x, y, w, h);
            }

            if (!_fsButton.Visible) _fsButton.Show(this);
            if (_fsButton.Bounds == target) return;   // nothing changed → don't churn (avoids flicker)
            // Move + resize in ONE pass. SWP_NOZORDER keeps it above the owner (owned window) without a
            // re-raise flicker; SWP_NOCOPYBITS discards stale pixels so a grow doesn't smear. Then paint
            // immediately so the newly-exposed area never shows a frame of the window's blank background.
            SetWindowPos(_fsButton.Handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height,
                         SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOCOPYBITS);
            _fsButton.Update();
        }

        // ── WM_GETTITLEBARINFOEX: the system minimize-button rect in screen coordinates ──
        private const int WM_GETTITLEBARINFOEX = 0x033F;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TITLEBARINFOEX
        {
            public int cbSize;
            public RECT rcTitleBar;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public int[] rgstate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public RECT[] rgrect;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref TITLEBARINFOEX lParam);

        // DWM: disable the window's transition animations so the title bar / NC area never flashes black
        // during the fullscreen geometry change.
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int on = 1; DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref on, sizeof(int)); }
            catch { }
        }

        // ── WM_GETMINMAXINFO: let the borderless-fullscreen window exceed the default max-track size ──
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
        }
        private const int WM_GETMINMAXINFO = 0x0024;

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004,
                           SWP_NOACTIVATE = 0x0010, SWP_NOCOPYBITS = 0x0100, SWP_NOSENDCHANGING = 0x0400;

        protected override void WndProc(ref Message m)
        {
            // In borderless fullscreen we push the captioned window partly off-screen and stretch it past
            // every monitor edge so the *client* covers the whole screen (taskbar included). That total
            // size exceeds the system max-track size, so Windows would clamp the height — leaving the
            // taskbar peeking through the bottom (proven: requested 1121, got 1102). Raise the limits.
            if (m.Msg == WM_GETMINMAXINFO)
            {
                // Safety net: also raise the track-size limits (SetWindowPos+SWP_NOSENDCHANGING is what
                // actually lands the oversize rect, but this keeps any other resize path from clamping).
                var mmi = (MINMAXINFO)Marshal.PtrToStructure(m.LParam, typeof(MINMAXINFO));
                if (_fullscreen)
                {
                    Rectangle b = Screen.FromHandle(Handle).Bounds;
                    var big = new POINT { X = b.Width + 128, Y = b.Height + 128 };
                    mmi.ptMaxTrackSize = big;
                    mmi.ptMaxSize = big;
                    Marshal.StructureToPtr(mmi, m.LParam, false);
                    return;
                }
            }
            // A caption drag on a MAXIMIZED window: Windows un-maximizes it for the drag (Aero), which would
            // otherwise look like a "restore" to the WM_SIZE handler below and — after the drop — push the
            // small restored size to the remote, then push the big size again when it re-maximizes. The user
            // rule (2026-09-10) is: ONLY a border/corner drag changes the remote resolution; moving the window
            // never does, and a maximized window stays maximized. SC_MOVE arrives before anything else in the
            // sequence (before WM_ENTERSIZEMOVE and the restore WM_SIZE), so it is the reliable place to note it.
            if (m.Msg == WM_SYSCOMMAND)
                _moveFromMaximized = (unchecked((int)(long)m.WParam) & 0xFFF0) == SC_MOVE && !_fullscreen
                                     && WindowState == FormWindowState.Maximized;   // any other SC_* clears it
            // Track the modal move/size loop so we can tell a live border-drag (many WM_SIZEs) apart from a
            // one-shot maximize/restore (no sizemove loop).
            if (m.Msg == WM_ENTERSIZEMOVE) { _inSizeMove = true; _sizeMoveStartClient = ClientSize; }
            // The modal loop ended. Border/corner drag (client size changed) → adapt the remote resolution
            // (true resolution adaptation = crisp 1:1, not just SmartSizing's bitmap scaling). Pure move (client
            // size unchanged) → leave the resolution alone. Caption drag of a MAXIMIZED window → also leave it
            // alone: the window stays wherever/whatever size Windows restored it to, the remote keeps its
            // resolution (SmartSizing scales it into the smaller window). If Windows re-maximizes it on a
            // top-edge drop, that WM_SIZE(SIZE_MAXIMIZED) dedups against _lastPushed → still no push.
            if (m.Msg == WM_EXITSIZEMOVE)
            {
                _inSizeMove = false;
                if (_moveFromMaximized) _moveFromMaximized = false;
                else if (ClientSize != _sizeMoveStartClient) PushResolution();
                RepositionFsButton();
            }

            base.WndProc(ref m);   // let the form lay out the Dock.Fill host first, so ClientSize is final

            // Maximize / restore (incl. double-clicking the title bar) doesn't go through the sizemove loop,
            // so WM_EXITSIZEMOVE never fires for them — without this the session keeps the previous (smaller)
            // resolution and SmartSizing leaves a gray border. Adapt here. Skip live drags (handled above),
            // the fullscreen geometry (handled in ToggleFullscreen) and the restore Windows performs to drag a
            // maximized window by its caption (that restore is not a user resize — resolution stays).
            if (m.Msg == WM_SIZE && !_fullscreen && !_suppressPush && !_inSizeMove && !_moveFromMaximized)
            {
                int sz = unchecked((int)(long)m.WParam);
                if (sz == SIZE_MAXIMIZED || sz == SIZE_RESTORED) PushResolution();
            }

            // Caption colour shifts active↔inactive on (de)activation; the toggle button samples the caption
            // pixel, so re-paint it once the non-client area has redrawn with the new colour — otherwise it
            // would keep the old shade and show the very seam we're trying to kill. BeginInvoke so we sample
            // AFTER DWM has repainted the caption.
            if (m.Msg == WM_NCACTIVATE && !_fullscreen && _fsButton != null && !_fsButton.IsDisposed)
                BeginInvoke((Action)(() => { if (_fsButton != null && !_fsButton.IsDisposed) _fsButton.Invalidate(); }));

            // The desktop resolution changed under us. In borderless fullscreen our window is a fixed-bounds
            // Normal-state window stretched off-screen to cover the (old) monitor — it does NOT auto-track a
            // resolution change, and Windows nudges its off-screen caption back on-screen, leaving a gray
            // border with the title bar showing. This bites the NESTED case (an outer mrdp going fullscreen
            // pushes its monitor size onto the desktop this session lives on). Re-apply the geometry to the
            // NEW monitor bounds so the client covers the resized desktop again. Deferred so Screen metrics
            // and any pending host layout have settled first.
            if (m.Msg == WM_DISPLAYCHANGE && _fullscreen)
                BeginInvoke((Action)(() =>
                {
                    // Minimized: leave it — on restore the WM_WINDOWPOSCHANGED self-heal re-covers the monitor.
                    if (IsDisposed || !_fullscreen || WindowState == FormWindowState.Minimized) return;
                    ApplyFullscreenGeometry();
                    RepositionFsButton();
                }));
            // Same nested case, but THIS session is windowed (not fullscreen). When the OUTER mrdp resizes/
            // maximizes the session hosting us, our desktop grows and fires WM_DISPLAYCHANGE. Neither window
            // state auto-tracks a GROWN desktop reliably here:
            //   • Normal     → stays its old size, sitting small with a big gray desktop around it.
            //   • Maximized  → an already-maximized window is NOT re-fitted to the larger work area, so its
            //                  client (and the VPS3 session it pushed) stays the old small size and SmartSizing
            //                  leaves a large gray border.
            // Re-assert the geometry for the new desktop: re-fit Normal to 6/7, or force a Normal→Maximized
            // round-trip so a maximized window actually fills the grown work area. Then re-push the resolution
            // so the remote re-renders crisply with no gray. Deferred so the Screen metrics have settled first.
            if (m.Msg == WM_DISPLAYCHANGE && !_fullscreen)
                BeginInvoke((Action)(() =>
                {
                    // Minimized: don't re-fit or round-trip the state (that would un-minimize / overwrite the
                    // restore bounds); the restore WM_SIZE pushes the right resolution.
                    if (IsDisposed || _fullscreen || WindowState == FormWindowState.Minimized) return;
                    if (WindowState == FormWindowState.Maximized)
                    {
                        // Suppress the WM_SIZE pushes the round-trip fires (the transient Normal step would
                        // push a junk small resolution to the remote → a brief flicker). We push once below.
                        _suppressPush = true;
                        try
                        {
                            WindowState = FormWindowState.Normal;
                            WindowState = FormWindowState.Maximized;
                        }
                        finally { _suppressPush = false; }
                    }
                    else
                    {
                        ApplyDefaultWindowedGeometry();
                    }
                    PushResolution();
                    RepositionFsButton();
                }));

            // The window's DPI changed mid-session — same nested/reconnect cases as WM_DISPLAYCHANGE above
            // (an outer client with a different scale reconnected to the desktop THIS mrdp runs on), or the
            // window moved to a different-scale monitor. Re-read the scale and re-push it so the remote
            // re-renders at the new DPI instead of keeping the connect-time value. Raw message on purpose:
            // .NET FW 4.8 WinForms never raises OnDpiChanged without an app.config high-DPI section. Skipped
            // for 100%清晰 mode (its contract is "never tell the remote a scale") and inert in 自动拉伸 mode
            // (a DPI-unaware process gets no WM_DPICHANGED). Deferred so the geometry handlers above run first.
            if (m.Msg == WM_DPICHANGED)
            {
                // Captured NOW (the message arrives synchronously inside the move loop as the window crosses
                // onto the other monitor), not in the deferred callback, which may run after WM_EXITSIZEMOVE
                // has already cleared the flags. A DPI change mid-drag must only refresh the SCALE: the window
                // being dragged is a caption move (possibly the un-maximized shape of a maximized window), and
                // a move never changes the remote resolution — so re-push the last pushed size, not the
                // current (transient) client size.
                bool inDrag = _inSizeMove || _moveFromMaximized;
                BeginInvoke((Action)(() =>
                {
                    if (IsDisposed || _args.DpiMode == Store.ConnectionRecord.DpiMode100Native) return;
                    uint d96 = 96;
                    try { uint d = GetDpiForWindow(Handle); if (d >= 48) d96 = d; } catch { }
                    uint ds = (uint)Math.Max(100, Math.Round(d96 * 100.0 / 96.0));
                    if (ds == _desktopScale) return;
                    _desktopScale = ds;
                    _deviceScale = ds >= 170 ? 180u : ds >= 130 ? 140u : 100u;
                    Log.Line("WM_DPICHANGED → scale " + _desktopScale + "/" + _deviceScale + ", re-pushing"
                             + (inDrag ? " (mid-drag: keeping resolution " + _lastPushed.Width + "x" + _lastPushed.Height + ")" : ""));
                    Size keep = _lastPushed;
                    _lastPushed = Size.Empty;   // scale-only change must bypass the size dedup
                    if (inDrag && !keep.IsEmpty) PushResolution(keep.Width, keep.Height);
                    else PushResolution();
                    RepositionFsButton();
                }));
            }

            // Self-heal for borderless fullscreen. The WM_DISPLAYCHANGE re-apply above is NOT sufficient:
            // when the RDP session hosting THIS desktop disconnects and reconnects (device → vps1 → vps2
            // nesting, outer connection dropped and re-established), the system repositions windows — it
            // shoves our off-screen caption back on-screen — and that shove can land AFTER our deferred
            // re-apply ran (several resolution changes fire in a burst on reconnect), or with NO display
            // change at all (reconnect at the same resolution). Result: min/max/close visible again while
            // _fullscreen is still true (bracket button gone, ▼ still parked at the edge) and nothing ever
            // fixes it. Any external move/resize lands here as WM_WINDOWPOSCHANGED: if the client no longer
            // covers the monitor, re-assert the fullscreen geometry. _applyingFsGeom keeps us from reacting
            // to our own SetWindowPos (no feedback loop); _fsRecheckPending coalesces a burst of repositions
            // into one deferred fix, re-checked after the dust settles so a fix that's become moot is skipped.
            if (m.Msg == WM_WINDOWPOSCHANGED && _fullscreen && !_applyingFsGeom && !_fsRecheckPending
                && WindowState == FormWindowState.Normal && !FsClientCoversMonitor())
            {
                _fsRecheckPending = true;
                BeginInvoke((Action)(() =>
                {
                    _fsRecheckPending = false;
                    if (IsDisposed || !_fullscreen || WindowState != FormWindowState.Normal) return;
                    if (FsClientCoversMonitor()) return;
                    Log.Line("fullscreen client no longer covers the monitor (external reposition, e.g. host session reconnect) → re-applying geometry");
                    ApplyFullscreenGeometry();
                    RepositionFsButton();
                }));
            }
        }

        // True while borderless-fullscreen's client area still covers the whole monitor. Cheap enough to
        // run on every WM_WINDOWPOSCHANGED; uses ≥-coverage (not equality) so an over-stretched rect from
        // a stale Screen read never counts as "broken" and triggers churn.
        private bool FsClientCoversMonitor()
        {
            if (!IsHandleCreated) return true;
            Rectangle mon = Screen.FromControl(this).Bounds;
            Rectangle cli = RectangleToScreen(ClientRectangle);
            return cli.Left <= mon.Left && cli.Top <= mon.Top
                && cli.Right >= mon.Right && cli.Bottom >= mon.Bottom;
        }
        private const int WM_NCACTIVATE = 0x0086;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DPICHANGED = 0x02E0;
        private const int WM_WINDOWPOSCHANGED = 0x0047;
        private bool _applyingFsGeom;     // true during our own fullscreen SetWindowPos → self-heal ignores it
        private bool _fsRecheckPending;   // a deferred coverage re-check is already queued

        private const int WM_ENTERSIZEMOVE = 0x0231;
        private const int WM_EXITSIZEMOVE = 0x0232;
        private const int WM_SIZE = 0x0005;
        private const int SIZE_RESTORED = 0, SIZE_MAXIMIZED = 2;
        private const int WM_SYSCOMMAND = 0x0112;
        private const int SC_MOVE = 0xF010;   // caption drag arrives as 0xF012 → mask with 0xFFF0
        private bool _inSizeMove;
        private bool _suppressPush;   // true while a programmatic maximize round-trip runs, to skip its WM_SIZE pushes
        private Size _sizeMoveStartClient;   // ClientSize when the sizemove loop began: unchanged at exit = pure move
        private bool _moveFromMaximized;     // current SC_MOVE started on a maximized window (Windows restores it to drag);
                                             // cleared at WM_EXITSIZEMOVE, so the drag's restore WM_SIZE never pushes
        private Size _lastPushed;
        private uint _desktopScale = 100, _deviceScale = 100;   // remote DPI (% / device factor) for this client
        private bool _scaleApplied;                              // post-connect scale re-send done
        private int _scaleRetries;                               // consecutive failed post-connect pushes

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        // This window's TRUE per-monitor DPI scale. Must NOT be Control.DeviceDpi: with no app.config high-DPI
        // section (deliberately absent — single portable exe) .NET FW 4.8 freezes DeviceDpi at the system DPI
        // captured when the process started and never updates it on WM_DPICHANGED, so on a mixed-DPI desktop it
        // reports the PRIMARY monitor's scale. GetDpiForWindow is per-window and correct (and honestly returns
        // 96 in 100%拉伸 mode, where the process is DPI-virtualized and coordinates really are 96-dpi).
        internal float DpiScale()   // internal: FsButtonPopup sizes its latency text with the same scale as the disc
        {
            try { if (IsHandleCreated) { uint d = GetDpiForWindow(Handle); if (d >= 48) return d / 96f; } } catch { }
            return DeviceDpi / 96f;
        }

        // NOTE: pre-connect IMsRdpExtendedSettings pushes (the old SetExtProperty helper) were removed on
        // 2026-07-18 — connect-time scale crashed mstscax natively on reconnect to a different-DPI session.
        // The interface declaration stays in RdpAxHost.cs (with the mandatory-DISPID lore) for future use.

        // Resize the live RDP session to the host control's current pixel size (used after a user drag).
        private bool PushResolution() => PushResolution(_host != null ? _host.ClientSize.Width : 0,
                                                        _host != null ? _host.ClientSize.Height : 0);

        // Resize the live RDP session so the server re-renders crisply at the given size (and at the client's
        // DPI scale) instead of SmartSizing-scaling the cached bitmap. RDP requires an even width. Returns true
        // if the settings were applied; _lastPushed is updated only on success so a too-early failure can retry.
        private bool PushResolution(int targetW, int targetH)
        {
            if (_rdp == null || Connected() != 1) return false;
            // Minimized: the host's client area is 0×0, which the clamp below would turn into a 640×480 push —
            // the remote then reflows its desktop to that and back on restore. Never push while minimized;
            // the restore WM_SIZE(SIZE_RESTORED/MAXIMIZED) pushes the real size (and current scale).
            if (WindowState == FormWindowState.Minimized) return false;
            int w = Math.Max(640, targetW) & ~1;
            int h = Math.Max(480, targetH);
            if (w == _lastPushed.Width && h == _lastPushed.Height) return true;
            try
            {
                _rdp.UpdateSessionDisplaySettings((uint)w, (uint)h, (uint)w, (uint)h, 0u, _desktopScale, _deviceScale);
                _lastPushed = new Size(w, h);
                Log.Line("UpdateSessionDisplaySettings " + w + "x" + h + " scale=" + _desktopScale + "/" + _deviceScale);
                return true;
            }
            catch (Exception ex) { Log.Line("UpdateSessionDisplaySettings FAIL " + ex.Message); return false; }
        }

        // Bounds for a "4th caption button" sitting flush-left of the system minimize button: width =
        // minimize button width, vertical extent = the full caption height (the reported button rect is
        // only ~half the caption tall, so we use rcTitleBar's height to fill it like the real buttons do).
        private bool TryGetCaptionButtonBounds(out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            if (!IsHandleCreated) return false;
            var ti = new TITLEBARINFOEX
            {
                cbSize = Marshal.SizeOf(typeof(TITLEBARINFOEX)),
                rgstate = new int[6],
                rgrect = new RECT[6]
            };
            SendMessage(Handle, WM_GETTITLEBARINFOEX, IntPtr.Zero, ref ti);
            RECT mn = ti.rgrect[2];      // minimize button
            int mw = mn.Right - mn.Left;
            if (mw <= 0) return false;
            // Vertical extent = from the VISIBLE top of the caption down to the minimize button's bottom, so
            // our glyph centres exactly where the system glyphs do. Measured truth: when maximized the window
            // top sits 8px off-screen and Windows draws the caption glyphs near the screen top (center y≈9.5),
            // but WM_GETTITLEBARINFOEX reports the minimize rect at y8..22 — cloning that rect put us 4px too
            // low. Clamping the top to the visible screen top fixes both Normal and Maximized.
            // Top: for a NORMAL window align with the system minimize button's own top (mn.Top) so we don't paint
            // over the window's thin top border / sit higher than min·max·close — that 1-2px white strip at the
            // very top was the visible difference. For a MAXIMIZED window the window top is pushed off-screen
            // (~-8) and the glyphs render near the screen top, so clamp up to the visible screen top instead.
            int top = (WindowState == FormWindowState.Maximized)
                ? Math.Min(mn.Top, Math.Max(Bounds.Top, Screen.FromHandle(Handle).Bounds.Top))
                : mn.Top;
            int height = mn.Bottom - top;
            if (height <= 0) return false;
            _capBtnW = mw; _capBtnMeasured = true;   // remember for fullscreen ▼ placement
            _capRightOffset = Bounds.Right - mn.Left;   // window-right → min-button-left gap (constant on resize)
            _capBtnHeight = height;
            _capTopOffset = top - Bounds.Top;           // to track the top during a live drag
            bounds = new Rectangle(mn.Left - mw, top, mw, height);
            return true;
        }

        protected override void OnMove(EventArgs e) { base.OnMove(e); RepositionFsButton(); }
        protected override void OnResize(EventArgs e) { base.OnResize(e); RepositionFsButton(); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _done = true;          // ignore the OnDisconnected that our own Disconnect() will raise
            _poll.Stop();
            // Kill the pre-connect command tree: closing the job handle terminates every process in it.
            try { if (_precmdJob != null) { _precmdJob.Dispose(); _precmdJob = null; } } catch { }
            try { if (_precmdProc != null) { _precmdProc.Dispose(); _precmdProc = null; } } catch { }
            try { if (_fsButton != null) { _fsButton.Close(); _fsButton.Dispose(); _fsButton = null; } } catch { }
            try { if (_rdp != null && Connected() != 0) _rdp.Disconnect(); } catch { }
            // After the control has disconnected: stop accepting and drop the loopback listener. The pump
            // threads are background threads and die with the process anyway.
            try { if (_relay != null) { _relay.Dispose(); _relay = null; } } catch { }
            try
            {
                if (_rdp != null && _onDisc != null)
                {
                    ComEventsHelper.Remove(_rdp, IMsTscAxEvents, DISPID_OnConnected, _onConn);
                    ComEventsHelper.Remove(_rdp, IMsTscAxEvents, DISPID_OnDisconnected, _onDisc);
                    ComEventsHelper.Remove(_rdp, IMsTscAxEvents, DISPID_OnFatalError, _onFatal);
                    if (_onNet != null) ComEventsHelper.Remove(_rdp, IMsTscAxEvents, DISPID_OnNetworkStatusChanged, _onNet);
                }
            }
            catch { }
            base.OnFormClosing(e);
        }

        public static int Run(SessionArgs args)
        {
            Application.Run(new SessionForm(args));
            return 0;
        }
    }
}
