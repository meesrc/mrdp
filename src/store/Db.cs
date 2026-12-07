using System;
using System.Collections.Generic;

namespace Mrdp.Store
{
    // SQLite-backed connection store with transparent `v2:` field encryption. Sensitive text columns are
    // stored as `v2:` ciphertext; the DEK and settings live in the app_meta key/value table.
    public sealed class Db : IDisposable
    {
        // app_meta keys.
        private const string MetaDek = "dek_v2";         // legacy DPAPI machine-sealed DEK (no password)
        private const string MetaDekObf = "dek_v2_obf";  // portable obfuscated DEK (no launch password)
        private const string MetaDekPw = "dek_v2_pw";    // password-wrapped DEK
        private const string LpwVerifier = "lpw_verifier"; // legacy launch-password verifier (read-only)
        private const string DpapiPrefix = "dpapi:";

        private IntPtr _conn;
        private byte[] _dek;   // null => locked / no DEK

        private Db(IntPtr conn) { _conn = conn; }

        public bool IsUnlocked => _dek != null;

        public static Db Open(string path)
        {
            IntPtr conn = Sqlite.Open(path);
            if (conn == IntPtr.Zero) return null;
            // Let writers wait for a lock instead of failing with SQLITE_BUSY (e.g. two launcher instances on
            // the same file). Session children never open the DB — they get everything via args + env var.
            Sqlite.sqlite3_busy_timeout(conn, 5000);
            // Zero out the bytes of deleted/updated rows instead of just unlinking them. Without this, a
            // logically-deleted no-password DEK (the obf1$ wrap, recoverable with the public key) lingers in
            // freed pages and survives a file copy — defeating the launch password. Per-connection pragma, so
            // set it on every Open before any write.
            Sqlite.Exec(conn, "PRAGMA secure_delete=ON;");
            Sqlite.Exec(conn,
                "CREATE TABLE IF NOT EXISTS connections ("
                + " id INTEGER PRIMARY KEY AUTOINCREMENT,"
                + " name TEXT NOT NULL,"
                + " host TEXT NOT NULL,"
                + " username TEXT NOT NULL DEFAULT '',"
                + " password TEXT NOT NULL DEFAULT '',"
                + " domain TEXT NOT NULL DEFAULT '',"
                + " last_used INTEGER NOT NULL DEFAULT 0"
                + ");"
                + "CREATE TABLE IF NOT EXISTS app_meta (k TEXT PRIMARY KEY, value TEXT NOT NULL);");
            // Additive migrations (idempotent; ignore "duplicate column" errors).
            Sqlite.Exec(conn, "ALTER TABLE connections ADD COLUMN fullscreen INTEGER NOT NULL DEFAULT 0");
            Sqlite.Exec(conn, "ALTER TABLE connections ADD COLUMN precmd_enabled INTEGER NOT NULL DEFAULT 0");
            Sqlite.Exec(conn, "ALTER TABLE connections ADD COLUMN precmd TEXT NOT NULL DEFAULT ''");
            // Stays 32, NOT ConnectionRecord.DefaultColorDepth: ADD COLUMN backfills every existing row with
            // this value, so lowering it here would silently downgrade the connections of anyone upgrading
            // from a build that predates the column. New connections get the cheaper default via
            // ConnectionRecord; Insert always binds color_depth explicitly, so this only ever backfills.
            Sqlite.Exec(conn, "ALTER TABLE connections ADD COLUMN color_depth INTEGER NOT NULL DEFAULT 32");
            Sqlite.Exec(conn, "ALTER TABLE connections ADD COLUMN disable_clipboard INTEGER NOT NULL DEFAULT 0");
            Sqlite.Exec(conn, "ALTER TABLE connections ADD COLUMN dpi_adaptive INTEGER NOT NULL DEFAULT 1");
            // -1 = unset → derived from the older dpi_adaptive bool on read (1→自适应, 0→100%拉伸).
            Sqlite.Exec(conn, "ALTER TABLE connections ADD COLUMN dpi_mode INTEGER NOT NULL DEFAULT -1");
            Sqlite.Exec(conn, "ALTER TABLE connections ADD COLUMN proxy_enabled INTEGER NOT NULL DEFAULT 0");
            Sqlite.Exec(conn, "ALTER TABLE connections ADD COLUMN proxy_id INTEGER NOT NULL DEFAULT 0");
            // Saved proxies. Text columns are `v2:`-encrypted like the connection columns; kind/port are
            // plain integers (no secret value, and the picker needs them without the DEK).
            Sqlite.Exec(conn,
                "CREATE TABLE IF NOT EXISTS proxies ("
                + " id INTEGER PRIMARY KEY AUTOINCREMENT,"
                + " name TEXT NOT NULL DEFAULT '',"
                + " kind INTEGER NOT NULL DEFAULT 0,"
                + " host TEXT NOT NULL DEFAULT '',"
                + " port INTEGER NOT NULL DEFAULT 1080,"
                + " username TEXT NOT NULL DEFAULT '',"
                + " password TEXT NOT NULL DEFAULT ''"
                + ");");

            var db = new Db(conn);
            db.LoadUnlockedDek();
            return db;
        }

