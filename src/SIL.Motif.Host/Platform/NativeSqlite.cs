using System.Runtime.InteropServices;
using SQLitePCL;

namespace SIL.Motif.Host.Platform;

/// <summary>The SQLite file-control call the managed wrapper does not expose.</summary>
public static class NativeSqlite
{
    /// <summary>Runs <c>sqlite3_file_control</c> on <paramref name="database"/>; the result is a SQLite result code.</summary>
    public static int FileControl(sqlite3 database, string name, int operation, ref int value) =>
        sqlite3_file_control(database, name, operation, ref value);

    [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_file_control(sqlite3 database, [MarshalAs(UnmanagedType.LPStr)] string name, int operation, ref int value);
}
