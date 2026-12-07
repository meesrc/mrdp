using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Mrdp.Store
{
    // Headless crypto round-trip check (`mrdp --selftest`). Proves the BCrypt AES-256-GCM path, the v2:
    // field format, the obfuscated-DEK format and the PBKDF2 password wrap all work end to end. The
    // on-disk byte layout is fixed by construction (see Crypto.cs); this verifies the engine end to end.
    internal static class SelfTest
    {
        [DllImport("kernel32.dll")] private static extern bool AttachConsole(int dwProcessId);

        public static int Run()
        {
            AttachConsole(-1);   // ATTACH_PARENT_PROCESS — so output shows when run from a console
            int failed = 0;
            Action<bool, string> check = (ok, name) =>
            {
                Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name);
                if (!ok) failed++;
            };

            byte[] dek = Crypto.RandomBytes(32);

            // v2: field round-trip
            string plain = "domain\\admin  密码:P@ss 🔐";
            string enc = Crypto.V2Encrypt(dek, plain);
            check(enc.StartsWith("v2:"), "v2 prefix present");
            check(Crypto.V2Decrypt(dek, enc) == plain, "v2 encrypt/decrypt round-trip (utf-8 + unicode)");
            check(Crypto.V2Decrypt(Crypto.RandomBytes(32), enc) == "", "v2 wrong key -> empty (auth fails closed)");

            // AEAD layout: nonce(12) + ct + tag(16)
            byte[] msg = Encoding.UTF8.GetBytes("hello gcm");
            byte[] blob = Crypto.AeadSeal(dek, msg, Crypto.RandomBytes(12));
            check(blob != null && blob.Length == 12 + msg.Length + 16, "AEAD blob length = nonce+ct+tag");
            byte[] back = Crypto.AeadOpen(dek, blob);
            check(back != null && Encoding.UTF8.GetString(back) == "hello gcm", "AEAD open round-trip");
            blob[20] ^= 0xff;
            check(Crypto.AeadOpen(dek, blob) == null, "AEAD tamper detected -> null");

            // obfuscated DEK
            string obf = Crypto.ObfuscateDek(dek);
            check(obf.StartsWith("obf1$"), "obf1$ prefix present");
            byte[] de = Crypto.DeobfuscateDek(obf);
            check(de != null && Convert.ToBase64String(de) == Convert.ToBase64String(dek), "obfuscate/deobfuscate round-trip");

            // password wrap (PBKDF2-SHA256 600k)
            string wrap = Crypto.WrapDekPw(dek, "correct horse");
            check(wrap != null && wrap.StartsWith("pbkdf2-sha256$600000$"), "pbkdf2 wrap header (600k iters)");
            byte[] un = Crypto.UnwrapDekPw(wrap, "correct horse");
            check(un != null && Convert.ToBase64String(un) == Convert.ToBase64String(dek), "pbkdf2 unwrap with right password");
            check(Crypto.UnwrapDekPw(wrap, "wrong") == null, "pbkdf2 wrong password -> null");

            // Full data pipeline: encrypt-on-write → SQLite → read-back-and-decrypt (the real persistence path)
            string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mrdp_selftest_" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var db = Db.Open(tmp))
                {
                    check(db != null && db.IsUnlocked, "fresh DB opens + DEK minted");
                    var rec = new ConnectionRecord
                    {
                        Name = "测试服务器", Host = "10.0.0.5:3399", Username = "administrator",
                        Password = "S3cr3t!密码", Domain = "CORP",
                        WindowMode = ConnectionRecord.WinModeMaximized,
                        PrecmdEnabled = true, Precmd = "ping 10.0.0.5",
                        DpiMode = ConnectionRecord.DpiMode100Native
                    };
                    // Proxy row first, so the connection can reference a real id.
                    var prx = new ProxyRecord
                    {
                        Name = "跳板机", Kind = ProxyRecord.KindSocks5, Host = "10.9.9.9", Port = 1080,
                        Username = "proxyuser", Password = "pr0xy!密码"
                    };
                    long pid = db.InsertProxy(prx);
                    check(pid > 0, "insert proxy");
                    var plist = db.ListProxies();
                    var pgot = plist.Count == 1 ? plist[0] : null;
                    check(pgot != null && pgot.Name == prx.Name && pgot.Host == prx.Host && pgot.Port == 1080
                          && pgot.Kind == ProxyRecord.KindSocks5 && pgot.Username == prx.Username
                          && pgot.Password == prx.Password,
                          "proxy fields decrypt back identically");
                    rec.ProxyEnabled = true; rec.ProxyId = pid;
                    long id = db.Insert(rec);
                    check(id > 0, "insert connection");
                    var list = db.List();
                    check(list.Count == 1, "list returns the row");
                    var got = list.Count == 1 ? list[0] : null;
                    check(got != null && got.Name == rec.Name && got.Host == rec.Host
                          && got.Password == rec.Password && got.Domain == rec.Domain
                          && got.WindowMode == ConnectionRecord.WinModeMaximized
                          && got.PrecmdEnabled && got.Precmd == rec.Precmd
                          && got.DpiMode == ConnectionRecord.DpiMode100Native
                          && got.ProxyEnabled && got.ProxyId == pid,
                          "all fields decrypt back identically (incl. unicode password)");
                    // `rec` never sets ColorDepth, so this pins the NEW-connection default end to end
                    // (record → insert → read back). The literal is deliberate: comparing only against the
                    // constant would pass no matter what the constant became.
                    check(got != null && got.ColorDepth == 16
                          && ConnectionRecord.DefaultColorDepth == 16,
                          "new connection defaults to 16-bit color and round-trips");

                    // 全局默认代理 (app_meta) round-trip.
                    check(db.SetGlobalProxy(true, pid) && db.GlobalProxyEnabled() && db.GlobalProxyId() == pid,
                          "global default proxy persists");
                    // Deleting a proxy must clear both the referencing connection and the global default,
                    // so nothing is left pointing at a row that no longer exists.
                    check(db.RemoveProxy(pid), "delete proxy");
                    var after = db.List();
                    check(after.Count == 1 && !after[0].ProxyEnabled && after[0].ProxyId == 0,
                          "deleting a proxy clears the connections referencing it");
                    check(!db.GlobalProxyEnabled() && db.GlobalProxyId() == 0,
                          "deleting a proxy clears the global default");
                }
                // Re-open: DEK must be recoverable from the obfuscated meta (portable, no password).
                using (var db2 = Db.Open(tmp))
                {
                    var list = db2.List();
                    check(list.Count == 1 && list[0].Password == "S3cr3t!密码", "reopen + decrypt persists across sessions");
                }
            }
            finally { try { System.IO.File.Delete(tmp); } catch { } }

            // 代理转发 (ProxyRelay): loopback round-trip through a scripted fake SOCKS5 / HTTP proxy.
            Mrdp.Session.ProxyRelayTest.Run(check);

            Console.WriteLine(failed == 0 ? "\nALL SELFTESTS PASSED" : "\n" + failed + " SELFTEST(S) FAILED");
            return failed == 0 ? 0 : 1;
        }
    }
}
