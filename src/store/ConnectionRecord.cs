namespace Mrdp.Store
{
    // One saved connection. Secret text fields (name/host/username/password/domain/precmd) are stored
    // encrypted with the `v2:` scheme; this object always holds them decrypted in memory.
    public sealed class ConnectionRecord
    {
        public long Id;
        public string Name = "";
        public string Host = "";       // may include :port, e.g. 192.168.0.3:3399 or [::1]:3389
        public string Username = "";
        public string Password = "";
        public string Domain = "";
        // 连接边框 — how the session window opens. Stored in the legacy `fullscreen` column, so the values
        // are chosen for backward compatibility: an old row with fullscreen=1 still means 无边框全屏.
        //   0 默认       — normal captioned window, 6/7 of the work area, centered.
        //   1 无边框全屏 — client covers the whole monitor, taskbar included (the F11 / ▼ state).
        //   2 全屏       — ordinary maximized window (caption + taskbar still visible).
        public const int WinModeDefault = 0, WinModeBorderless = 1, WinModeMaximized = 2;
        public int WindowMode = WinModeDefault;
        public bool PrecmdEnabled;
        public string Precmd = "";
        public long LastUsed;          // unix seconds
        // Session color depth in bits (8/15/16/24/32). Lower = less bandwidth AND less server-side encode
        // work, since the RDP server encodes every changed pixel itself.
        // DefaultColorDepth applies to NEW connections only. Every fallback/repair path elsewhere stays at
        // 32 on purpose: a value already saved (or a legacy row that predates the column) must never be
        // silently downgraded by an upgrade — only a brand-new connection starts at the cheap setting.
        public const int DefaultColorDepth = 16;
        public int ColorDepth = DefaultColorDepth;
        // When true, clipboard redirection is turned off for this session — the remote and the local machine
        // can't share the clipboard, so text/files can't be copied out to (or in from) the local box. Default false.
        public bool DisableClipboard;
        // 远端缩放 mode. The DPI triangle (remote-at-100% / crisp / same-apparent-size) only allows two:
        //   0 自适应     — remote is told the local scale, physical-pixel 1:1: crisp + same size (default).
        //   1 100% 拉伸  — remote stays 100%, session process runs DPI-virtualized so DWM stretches the whole
        //                  window (mRemoteNG-style): same size, interpolation-blurred at >100% local scale.
        //   2 100% 清晰  — remote stays 100% at full physical resolution, 1:1 on screen: pixel-perfect crisp,
        //                  but the remote UI appears smaller (2/3 at 150% local scale).
        public const int DpiModeAdaptive = 0, DpiMode100Stretch = 1, DpiMode100Native = 2;
        public int DpiMode = DpiModeAdaptive;
        // Per-connection proxy. ProxyId references proxies.id; 0 = none picked. ProxyEnabled off means this
        // connection ignores its own pick (the 使用全局默认代理 setting may still apply).
        public bool ProxyEnabled;
        public long ProxyId;

        public ConnectionRecord Clone()
        {
            return new ConnectionRecord
            {
                Id = Id, Name = Name, Host = Host, Username = Username, Password = Password,
                Domain = Domain, WindowMode = WindowMode, PrecmdEnabled = PrecmdEnabled,
                Precmd = Precmd, LastUsed = LastUsed, ColorDepth = ColorDepth,
                DisableClipboard = DisableClipboard, DpiMode = DpiMode,
                ProxyEnabled = ProxyEnabled, ProxyId = ProxyId
            };
        }
    }
}
