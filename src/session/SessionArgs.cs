using System;

namespace Mrdp.Session
{
    // Parsed parameters for a session child process. Non-secret fields come from the command line; the
    // password comes from the private env var MRDP_SESSION_PASSWORD, read once and immediately cleared
    // (keep secrets off the command line).
    public sealed class SessionArgs
    {
        public long Id;
        public string Name = "";       // window title
        public string Host = "";       // host or host:port
        public string Username = "";
        public string Domain = "";
        public string Password = "";   // sourced from env, not argv
        // 连接边框 (ConnectionRecord.WinMode*): 0=默认窗口 1=无边框全屏 2=全屏(最大化)
        public int WindowMode;
        public bool Borderless { get { return WindowMode == Store.ConnectionRecord.WinModeBorderless; } }
        public bool Maximized { get { return WindowMode == Store.ConnectionRecord.WinModeMaximized; } }
        public bool DisableClipboard;  // true → turn off clipboard redirection (no copy-paste to/from local)
        public int DpiMode;            // 远端缩放: 0=自适应 1=100%拉伸(DPI-virtualized) 2=100%清晰1:1(smaller)
        public int ColorDepth = 32;    // bits; lower saves bandwidth
        public bool LogEnabled;        // --log: the launcher passes it only when logging is turned on
        public string Precmd = "";     // pre-connect command; sourced from env (may contain secrets), not argv

        // 代理 (ProxyRelay). -1 = 直连; 否则 ProxyRelay.KindSocks5 / KindHttp. The launcher has already
        // resolved 「连接自己的代理」 vs 「全局默认代理」 — the child just uses what it is handed.
        public int ProxyKind = -1;
        public string ProxyHost = "";
        public int ProxyPort;
        public string ProxyUsername = "";
        public string ProxyPassword = "";   // sourced from env, not argv
        // Deliberately does NOT also require a valid host/port: a malformed proxy config must FAIL LOUDLY,
        // not silently fall back to a direct connection. ProxyRelay's constructor rejects an empty host or an
        // out-of-range port with a message the 连接结束 box shows. Connecting direct when the user asked for
        // a proxy would send the traffic somewhere they explicitly did not want it to go.
        public bool UseProxy { get { return ProxyKind >= 0; } }

        public const string PasswordEnvVar = "MRDP_SESSION_PASSWORD";
        public const string PrecmdEnvVar = "MRDP_SESSION_PRECMD";
        public const string ProxyPasswordEnvVar = "MRDP_PROXY_PASSWORD";

        public static SessionArgs FromCommandLine(string[] argv)
        {
            var a = new SessionArgs();
            for (int i = 0; i < argv.Length; i++)
            {
                string k = argv[i];
                Func<string> next = () => (i + 1 < argv.Length) ? argv[++i] : "";
                switch (k)
                {
                    case "--id": long.TryParse(next(), out a.Id); break;
                    case "--name": a.Name = next(); break;
                    case "--host": a.Host = next(); break;
                    case "--user": a.Username = next(); break;
                    case "--domain": a.Domain = next(); break;
                    case "--winmode": int.TryParse(next(), out a.WindowMode); break;
                    case "--noclip": a.DisableClipboard = true; break;
                    case "--dpimode": int.TryParse(next(), out a.DpiMode); break;
                    case "--color": int.TryParse(next(), out a.ColorDepth); break;
                    // Parsed here rather than by scanning argv: in this pass every flag's VALUE is consumed
                    // by its own key, so a connection literally named "--log" can't switch logging on.
                    case "--log": a.LogEnabled = true; break;
                    // Only 0/1 are real kinds. TryParse always assigns its out param (0 on failure), which
                    // would turn a garbled "--proxy xyz" into a silent SOCKS5 attempt — pin it to -1 instead.
                    case "--proxy":
                    {
                        int pk;
                        a.ProxyKind = (int.TryParse(next(), out pk) && pk >= 0 && pk <= 1) ? pk : -1;
                        break;
                    }
                    case "--proxyhost": a.ProxyHost = next(); break;
                    case "--proxyport": int.TryParse(next(), out a.ProxyPort); break;
                    case "--proxyuser": a.ProxyUsername = next(); break;
                }
            }
            a.Password = Environment.GetEnvironmentVariable(PasswordEnvVar) ?? "";
            Environment.SetEnvironmentVariable(PasswordEnvVar, null);  // clear immediately
            a.Precmd = Environment.GetEnvironmentVariable(PrecmdEnvVar) ?? "";
            Environment.SetEnvironmentVariable(PrecmdEnvVar, null);     // clear immediately (may contain secrets)
            a.ProxyPassword = Environment.GetEnvironmentVariable(ProxyPasswordEnvVar) ?? "";
            Environment.SetEnvironmentVariable(ProxyPasswordEnvVar, null);   // clear immediately
            return a;
        }

        // Split "host", "host:port" or "[ipv6]:port" into server + port (0 = default 3389).
        public void SplitHostPort(out string server, out int port)
        {
            server = Host;
            port = 0;
            string h = Host == null ? "" : Host.Trim();
            if (h.StartsWith("["))
            {
                int rb = h.IndexOf(']');
                if (rb > 0)
                {
                    server = h.Substring(1, rb - 1);
                    int c = h.IndexOf(':', rb);
                    if (c > 0) int.TryParse(h.Substring(c + 1), out port);
                }
                return;
            }
            int idx = h.LastIndexOf(':');
            if (idx > 0 && h.IndexOf(':') == idx)  // exactly one ':' → host:port
            {
                server = h.Substring(0, idx);
                int.TryParse(h.Substring(idx + 1), out port);
            }
        }
    }
}
