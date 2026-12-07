using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Mrdp.Session
{
    // Loopback round-trip checks for ProxyRelay (`mrdp --selftest`). A fake SOCKS5 / HTTP-CONNECT proxy is
    // stood up on 127.0.0.1, the relay is pointed at it, and a client socket drives the relay exactly the way
    // MsTscAx would. This is the only automated coverage the proxy path can have — the real thing needs a
    // proxy *and* an RDP server — so it deliberately checks the wire bytes (that the target host reaches the
    // proxy UNRESOLVED, that auth is sent) and the failure messages, not just "it connected".
    internal static class ProxyRelayTest
    {
        private const string TargetHost = "rdp.internal.invalid";   // never resolvable locally — remote DNS only
        private const int TargetPort = 3389;

        public static void Run(Action<bool, string> check)
        {
            // ── SOCKS5, no auth ────────────────────────────────────────────────
            using (var proxy = new FakeProxy(FakeProxy.Mode.Socks5NoAuth))
            using (var relay = new ProxyRelay(ProxyRelay.KindSocks5, "127.0.0.1", proxy.Port, "", "", TargetHost, TargetPort))
            {
                relay.Start();
                string echo = RoundTrip(relay.LocalPort, "hello-socks5");
                check(echo == "hello-socks5", "SOCKS5 no-auth tunnel relays bytes both ways");
                check(proxy.WaitTarget() == TargetHost + ":" + TargetPort,
                      "SOCKS5 sends the hostname unresolved (remote DNS), with the right port");
            }

            // ── SOCKS5, username/password ──────────────────────────────────────
            using (var proxy = new FakeProxy(FakeProxy.Mode.Socks5Auth) { User = "u", Pass = "p@ss" })
            using (var relay = new ProxyRelay(ProxyRelay.KindSocks5, "127.0.0.1", proxy.Port, "u", "p@ss", TargetHost, TargetPort))
            {
                relay.Start();
                check(RoundTrip(relay.LocalPort, "auth-ok") == "auth-ok", "SOCKS5 username/password auth accepted");
            }

            using (var proxy = new FakeProxy(FakeProxy.Mode.Socks5Auth) { User = "u", Pass = "right" })
            using (var relay = new ProxyRelay(ProxyRelay.KindSocks5, "127.0.0.1", proxy.Port, "u", "wrong", TargetHost, TargetPort))
            {
                relay.Start();
                RoundTrip(relay.LocalPort, "nope");
                check(WaitError(relay, "用户名或密码错误"), "SOCKS5 wrong password -> readable auth error");
            }

            // ── SOCKS5, proxy refuses the CONNECT (REP=5 connection refused) ───
            using (var proxy = new FakeProxy(FakeProxy.Mode.Socks5Refuse))
            using (var relay = new ProxyRelay(ProxyRelay.KindSocks5, "127.0.0.1", proxy.Port, "", "", TargetHost, TargetPort))
            {
                relay.Start();
                RoundTrip(relay.LocalPort, "nope");
                check(WaitError(relay, "目标拒绝连接"), "SOCKS5 CONNECT rejected -> readable reason");
            }

            // ── HTTP CONNECT ───────────────────────────────────────────────────
            using (var proxy = new FakeProxy(FakeProxy.Mode.HttpOk))
            using (var relay = new ProxyRelay(ProxyRelay.KindHttp, "127.0.0.1", proxy.Port, "user", "pw", TargetHost, TargetPort))
            {
                relay.Start();
                check(RoundTrip(relay.LocalPort, "hello-http") == "hello-http", "HTTP CONNECT tunnel relays bytes both ways");
                check(proxy.WaitTarget() == TargetHost + ":" + TargetPort, "HTTP CONNECT request-target is host:port");
                check(proxy.AuthHeader == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pw")),
                      "HTTP CONNECT sends Proxy-Authorization: Basic");
            }

            using (var proxy = new FakeProxy(FakeProxy.Mode.Http407))
            using (var relay = new ProxyRelay(ProxyRelay.KindHttp, "127.0.0.1", proxy.Port, "", "", TargetHost, TargetPort))
            {
                relay.Start();
                RoundTrip(relay.LocalPort, "nope");
                check(WaitError(relay, "代理要求认证"), "HTTP 407 -> readable auth error");
            }

            // ── the launcher → child hand-off (flag names + the env var for the password) ──
            Environment.SetEnvironmentVariable(SessionArgs.ProxyPasswordEnvVar, "pw 密码");
            var sa = SessionArgs.FromCommandLine(new[]
            {
                "--session", "--host", "srv:3390",
                "--proxy", "1", "--proxyhost", "10.0.0.1", "--proxyport", "8080", "--proxyuser", "pu"
            });
            check(sa.UseProxy && sa.ProxyKind == ProxyRelay.KindHttp && sa.ProxyHost == "10.0.0.1"
                  && sa.ProxyPort == 8080 && sa.ProxyUsername == "pu" && sa.ProxyPassword == "pw 密码",
                  "session child parses the launcher's proxy flags + password env var");
            check(Environment.GetEnvironmentVariable(SessionArgs.ProxyPasswordEnvVar) == null,
                  "proxy password env var is cleared after being read");
            check(!SessionArgs.FromCommandLine(new[] { "--session", "--host", "srv" }).UseProxy,
                  "no proxy flags -> direct connection");
            // A malformed proxy config must FAIL, not silently connect direct.
            check(SessionArgs.FromCommandLine(new[] { "--session", "--proxy", "0", "--proxyhost", "" }).UseProxy,
                  "proxy requested but host empty -> still UseProxy (fails loudly, never falls back to direct)");
            check(!SessionArgs.FromCommandLine(new[] { "--session", "--proxy", "xyz" }).UseProxy,
                  "unparsable --proxy kind -> direct, not a silent SOCKS5 attempt");
            bool threw = false;
            try { new ProxyRelay(ProxyRelay.KindSocks5, "", 1080, "", "", TargetHost, TargetPort); }
            catch (ArgumentException) { threw = true; }
            check(threw, "ProxyRelay rejects an empty proxy host");
            threw = false;
            try { new ProxyRelay(ProxyRelay.KindSocks5, "127.0.0.1", 0, "", "", TargetHost, TargetPort); }
            catch (ArgumentException) { threw = true; }
            check(threw, "ProxyRelay rejects an out-of-range proxy port");

            // ── proxy not listening at all ─────────────────────────────────────
            using (var relay = new ProxyRelay(ProxyRelay.KindSocks5, "127.0.0.1", ClosedPort(), "", "", TargetHost, TargetPort))
            {
                relay.Start();
                RoundTrip(relay.LocalPort, "nope");
                check(WaitError(relay, null), "unreachable proxy -> relay records an error instead of hanging");
            }
        }

        // Drive the relay the way the RDP control would: connect, send, read whatever comes back.
        private static string RoundTrip(int port, string payload)
        {
            try
            {
                using (var c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000)) return "";
                    c.EndConnect(ar);
                    var s = c.GetStream();
                    s.ReadTimeout = 5000; s.WriteTimeout = 5000;
                    byte[] tx = Encoding.UTF8.GetBytes(payload);
                    s.Write(tx, 0, tx.Length);
                    var rx = new byte[256];
                    int n = s.Read(rx, 0, rx.Length);
                    return n > 0 ? Encoding.UTF8.GetString(rx, 0, n) : "";
                }
            }
            catch { return ""; }
        }

        // LastError is set on the relay's worker thread; give it a moment. `contains` null = any error will do.
        private static bool WaitError(ProxyRelay relay, string contains)
        {
            for (int i = 0; i < 100; i++)
            {
                string e = relay.LastError;
                if (!string.IsNullOrEmpty(e)) return contains == null || e.IndexOf(contains, StringComparison.Ordinal) >= 0;
                Thread.Sleep(30);
            }
            return false;
        }

        private static int ClosedPort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();     // bound then released → nothing is listening there
            return p;
        }

        // ── A minimal scripted proxy: does one handshake, then echoes the tunnel ──
        private sealed class FakeProxy : IDisposable
        {
            public enum Mode { Socks5NoAuth, Socks5Auth, Socks5Refuse, HttpOk, Http407 }

            public string User = "", Pass = "";
            public volatile string AuthHeader;         // HTTP: the Proxy-Authorization value the relay sent
            private volatile string _target;           // "host:port" as requested through the proxy
            private readonly ManualResetEventSlim _gotTarget = new ManualResetEventSlim(false);
            private readonly TcpListener _listener;
            private readonly Mode _mode;
            private volatile bool _stop;

            public int Port { get; private set; }

            public FakeProxy(Mode mode)
            {
                _mode = mode;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                new Thread(Accept) { IsBackground = true }.Start();
            }

            public string WaitTarget() { return _gotTarget.Wait(5000) ? _target : null; }

            public void Dispose() { _stop = true; try { _listener.Stop(); } catch { } }

            private void Accept()
            {
                while (!_stop)
                {
                    TcpClient c;
                    try { c = _listener.AcceptTcpClient(); } catch { break; }
                    new Thread(() => Serve(c)) { IsBackground = true }.Start();
                }
            }

            private void Serve(TcpClient c)
            {
                try
                {
                    var s = c.GetStream();
                    s.ReadTimeout = 5000; s.WriteTimeout = 5000;
                    bool tunnel = _mode == Mode.HttpOk || _mode == Mode.Http407 ? ServeHttp(s) : ServeSocks5(s);
                    if (!tunnel) return;
                    s.ReadTimeout = Timeout.Infinite;
                    var buf = new byte[4096];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0) s.Write(buf, 0, n);   // echo the tunnel
                }
                catch { }
                finally { try { c.Close(); } catch { } }
            }

            private bool ServeSocks5(NetworkStream s)
            {
                var head = new byte[2];
                ReadFull(s, head, 2);
                var methods = new byte[head[1]];
                ReadFull(s, methods, methods.Length);
                bool wantAuth = _mode == Mode.Socks5Auth;
                s.Write(new byte[] { 5, (byte)(wantAuth ? 2 : 0) }, 0, 2);
                if (wantAuth)
                {
                    var v = new byte[2];
                    ReadFull(s, v, 2);                       // ver + ulen
                    var u = new byte[v[1]]; ReadFull(s, u, u.Length);
                    var pl = new byte[1]; ReadFull(s, pl, 1);
                    var p = new byte[pl[0]]; ReadFull(s, p, p.Length);
                    bool ok = Encoding.UTF8.GetString(u) == User && Encoding.UTF8.GetString(p) == Pass;
                    s.Write(new byte[] { 1, (byte)(ok ? 0 : 1) }, 0, 2);
                    if (!ok) return false;
                }

                var req = new byte[4];
                ReadFull(s, req, 4);                          // ver cmd rsv atyp
                string host;
                if (req[3] == 3)
                {
                    var l = new byte[1]; ReadFull(s, l, 1);
                    var hb = new byte[l[0]]; ReadFull(s, hb, hb.Length);
                    host = Encoding.UTF8.GetString(hb);
                }
                else
                {
                    var ab = new byte[req[3] == 1 ? 4 : 16];
                    ReadFull(s, ab, ab.Length);
                    host = new IPAddress(ab).ToString();
                }
                var pb = new byte[2]; ReadFull(s, pb, 2);
                _target = host + ":" + ((pb[0] << 8) | pb[1]);
                _gotTarget.Set();

                byte rep = (byte)(_mode == Mode.Socks5Refuse ? 5 : 0);
                s.Write(new byte[] { 5, rep, 0, 1, 0, 0, 0, 0, 0, 0 }, 0, 10);
                return rep == 0;
            }

            private bool ServeHttp(NetworkStream s)
            {
                var sb = new StringBuilder();
                var one = new byte[1];
                while (sb.Length < 4 || sb[sb.Length - 4] != '\r' || sb[sb.Length - 3] != '\n'
                                     || sb[sb.Length - 2] != '\r' || sb[sb.Length - 1] != '\n')
                {
                    ReadFull(s, one, 1);
                    sb.Append((char)one[0]);
                    if (sb.Length > 8192) return false;
                }
                string[] lines = sb.ToString().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                string[] first = lines[0].Split(' ');
                if (first.Length >= 2 && first[0] == "CONNECT") { _target = first[1]; _gotTarget.Set(); }
                foreach (string l in lines)
                    if (l.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                        AuthHeader = l.Substring("Proxy-Authorization:".Length).Trim();

                string resp = _mode == Mode.Http407
                    ? "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"x\"\r\n\r\n"
                    : "HTTP/1.1 200 Connection established\r\n\r\n";
                byte[] rb = Encoding.ASCII.GetBytes(resp);
                s.Write(rb, 0, rb.Length);
                return _mode == Mode.HttpOk;
            }

            private static void ReadFull(NetworkStream s, byte[] b, int len)
            {
                int off = 0;
                while (len > 0)
                {
                    int n = s.Read(b, off, len);
                    if (n <= 0) throw new IOException("eof");
                    off += n; len -= n;
                }
            }
        }
    }
}
