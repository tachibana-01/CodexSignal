using System.IO;
using System.Runtime.InteropServices;

namespace CodexSignal.Telemetry;

internal static class ThreadIndex
{
    // Each query sees the current WAL snapshot and releases its read lock before returning.
    internal static void Query(string path, string sql, Guid id, Action<nint> visit)
    {
        nint db = 0, statement = 0;
        try
        {
            CheckSql(sqlite3_open_v2(path, out db, 1, 0));
            CheckSql(sqlite3_busy_timeout(db, 50));
            CheckSql(sqlite3_prepare_v2(db, sql, -1, out statement, 0));
            CheckSql(sqlite3_bind_text16(statement, 1, id.ToString("D"), -1, -1));
            int rc;
            while ((rc = sqlite3_step(statement)) == 100) visit(statement);
            if (rc != 101) throw new InvalidDataException();
        }
        finally
        {
            if (statement != 0) sqlite3_finalize(statement);
            if (db != 0) sqlite3_close(db);
        }
    }

    internal static string? Column(nint statement, int index) => Marshal.PtrToStringUni(sqlite3_column_text16(statement, index));
    private static void CheckSql(int result) { if (result != 0) throw new InvalidDataException(); }

    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, nint vfs);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(nint db, int ms);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out nint statement, nint tail);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int sqlite3_bind_text16(nint statement, int index, string text, int bytes, nint destroy);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(nint statement);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] private static extern nint sqlite3_column_text16(nint statement, int index);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(nint statement);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close(nint db);
}
