using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Mrdp.Session
{
    // Local TCP relay that puts the RDP connection through a SOCKS5 / HTTP-CONNECT proxy.
    //
    // MsTscAx has no proxy support of its own and exposes no socket hook, so the only way in is to give it a
    // target it *can* reach: this class listens on 127.0.0.1:<ephemeral>, and for every connection the control
    // opens it dials the proxy, performs the CONNECT handshake to the real host:port, and then pumps bytes both
    // ways. The session form points Server/RDPPort at the loopback listener instead of the real host.
    //
    // Two consequences worth knowing (both documented in 避坑.md):
    //  * The control now believes the server is "127.0.0.1", so the CredSSP/NLA SPN it builds is
    //    TERMSRV/127.0.0.1. Kerberos can't match that and SSPI falls back to NTLM, which works unless the
    //    server enables SPN target-name validation (off by default). A Kerberos-only server will refuse.
    //  * The server certificate's name won't match either — harmless here, since AuthenticationLevel is
    //    already 0 (mrdp does not validate server certificates at all; see CLAUDE.md 现状).
    //
    // Runs entirely inside the session child process, so each session owns its own listener and it dies with
    // the window. The listener is bound to IPAddress.Loopback, so nothing off-box can reach it.
    internal sealed class ProxyRelay : IDisposable
    {
        public const int KindSocks5 = 0, KindHttp = 1;

        private const int HandshakeTimeoutMs = 15000;   // dial + CONNECT negotiation; the pump then runs untimed

        private readonly int _kind;
        private readonly string _proxyHost;
        private readonly int _proxyPort;
        private readonly string _proxyUser, _proxyPass;
        private readonly string _targetHost;   // never resolved locally — the proxy does the DNS
        private readonly int _targetPort;

        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _stopped;
        private volatile string _lastError;

        public int LocalPort { get; private set; }

        // The most recent handshake failure, or null. The RDP control only ever reports "could not connect"
        // for a relay that closed the socket on it, so SessionForm appends this to the 连接结束 box — it is
        // the only place the real reason ("SOCKS5 用户名或密码错误", …) can surface.
        public string LastError { get { return _lastError; } }

        public static string KindName(int kind) { return kind == KindHttp ? "HTTP" : "SOCKS5"; }

        public ProxyRelay(int kind, string proxyHost, int proxyPort, string proxyUser, string proxyPass,
                          string targetHost, int targetPort)
        {
            _kind = kind;
            _proxyHost = (proxyHost ?? "").Trim();
            _proxyPort = proxyPort;
            _proxyUser = proxyUser ?? "";
            _proxyPass = proxyPass ?? "";
            _targetHost = (targetHost ?? "").Trim();
            _targetPort = targetPort;
            if (_proxyHost.Length == 0) throw new ArgumentException("代理地址为空");
            if (_proxyPort < 1 || _proxyPort > 65535) throw new ArgumentException("代理端口无效");
            if (_targetHost.Length == 0) throw new ArgumentException("目标主机为空");
        }

        // Binds the loopback listener and starts accepting. Throws if the port can't be bound.
        public void Start()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "mrdp-proxy-accept" };
            _acceptThread.Start();
        }

        public void Dispose()
        {
            _stopped = true;
            try { if (_listener != null) _listener.Stop(); } catch { }   // unblocks AcceptTcpClient
            _listener = null;
        }

        private void AcceptLoop()
        {
            while (!_stopped)
            {
                TcpClient client;
                try { client = _listener.AcceptTcpClient(); }
                catch { break; }   // listener stopped (Dispose) or faulted — nothing left to accept
                // Only our own process (the in-proc mstscax control) may use the relay. The listener is
                // loopback-only, but loopback is shared by every process and every user on the box — without
                // this, anything local could ride the saved proxy credentials through to the target host for
                // as long as the session is open. Rejected connections are just closed: never dial the proxy.
                int owner = PeerOwnerPid(client);
                if (owner != SelfPid)
                {
                    if (owner < 0) _lastError = "无法校验本地连接来源（GetExtendedTcpTable 失败），已拒绝";
                    Log.Line("proxy: rejected loopback connection from pid=" + owner + " (self=" + SelfPid + ")");
                    try { client.Close(); } catch { }
                    continue;
                }
                var t = new Thread(() => Handle(client)) { IsBackground = true, Name = "mrdp-proxy-conn" };
                t.Start();
            }
        }

        // ── Peer-process check (IPv4 TCP table, iphlpapi) ────────────────────────
        private static readonly int SelfPid = System.Diagnostics.Process.GetCurrentProcess().Id;

        [System.Runtime.InteropServices.DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder,
                                                       int ulAf, int tableClass, uint reserved);
        private const int AF_INET = 2, TCP_TABLE_OWNER_PID_CONNECTIONS = 4;
        private const uint ERROR_INSUFFICIENT_BUFFER = 122;
        private const int RowSize = 24;   // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, pid

        // The PID that owns the CLIENT end of an accepted loopback connection, or -1 if it can't be determined.
        // Looks up the row whose local endpoint is the peer's endpoint and whose remote port is our listener.
        private int PeerOwnerPid(TcpClient accepted)
        {
            try
            {
                var peer = (IPEndPoint)accepted.Client.RemoteEndPoint;
                uint peerAddr = BitConverter.ToUInt32(peer.Address.GetAddressBytes(), 0);   // network order, as in the table
                int size = 0;
                GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    size += 16 * RowSize;   // headroom: the table can grow between the size query and the read
                    IntPtr buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
                    try
                    {
                        uint rc = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
                        if (rc == ERROR_INSUFFICIENT_BUFFER) continue;
                        if (rc != 0) return -1;
                        int n = System.Runtime.InteropServices.Marshal.ReadInt32(buf);
                        for (int i = 0; i < n; i++)
                        {
                            IntPtr row = IntPtr.Add(buf, 4 + i * RowSize);
                            uint localAddr = (uint)System.Runtime.InteropServices.Marshal.ReadInt32(row, 4);
                            int localPort = NetPort(System.Runtime.InteropServices.Marshal.ReadInt32(row, 8));
                            int remotePort = NetPort(System.Runtime.InteropServices.Marshal.ReadInt32(row, 16));
                            if (localAddr == peerAddr && localPort == peer.Port && remotePort == LocalPort)
                                return System.Runtime.InteropServices.Marshal.ReadInt32(row, 20);
                        }
                        return -1;
                    }
                    finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
                }
            }
            catch { }
            return -1;
        }

        // Table ports are DWORDs holding a network-byte-order u16 in the low word.
        private static int NetPort(int v) => ((v & 0xFF) << 8) | ((v >> 8) & 0xFF);

        private void Handle(TcpClient client)
        {
            TcpClient up = null;
            try
            {
                client.NoDelay = true;   // RDP is latency-sensitive: never let Nagle batch input packets
                up = new TcpClient { NoDelay = true };
                // BeginConnect + WaitOne: TcpClient.Connect's own timeout is the OS default (~20s+) and can't
                // be shortened, which would leave the session on a black overlay far too long.
                IAsyncResult ar = up.BeginConnect(_proxyHost, _proxyPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(HandshakeTimeoutMs))
                    throw new IOException("连接代理服务器 " + _proxyHost + ":" + _proxyPort + " 超时");
                up.EndConnect(ar);

                NetworkStream us = up.GetStream();
                us.ReadTimeout = HandshakeTimeoutMs;
                us.WriteTimeout = HandshakeTimeoutMs;
                if (_kind == KindHttp) HttpConnect(us); else Socks5Connect(us);
                us.ReadTimeout = Timeout.Infinite;    // the tunnel itself must never time out
                us.WriteTimeout = Timeout.Infinite;

                _lastError = null;
                Log.Line("proxy: tunnel up → " + _targetHost + ":" + _targetPort);

                NetworkStream cs = client.GetStream();
                TcpClient c1 = client, c2 = up;
                var back = new Thread(() => { Pump(us, cs); CloseBoth(c1, c2); })
                { IsBackground = true, Name = "mrdp-proxy-rx" };
                back.Start();
                Pump(cs, us);          // this thread carries client → proxy until either side ends
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Log.Line("proxy: " + ex.Message);
            }
            finally { CloseBoth(client, up); }
        }

        private static void CloseBoth(TcpClient a, TcpClient b)
        {
            try { if (a != null) a.Close(); } catch { }
            try { if (b != null) b.Close(); } catch { }
        }

        private static void Pump(NetworkStream from, NetworkStream to)
        {
            var buf = new byte[16 * 1024];
            try
            {
                int n;
                while ((n = from.Read(buf, 0, buf.Length)) > 0) { to.Write(buf, 0, n); to.Flush(); }
            }
            catch { }   // either end closing is the normal way a session ends; the caller tears both down
        }

        private static void ReadFull(NetworkStream s, byte[] buf, int off, int len)
        {
            while (len > 0)
            {
                int n = s.Read(buf, off, len);
                if (n <= 0) throw new IOException("代理提前关闭了连接");
                off += n; len -= n;
            }
        }

        private static void Skip(NetworkStream s, int len)
        {
            if (len <= 0) return;
            ReadFull(s, new byte[len], 0, len);
        }

        // ── SOCKS5 (RFC 1928) + username/password auth (RFC 1929) ───────────────
        private void Socks5Connect(NetworkStream s)
        {
            bool canAuth = _proxyUser.Length > 0;
            byte[] greet = canAuth ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 };
            s.Write(greet, 0, greet.Length);

            var r = new byte[2];
            ReadFull(s, r, 0, 2);
            if (r[0] != 5) throw new IOException("对端不是 SOCKS5 代理（握手版本 " + r[0] + "）");
            if (r[1] == 0xFF)
                throw new IOException(canAuth ? "SOCKS5 代理拒绝了用户名/密码认证" : "SOCKS5 代理需要认证，请填写用户名和密码");
            if (r[1] == 2)
            {
                byte[] u = Encoding.UTF8.GetBytes(_proxyUser), p = Encoding.UTF8.GetBytes(_proxyPass);
                if (u.Length > 255 || p.Length > 255) throw new IOException("SOCKS5 用户名或密码过长（上限 255 字节）");
                var auth = new byte[3 + u.Length + p.Length];
                int i = 0;
                auth[i++] = 1; auth[i++] = (byte)u.Length;
                Buffer.BlockCopy(u, 0, auth, i, u.Length); i += u.Length;
                auth[i++] = (byte)p.Length;
                Buffer.BlockCopy(p, 0, auth, i, p.Length);
                s.Write(auth, 0, auth.Length);

                var ra = new byte[2];
                ReadFull(s, ra, 0, 2);
                if (ra[1] != 0) throw new IOException("SOCKS5 用户名或密码错误");
            }
            else if (r[1] != 0) throw new IOException("SOCKS5 代理选择了不支持的认证方式 " + r[1]);

            // CONNECT. A hostname is sent as ATYP=3 rather than resolved here, so DNS happens on the proxy
            // side — the whole point of a proxy for a host only it can see.
            var req = new MemoryStream();
            req.WriteByte(5); req.WriteByte(1); req.WriteByte(0);
            IPAddress ip;
            if (IPAddress.TryParse(_targetHost, out ip))
            {
                byte[] ab = ip.GetAddressBytes();
                req.WriteByte((byte)(ab.Length == 4 ? 1 : 4));
                req.Write(ab, 0, ab.Length);
            }
            else
            {
                byte[] hb = Encoding.UTF8.GetBytes(_targetHost);
                if (hb.Length > 255) throw new IOException("目标主机名过长");
                req.WriteByte(3); req.WriteByte((byte)hb.Length); req.Write(hb, 0, hb.Length);
            }
            req.WriteByte((byte)(_targetPort >> 8)); req.WriteByte((byte)(_targetPort & 0xff));
            byte[] rb = req.ToArray();
            s.Write(rb, 0, rb.Length);

            var rep = new byte[4];
            ReadFull(s, rep, 0, 4);
            if (rep[0] != 5) throw new IOException("SOCKS5 应答格式错误");
            if (rep[1] != 0)
                throw new IOException("代理无法连接 " + _targetHost + ":" + _targetPort + " —— " + Socks5Error(rep[1]));
            // Consume BND.ADDR + BND.PORT so the stream starts exactly at the tunnelled data.
            switch (rep[3])
            {
                case 1: Skip(s, 4); break;
                case 4: Skip(s, 16); break;
                case 3:
                    var len = new byte[1];
                    ReadFull(s, len, 0, 1);
                    Skip(s, len[0]);
                    break;
                default: throw new IOException("SOCKS5 应答地址类型未知 " + rep[3]);
            }
            Skip(s, 2);
        }

        private static string Socks5Error(byte code)
        {
            switch (code)
            {
                case 1: return "代理内部错误";
                case 2: return "代理规则不允许该连接";
                case 3: return "网络不可达";
                case 4: return "主机不可达";
                case 5: return "目标拒绝连接";
                case 6: return "TTL 超时";
                case 7: return "代理不支持 CONNECT 命令";
                case 8: return "代理不支持该地址类型";
                default: return "错误码 " + code;
            }
        }

        // ── HTTP CONNECT (RFC 7231 §4.3.6) ──────────────────────────────────────
        private void HttpConnect(NetworkStream s)
        {
            // A bare IPv6 literal must be bracketed in the request-target and the Host header.
            string hp = (_targetHost.IndexOf(':') >= 0 ? "[" + _targetHost + "]" : _targetHost) + ":" + _targetPort;
            var sb = new StringBuilder();
            sb.Append("CONNECT ").Append(hp).Append(" HTTP/1.1\r\n");
            sb.Append("Host: ").Append(hp).Append("\r\n");
            if (_proxyUser.Length > 0)
            {
                string cred = Convert.ToBase64String(Encoding.UTF8.GetBytes(_proxyUser + ":" + _proxyPass));
                sb.Append("Proxy-Authorization: Basic ").Append(cred).Append("\r\n");
            }
            sb.Append("Proxy-Connection: Keep-Alive\r\n\r\n");
            byte[] req = Encoding.ASCII.GetBytes(sb.ToString());
            s.Write(req, 0, req.Length);

            // Read the response head one byte at a time up to the blank line: anything read past it would be
            // tunnelled payload, and there is nowhere to push it back.
            var head = new StringBuilder();
            var one = new byte[1];
            int seen = 0;
            while (true)
            {
                ReadFull(s, one, 0, 1);
                head.Append((char)one[0]);
                if (++seen > 8192) throw new IOException("代理返回的响应头过长");
                int L = head.Length;
                if (L >= 4 && head[L - 4] == '\r' && head[L - 3] == '\n' && head[L - 2] == '\r' && head[L - 1] == '\n') break;
                // Bare-LF line endings (sloppy proxies): the head then ends at the first "\n\n". Without this
                // the read blocks until the 15s handshake timeout instead of tunnelling.
                if (L >= 2 && head[L - 2] == '\n' && head[L - 1] == '\n') break;
            }

            string status = head.ToString();
            int nl = status.IndexOf('\r');
            if (nl < 0) nl = status.IndexOf('\n');
            string line = (nl > 0 ? status.Substring(0, nl) : status).Trim();
            string[] parts = line.Split(new[] { ' ' }, 3);
            int code;
            if (parts.Length < 2 || !int.TryParse(parts[1], out code))
                throw new IOException("代理返回了无法解析的响应：" + line);
            if (code == 407) throw new IOException("代理要求认证（用户名或密码错误）");
            if (code / 100 != 2)
                throw new IOException("代理无法连接 " + _targetHost + ":" + _targetPort + " —— " + line);
        }
    }
}
