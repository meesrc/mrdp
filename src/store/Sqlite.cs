using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Mrdp.Store
{
    // Minimal direct P/Invoke over sqlite3.dll (the per-architecture build embedded in the exe, see NativeLibs).
    // CallingConvention.Cdecl is load-bearing on x86: the official sqlite3.dll exports are cdecl.
    // A standard SQLite file driven by plain SQL — no managed ORM, no extra dependency.
    internal static class Sqlite
    {
        public const int OK = 0;
        public const int ROW = 100;
        public const int DONE = 101;
        private static readonly IntPtr SQLITE_TRANSIENT = new IntPtr(-1);

        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open(byte[] filename, out IntPtr db);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_close(IntPtr db);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr cb, IntPtr arg, out IntPtr errmsg);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void sqlite3_free(IntPtr p);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, out IntPtr tail);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr stmt, int idx, byte[] val, int n, IntPtr destructor);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_int64(IntPtr stmt, int idx, long val);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_step(IntPtr stmt);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(IntPtr stmt, int col);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern long sqlite3_column_int64(IntPtr stmt, int col);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern long sqlite3_last_insert_rowid(IntPtr db);
        [DllImport("sqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        private static byte[] Utf8Z(string s) => Encoding.UTF8.GetBytes((s ?? "") + "\0");

        public static IntPtr Open(string path)
        {
            IntPtr db;
            if (sqlite3_open(Utf8Z(path), out db) != OK)
            {
                if (db != IntPtr.Zero) sqlite3_close(db);
                return IntPtr.Zero;
            }
            return db;
        }

        public static bool Exec(IntPtr db, string sql)
        {
            IntPtr err;
            int rc = sqlite3_exec(db, Utf8Z(sql), IntPtr.Zero, IntPtr.Zero, out err);
            if (err != IntPtr.Zero) sqlite3_free(err);   // sqlite allocates the message; caller must free it
            return rc == OK;
        }

        public static IntPtr Prepare(IntPtr db, string sql)
        {
            IntPtr stmt, tail;
            if (sqlite3_prepare_v2(db, Utf8Z(sql), -1, out stmt, out tail) != OK) return IntPtr.Zero;
            return stmt;
        }

        // 1-based parameter index, matching sqlite ?1, ?2, ...
        public static void BindText(IntPtr stmt, int idx, string val)
        {
            byte[] b = Encoding.UTF8.GetBytes(val ?? "");
            sqlite3_bind_text(stmt, idx, b, b.Length, SQLITE_TRANSIENT);
        }

        public static void BindInt64(IntPtr stmt, int idx, long val) => sqlite3_bind_int64(stmt, idx, val);

        public static string ColumnText(IntPtr stmt, int col)
        {
            IntPtr p = sqlite3_column_text(stmt, col);
            if (p == IntPtr.Zero) return "";
            int n = sqlite3_column_bytes(stmt, col);
            if (n <= 0) return "";
            byte[] b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }
    }
}