        public void Dispose()
        {
            if (_conn != IntPtr.Zero) { Sqlite.sqlite3_close(_conn); _conn = IntPtr.Zero; }
        }

        private static long NowUnix() => (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

        // ── app_meta helpers ────────────────────────────────────────────────────
        private string GetMeta(string key)
        {
            IntPtr st = Sqlite.Prepare(_conn, "SELECT value FROM app_meta WHERE k=?1");
            if (st == IntPtr.Zero) return null;
            try
            {
                Sqlite.BindText(st, 1, key);
                return Sqlite.sqlite3_step(st) == Sqlite.ROW ? Sqlite.ColumnText(st, 0) : null;
            }
            finally { Sqlite.sqlite3_finalize(st); }
        }

        private bool SetMeta(string key, string value)
        {
            IntPtr st = Sqlite.Prepare(_conn,
                "INSERT INTO app_meta (k, value) VALUES (?1, ?2) ON CONFLICT(k) DO UPDATE SET value=?2");
            if (st == IntPtr.Zero) return false;
            try
            {
                Sqlite.BindText(st, 1, key);
                Sqlite.BindText(st, 2, value);
                return Sqlite.sqlite3_step(st) == Sqlite.DONE;
            }
            finally { Sqlite.sqlite3_finalize(st); }
        }

        private bool DelMeta(string key)
        {
            IntPtr st = Sqlite.Prepare(_conn, "DELETE FROM app_meta WHERE k=?1");
            if (st == IntPtr.Zero) return false;
            try { Sqlite.BindText(st, 1, key); return Sqlite.sqlite3_step(st) == Sqlite.DONE; }
            finally { Sqlite.sqlite3_finalize(st); }
        }

        // Decrypt a legacy stored value: `dpapi:` (DPAPI machine seal) or unprefixed plaintext.
        private static string DecryptLegacy(string stored)
        {
            if (stored.StartsWith(DpapiPrefix))
            {
                byte[] cipher = Crypto.FromHex(stored.Substring(DpapiPrefix.Length));
                if (cipher != null)
                {
                    byte[] plain = KeySealing.UnsealMachine(cipher);
                    if (plain != null) return System.Text.Encoding.UTF8.GetString(plain);
                }
                return "";
            }
            return stored;  // plaintext (oldest rows)
        }

        private void LoadUnlockedDek()
        {
            // Password-protected (new or legacy) → locked until Unlock().
            if (GetMeta(MetaDekPw) != null || GetMeta(LpwVerifier) != null) { _dek = null; return; }

            // No-password mode. The portable obfuscated DEK is the current format (works on any machine).
            string obf = GetMeta(MetaDekObf);
            if (obf != null) { _dek = Crypto.DeobfuscateDek(obf); return; }

            // Legacy no-password DBs stored the DEK machine-sealed via DPAPI. If it unseals here, migrate
            // it to the portable format so it travels from now on.
            string hex = GetMeta(MetaDek);
            if (hex != null)
            {
                byte[] sealedBlob = Crypto.FromHex(hex);
                if (sealedBlob != null)
                {
                    byte[] dek = KeySealing.UnsealMachine(sealedBlob);
                    if (dek != null)
                    {
                        string migrated = Crypto.ObfuscateDek(dek);
                        if (!string.IsNullOrEmpty(migrated) && Sqlite.Exec(_conn, "BEGIN"))
                        {
                            bool ok = SetMeta(MetaDekObf, migrated) && DelMeta(MetaDek);
                            Sqlite.Exec(_conn, ok ? "COMMIT" : "ROLLBACK");
                        }
                        _dek = dek;
                        return;
                    }
                }
                _dek = null;
                return;
            }

            // Fresh DB: mint a DEK and store it in the portable obfuscated format. Take the write lock FIRST
            // and re-read: two launcher instances opening the same brand-new file would otherwise each mint
            // their own DEK, the upsert would keep only the later one, and every row the other instance
            // saved would be permanently undecryptable. BEGIN IMMEDIATE serializes the mint (busy_timeout
            // makes the loser wait); the loser then finds the winner's DEK on the re-read and adopts it.
            if (!Sqlite.Exec(_conn, "BEGIN IMMEDIATE")) { _dek = null; return; }
            bool committed = false;
            try
            {
                string winner = GetMeta(MetaDekObf);
                if (winner != null) { _dek = Crypto.DeobfuscateDek(winner); committed = true; return; }
                byte[] fresh = Crypto.RandomBytes(32);
                string ob = Crypto.ObfuscateDek(fresh);
                if (!string.IsNullOrEmpty(ob) && SetMeta(MetaDekObf, ob)) { _dek = fresh; committed = true; }
                else _dek = null;
            }
            finally { Sqlite.Exec(_conn, committed ? "COMMIT" : "ROLLBACK"); }
        }

        private string EncField(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            return _dek != null ? Crypto.V2Encrypt(_dek, plain) : plain;
        }

        private string DecField(string stored)
        {
            if (stored.StartsWith(Crypto.V2Prefix))
                return _dek != null ? Crypto.V2Decrypt(_dek, stored) : "";
            return DecryptLegacy(stored);
        }

        // ── CRUD ────────────────────────────────────────────────────────────────
        public List<ConnectionRecord> List()
        {
            var outp = new List<ConnectionRecord>();
            IntPtr st = Sqlite.Prepare(_conn,
                "SELECT id, name, host, username, password, domain, fullscreen,"
                + " precmd_enabled, precmd, last_used, color_depth, disable_clipboard, dpi_adaptive, dpi_mode,"
                + " proxy_enabled, proxy_id FROM connections");
            if (st == IntPtr.Zero) return outp;
            try
            {
                while (Sqlite.sqlite3_step(st) == Sqlite.ROW)
                {
                    var r = new ConnectionRecord
                    {
                        Id = Sqlite.sqlite3_column_int64(st, 0),
                        Name = DecField(Sqlite.ColumnText(st, 1)),
                        Host = DecField(Sqlite.ColumnText(st, 2)),
                        Username = DecField(Sqlite.ColumnText(st, 3)),
                        Password = DecField(Sqlite.ColumnText(st, 4)),
                        Domain = DecField(Sqlite.ColumnText(st, 5)),
                        // legacy bool column: 0/1 keep their old meaning (默认 / 无边框全屏), 2 = 全屏(最大化)
                        WindowMode = (int)Sqlite.sqlite3_column_int64(st, 6),
                        PrecmdEnabled = Sqlite.sqlite3_column_int64(st, 7) != 0,
                        Precmd = DecField(Sqlite.ColumnText(st, 8)),
                        LastUsed = Sqlite.sqlite3_column_int64(st, 9),
                        ColorDepth = (int)Sqlite.sqlite3_column_int64(st, 10),
                        DisableClipboard = Sqlite.sqlite3_column_int64(st, 11) != 0,
                        ProxyEnabled = Sqlite.sqlite3_column_int64(st, 14) != 0,
                        ProxyId = Sqlite.sqlite3_column_int64(st, 15)
                    };
                    // dpi_mode -1 = row predates the 3-way mode → derive from the old dpi_adaptive bool.
                    int dm = (int)Sqlite.sqlite3_column_int64(st, 13);
                    if (dm < 0) dm = Sqlite.sqlite3_column_int64(st, 12) != 0 ? ConnectionRecord.DpiModeAdaptive
                                                                              : ConnectionRecord.DpiMode100Stretch;
                    r.DpiMode = dm > ConnectionRecord.DpiMode100Native ? ConnectionRecord.DpiModeAdaptive : dm;
                    if (r.WindowMode < 0 || r.WindowMode > ConnectionRecord.WinModeMaximized)
                        r.WindowMode = ConnectionRecord.WinModeDefault;
                    if (r.ColorDepth <= 0) r.ColorDepth = 32;
                    outp.Add(r);
                }
            }
            finally { Sqlite.sqlite3_finalize(st); }
            // Sort in memory, NOT in SQL: `name` is stored as v2: ciphertext with a fresh random nonce on every
            // save, so `ORDER BY name` ordered rows by random bytes (never-used connections shuffled on each
            // edit). Most recently used first, then by the decrypted name, then id for a total order.
            outp.Sort((a, b) =>
            {
                int c = b.LastUsed.CompareTo(a.LastUsed);
                if (c == 0) c = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
                return c != 0 ? c : a.Id.CompareTo(b.Id);
            });
            return outp;
        }

        public long Insert(ConnectionRecord r)
        {
            IntPtr st = Sqlite.Prepare(_conn,
                "INSERT INTO connections (name, host, username, password, domain,"
                + " fullscreen, precmd_enabled, precmd, color_depth, disable_clipboard, dpi_mode,"
                + " proxy_enabled, proxy_id, last_used)"
                + " VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12,?13,0)");
            if (st == IntPtr.Zero) return -1;
            try
            {
                Sqlite.BindText(st, 1, EncField(r.Name));
                Sqlite.BindText(st, 2, EncField(r.Host));
                Sqlite.BindText(st, 3, EncField(r.Username));
                Sqlite.BindText(st, 4, EncField(r.Password));
                Sqlite.BindText(st, 5, EncField(r.Domain));
                Sqlite.BindInt64(st, 6, r.WindowMode);
                Sqlite.BindInt64(st, 7, r.PrecmdEnabled ? 1 : 0);
                Sqlite.BindText(st, 8, EncField(r.Precmd));
                Sqlite.BindInt64(st, 9, r.ColorDepth);
                Sqlite.BindInt64(st, 10, r.DisableClipboard ? 1 : 0);
                Sqlite.BindInt64(st, 11, r.DpiMode);
                Sqlite.BindInt64(st, 12, r.ProxyEnabled ? 1 : 0);
                Sqlite.BindInt64(st, 13, r.ProxyId);
                if (Sqlite.sqlite3_step(st) != Sqlite.DONE) return -1;
                return Sqlite.sqlite3_last_insert_rowid(_conn);
            }
            finally { Sqlite.sqlite3_finalize(st); }
        }

        public bool Update(ConnectionRecord r)
        {
            IntPtr st = Sqlite.Prepare(_conn,
                "UPDATE connections SET name=?1, host=?2, username=?3, password=?4,"
                + " domain=?5, fullscreen=?6, precmd_enabled=?7, precmd=?8, color_depth=?9,"
                + " disable_clipboard=?10, dpi_mode=?11, proxy_enabled=?12, proxy_id=?13 WHERE id=?14");
            if (st == IntPtr.Zero) return false;
            try
            {
                Sqlite.BindText(st, 1, EncField(r.Name));
                Sqlite.BindText(st, 2, EncField(r.Host));
                Sqlite.BindText(st, 3, EncField(r.Username));
                Sqlite.BindText(st, 4, EncField(r.Password));
                Sqlite.BindText(st, 5, EncField(r.Domain));
                Sqlite.BindInt64(st, 6, r.WindowMode);
                Sqlite.BindInt64(st, 7, r.PrecmdEnabled ? 1 : 0);
                Sqlite.BindText(st, 8, EncField(r.Precmd));
                Sqlite.BindInt64(st, 9, r.ColorDepth);
                Sqlite.BindInt64(st, 10, r.DisableClipboard ? 1 : 0);
                Sqlite.BindInt64(st, 11, r.DpiMode);
                Sqlite.BindInt64(st, 12, r.ProxyEnabled ? 1 : 0);
                Sqlite.BindInt64(st, 13, r.ProxyId);
                Sqlite.BindInt64(st, 14, r.Id);
                return Sqlite.sqlite3_step(st) == Sqlite.DONE;
            }
            finally { Sqlite.sqlite3_finalize(st); }
        }

        public bool Remove(long id)
        {
            IntPtr st = Sqlite.Prepare(_conn, "DELETE FROM connections WHERE id=?1");
            if (st == IntPtr.Zero) return false;
            try { Sqlite.BindInt64(st, 1, id); return Sqlite.sqlite3_step(st) == Sqlite.DONE; }
            finally { Sqlite.sqlite3_finalize(st); }
        }

        public void TouchLastUsed(long id)
        {
            IntPtr st = Sqlite.Prepare(_conn, "UPDATE connections SET last_used=?1 WHERE id=?2");
            if (st == IntPtr.Zero) return;
            try { Sqlite.BindInt64(st, 1, NowUnix()); Sqlite.BindInt64(st, 2, id); Sqlite.sqlite3_step(st); }
            finally { Sqlite.sqlite3_finalize(st); }
        }

        // ── Proxies ─────────────────────────────────────────────────────────────
        public List<ProxyRecord> ListProxies()
        {
            var outp = new List<ProxyRecord>();
            IntPtr st = Sqlite.Prepare(_conn,
                "SELECT id, name, kind, host, port, username, password FROM proxies ORDER BY id ASC");
            if (st == IntPtr.Zero) return outp;
            try
            {
                while (Sqlite.sqlite3_step(st) == Sqlite.ROW)
                {
                    outp.Add(new ProxyRecord
                    {
                        Id = Sqlite.sqlite3_column_int64(st, 0),
                        Name = DecField(Sqlite.ColumnText(st, 1)),
                        Kind = (int)Sqlite.sqlite3_column_int64(st, 2),
                        Host = DecField(Sqlite.ColumnText(st, 3)),
                        Port = (int)Sqlite.sqlite3_column_int64(st, 4),
                        Username = DecField(Sqlite.ColumnText(st, 5)),
                        Password = DecField(Sqlite.ColumnText(st, 6))
                    });
                }
            }
            finally { Sqlite.sqlite3_finalize(st); }
            return outp;
        }

        public long InsertProxy(ProxyRecord p)
        {
            IntPtr st = Sqlite.Prepare(_conn,
                "INSERT INTO proxies (name, kind, host, port, username, password) VALUES (?1,?2,?3,?4,?5,?6)");
            if (st == IntPtr.Zero) return -1;
            try
            {
                Sqlite.BindText(st, 1, EncField(p.Name));
                Sqlite.BindInt64(st, 2, p.Kind);
                Sqlite.BindText(st, 3, EncField(p.Host));
                Sqlite.BindInt64(st, 4, p.Port);
                Sqlite.BindText(st, 5, EncField(p.Username));
                Sqlite.BindText(st, 6, EncField(p.Password));
                if (Sqlite.sqlite3_step(st) != Sqlite.DONE) return -1;
                return Sqlite.sqlite3_last_insert_rowid(_conn);
            }
            finally { Sqlite.sqlite3_finalize(st); }
        }

        public bool UpdateProxy(ProxyRecord p)
        {
            IntPtr st = Sqlite.Prepare(_conn,
                "UPDATE proxies SET name=?1, kind=?2, host=?3, port=?4, username=?5, password=?6 WHERE id=?7");
            if (st == IntPtr.Zero) return false;
            try
            {
                Sqlite.BindText(st, 1, EncField(p.Name));
                Sqlite.BindInt64(st, 2, p.Kind);
                Sqlite.BindText(st, 3, EncField(p.Host));
                Sqlite.BindInt64(st, 4, p.Port);
                Sqlite.BindText(st, 5, EncField(p.Username));
                Sqlite.BindText(st, 6, EncField(p.Password));
                Sqlite.BindInt64(st, 7, p.Id);
                return Sqlite.sqlite3_step(st) == Sqlite.DONE;
            }
            finally { Sqlite.sqlite3_finalize(st); }
        }

        // Deleting a proxy also clears every reference to it, so no connection is left pointing at a row that
        // no longer exists (which would silently read back as "no proxy" anyway, but with a stale id on disk).
        public bool RemoveProxy(long id)
        {
            IntPtr st = Sqlite.Prepare(_conn, "DELETE FROM proxies WHERE id=?1");
            if (st == IntPtr.Zero) return false;
            bool ok;
            try { Sqlite.BindInt64(st, 1, id); ok = Sqlite.sqlite3_step(st) == Sqlite.DONE; }
            finally { Sqlite.sqlite3_finalize(st); }
            if (!ok) return false;
            IntPtr cl = Sqlite.Prepare(_conn,
                "UPDATE connections SET proxy_enabled=0, proxy_id=0 WHERE proxy_id=?1");
            if (cl != IntPtr.Zero)
            {
                try { Sqlite.BindInt64(cl, 1, id); Sqlite.sqlite3_step(cl); }
                finally { Sqlite.sqlite3_finalize(cl); }
            }
            if (GlobalProxyId() == id) { SetMeta(MetaProxyGlobalId, "0"); SetMeta(MetaProxyGlobalOn, "0"); }
            return true;
        }

        // ── Global default proxy (app_meta; plaintext flag + row id) ────────────
        private const string MetaProxyGlobalOn = "proxy_global_enabled";
        private const string MetaProxyGlobalId = "proxy_global_id";

        public bool GlobalProxyEnabled() => GetMeta(MetaProxyGlobalOn) == "1";

        public long GlobalProxyId()
        {
            long v; return long.TryParse(GetMeta(MetaProxyGlobalId) ?? "0", out v) ? v : 0;
        }

        // The proxy a connection actually uses: its own pick first, then the global default. Returns null for
        // a direct connection. Resolved in the LAUNCHER (the only process that opens the DB) and handed to the
        // session child on its command line + env.
        public ProxyRecord ResolveProxy(ConnectionRecord rec)
        {
            var all = ListProxies();
            if (rec != null && rec.ProxyEnabled && rec.ProxyId > 0)
            {
                var own = all.Find(x => x.Id == rec.ProxyId);
                if (own != null) return own;
                // The picked proxy was deleted out from under this row — fall through to the global default
                // rather than silently connecting direct.
            }
            if (GlobalProxyEnabled())
            {
                long g = GlobalProxyId();
                var def = all.Find(x => x.Id == g);
                if (def != null) return def;
            }
            return null;
        }

        public bool SetGlobalProxy(bool on, long id)
            => SetMeta(MetaProxyGlobalOn, on ? "1" : "0")
             & SetMeta(MetaProxyGlobalId, id.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // ── Diagnostic logging toggle (mrdp-specific app_meta key; plaintext flag) ──
        public bool LoggingEnabled() => GetMeta("log_enabled") == "1";
        public bool SetLoggingEnabled(bool on) => SetMeta("log_enabled", on ? "1" : "0");

        // ── Launch password (startup gate) ───────────────────────────────────────
        public bool LaunchPasswordEnabled() => GetMeta(MetaDekPw) != null || GetMeta(LpwVerifier) != null;

        public bool Unlock(string password)
        {
            string blob = GetMeta(MetaDekPw);
            if (blob != null)
            {
                byte[] dek = Crypto.UnwrapDekPw(blob, password);
                if (dek != null) { _dek = dek; return true; }
                return false;
            }
            // Legacy verifier-only format (no password-wrapped DEK) isn't supported — can't unlock it here.
            return false;
        }

        public bool SetLaunchPassword(string password, out string err)
        {
            err = null;
            if (string.IsNullOrEmpty(password)) { err = "密码不能为空"; return false; }
            if (LaunchPasswordEnabled()) { err = "启动密码已启用"; return false; }
            if (_dek == null) { err = "数据未解锁"; return false; }
            string wrapped = Crypto.WrapDekPw(_dek, password);
            if (wrapped == null) { err = "加密失败"; return false; }
            if (!Sqlite.Exec(_conn, "BEGIN")) { err = "数据库忙"; return false; }
            // Delete BOTH no-password DEK copies, or anyone could recover the DEK with the public obf key.
            bool ok = SetMeta(MetaDekPw, wrapped) && DelMeta(MetaDek) && DelMeta(MetaDekObf);
            Sqlite.Exec(_conn, ok ? "COMMIT" : "ROLLBACK");
            if (!ok) { err = "写入失败"; return false; }
            // secure_delete only zeroes the bytes freed by THIS delete; a no-password DEK freed by earlier
            // churn could still sit in a stale freed page. VACUUM rewrites the file and drops them. Must run
            // outside a transaction. It can fail (e.g. SQLITE_BUSY held by a second instance) — that leaves
            // exactly the residue this VACUUM exists to clear, so retry once, then surface a warning via
            // `err` while still returning true (the password itself IS committed at this point).
            if (!Sqlite.Exec(_conn, "VACUUM;") && !Sqlite.Exec(_conn, "VACUUM;"))
                err = "启动密码已启用，但清理数据库文件残留失败（可能有其它 mrdp 实例正占用数据库）。\n"
                    + "请关闭其它实例后，将启动密码关闭并重新启用一次，以彻底清除无密码密钥残留。";
            return true;
        }

        public bool ChangeLaunchPassword(string password, out string err)
        {
            err = null;
            if (string.IsNullOrEmpty(password)) { err = "密码不能为空"; return false; }
            if (_dek == null) { err = "未解锁"; return false; }
            string wrapped = Crypto.WrapDekPw(_dek, password);
            if (wrapped == null) { err = "加密失败"; return false; }
            if (!SetMeta(MetaDekPw, wrapped)) { err = "写入失败"; return false; }
            return true;
        }

        public bool DisableLaunchPassword(out string err)
        {
            err = null;
            if (_dek == null) { err = "未解锁"; return false; }
            string obf = Crypto.ObfuscateDek(_dek);
            if (string.IsNullOrEmpty(obf)) { err = "加密失败"; return false; }
            if (!Sqlite.Exec(_conn, "BEGIN")) { err = "数据库忙"; return false; }
            bool ok = SetMeta(MetaDekObf, obf) && DelMeta(MetaDek) && DelMeta(MetaDekPw) && DelMeta(LpwVerifier);
            Sqlite.Exec(_conn, ok ? "COMMIT" : "ROLLBACK");
            if (!ok) { err = "写入失败"; return false; }
            return true;
        }
    }
}
