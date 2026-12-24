using System.Reflection;
using System.Runtime.InteropServices;

namespace Cameo.Runtime.Stdlib;

/// <summary>The SQLite that comes with the system: <c>winsqlite3.dll</c> on Windows, <c>libsqlite3</c> elsewhere.</summary>
internal static class SqliteNative
{
    private const string Lib = "cameo-sqlite3";
    internal const int Ok = 0, Error = 1, Busy = 5, Locked = 6, Interrupted = 9, Corrupt = 11, CantOpen = 14, NotADatabase = 26, Row = 100, Done = 101;
    internal const int Integer = 1, Float = 2, Text = 3, Blob = 4, Null = 5;
    internal const int OpenReadOnly = 1, OpenFullMutex = 0x10000;
    internal static readonly IntPtr Transient = new(-1);

    private static readonly Lazy<IntPtr> s_library = new(static () =>
    {
        if (OperatingSystem.IsWindows()) return NativeLibrary.TryLoad("winsqlite3.dll", typeof(SqliteNative).Assembly, DllImportSearchPath.System32, out IntPtr w) ? w : IntPtr.Zero;
        foreach (string name in (ReadOnlySpan<string>)(OperatingSystem.IsMacOS() ? ["/usr/lib/libsqlite3.dylib", "libsqlite3.dylib"] : ["libsqlite3.so.0", "libsqlite3.so"]))
            if (NativeLibrary.TryLoad(name, out IntPtr h)) return h;
        return IntPtr.Zero;
    });
    static SqliteNative() => NativeLibrary.SetDllImportResolver(typeof(SqliteNative).Assembly, static (name, _, _) => name == Lib ? s_library.Value : IntPtr.Zero);
    internal static bool Available => s_library.Value != IntPtr.Zero;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int Progress(IntPtr state);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate int Authorizer(IntPtr state, int action, IntPtr a, IntPtr b, IntPtr database, IntPtr trigger);

    [DllImport(Lib)] internal static extern int sqlite3_libversion_number();
    [DllImport(Lib)] internal static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib)] internal static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Lib)] internal static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib)] internal static extern int sqlite3_extended_errcode(IntPtr db);
    [DllImport(Lib)] internal static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport(Lib)] internal static extern int sqlite3_limit(IntPtr db, int id, int value);
    [DllImport(Lib)] internal static extern void sqlite3_progress_handler(IntPtr db, int steps, Progress? handler, IntPtr state);
    [DllImport(Lib)] internal static extern int sqlite3_set_authorizer(IntPtr db, Authorizer? handler, IntPtr state);
    [DllImport(Lib)] internal static extern int sqlite3_table_column_metadata(IntPtr db, byte[] database, byte[] table, byte[] column, out IntPtr type, out IntPtr collation, out int notNull, out int primaryKey, out int autoIncrement);
    [DllImport(Lib)] internal static extern int sqlite3_prepare_v2(IntPtr db, IntPtr sql, int bytes, out IntPtr statement, out IntPtr tail);
    [DllImport(Lib)] internal static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Lib)] internal static extern int sqlite3_step(IntPtr statement);
    [DllImport(Lib)] internal static extern int sqlite3_stmt_readonly(IntPtr statement);
    [DllImport(Lib)] internal static extern int sqlite3_bind_parameter_count(IntPtr statement);
    [DllImport(Lib)] internal static extern int sqlite3_bind_null(IntPtr statement, int index);
    [DllImport(Lib)] internal static extern int sqlite3_bind_int64(IntPtr statement, int index, long value);
    [DllImport(Lib)] internal static extern int sqlite3_bind_double(IntPtr statement, int index, double value);
    [DllImport(Lib)] internal static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] text, int bytes, IntPtr destructor);
    [DllImport(Lib)] internal static extern int sqlite3_column_count(IntPtr statement);
    [DllImport(Lib)] internal static extern IntPtr sqlite3_column_name(IntPtr statement, int column);
    [DllImport(Lib)] internal static extern int sqlite3_column_type(IntPtr statement, int column);
    [DllImport(Lib)] internal static extern long sqlite3_column_int64(IntPtr statement, int column);
    [DllImport(Lib)] internal static extern double sqlite3_column_double(IntPtr statement, int column);
    [DllImport(Lib)] internal static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport(Lib)] internal static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);
    [DllImport(Lib)] internal static extern int sqlite3_column_bytes(IntPtr statement, int column);
}
