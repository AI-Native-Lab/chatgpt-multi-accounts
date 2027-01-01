using System.Runtime.InteropServices;
using System.Text;

namespace ChatGPTMultiAccounts.Core;

/// <summary>Uses the system SQLite. Live profiles use the online backup API to get one
/// committed view including the WAL. Writes use short transactions with a bounded wait.</summary>
public static class Sqlite
{
    const string Library = "winsqlite3";
    const int Row = 100, Done = 101, OpenReadOnly = 1, OpenReadWrite = 2, OpenCreate = 4;

    internal static List<object?[]> ReadOnly(string file, string sql) => Run(file, sql, OpenReadOnly);

    static Sqlite()
    {
        if (!OperatingSystem.IsWindows())
            NativeLibrary.SetDllImportResolver(typeof(Sqlite).Assembly, (name, _, _) =>
                name == Library && NativeLibrary.TryLoad(OperatingSystem.IsMacOS() ? "libsqlite3.dylib" : "libsqlite3.so.0", out var handle)
                    ? handle : IntPtr.Zero);
    }

    /// <summary>The rows <paramref name="sql"/> gives on a copy of <paramref name="file"/> and its write-ahead log.
    /// Throws when the file can't be copied or read.</summary>
    public static List<object?[]> QueryCopy(string file, string sql)
    {
        using var copy = CopyOf(file);
        return copy.Query(sql);
    }

    /// <summary>A copy of a database and its write-ahead log, in a temporary folder that goes when it is disposed: to
    /// read it more than once, or to attach it while writing another.</summary>
    public sealed class Copy : IDisposable
    {
        readonly string folder;
        public string File { get; }

        internal Copy(string folder, string file) { this.folder = folder; File = file; }

        // Opened for writing only so SQLite can apply the copied write-ahead log to the copy.
        public List<object?[]> Query(string sql) => Run(File, sql, OpenReadWrite);

        public void Dispose()
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }

    public static Copy CopyOf(string file, bool online = false)
    {
        string folder = Path.Combine(Path.GetTempPath(), "cma-sqlite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string copy = Path.Combine(folder, "copy.sqlite");
            if (online) OnlineBackup(file, copy);
            else
            {
                CopyShared(file, copy);
                if (System.IO.File.Exists(file + "-wal")) CopyShared(file + "-wal", copy + "-wal");
            }
            return new Copy(folder, copy);
        }
        catch
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
            throw;
        }
    }

    /// <summary>Quotes text for SQL.</summary>
    public static string Quote(string? text) => text == null ? "NULL" : "'" + text.Replace("'", "''") + "'";

    internal static void OnlineBackup(string file, string output)
    {
        IntPtr source = IntPtr.Zero, destination = IntPtr.Zero;
        try
        {
            if (sqlite3_open_v2(Encoding.UTF8.GetBytes(file + "\0"), out source, OpenReadOnly, IntPtr.Zero) != 0
                || sqlite3_open_v2(Encoding.UTF8.GetBytes(output + "\0"), out destination, OpenReadWrite | OpenCreate, IntPtr.Zero) != 0)
                throw new IOException("Cannot open a local database for an online snapshot.");
            sqlite3_busy_timeout(source, 150);
            var backup = sqlite3_backup_init(destination, "main", source, "main");
            if (backup == IntPtr.Zero) throw new IOException(Error(destination));
            int step, result;
            try { step = sqlite3_backup_step(backup, -1); }
            finally { result = sqlite3_backup_finish(backup); }
            if (step != Done || result != 0) throw new IOException("SQLite snapshot failed or the database is busy.");
        }
        finally
        {
            if (source != IntPtr.Zero) sqlite3_close(source);
            if (destination != IntPtr.Zero) sqlite3_close(destination);
        }
    }

    /// <summary>Run a write transaction. An uncommitted transaction rolls back on close.</summary>
    public static void Write(string file, string sql) => WriteReturning(file, sql);

    internal static List<object?[]> WriteReturning(string file, string sql)
    {
        if (!File.Exists(file)) throw new FileNotFoundException($"{file} isn't there.", file);
        return Run(file, sql, OpenReadWrite);
    }

    /// <summary>Runs <paramref name="sql"/> on <paramref name="file"/> itself, creating it if needed. For the tests, which
    /// make pretend ChatGPT databases.</summary>
    public static List<object?[]> Execute(string file, string sql) => Run(file, sql, OpenReadWrite | OpenCreate);

    static void CopyShared(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        input.CopyTo(output);
    }

    static List<object?[]> Run(string file, string sql, int flags)
    {
        int rc = sqlite3_open_v2(Encoding.UTF8.GetBytes(file + "\0"), out IntPtr db, flags, IntPtr.Zero);
        try
        {
            if (rc != 0) throw new IOException($"Couldn't open {file}: {Error(db)}");
            // A copy of ChatGPT that just quit may still be finishing a write.
            sqlite3_busy_timeout(db, flags == OpenReadOnly ? 150 : 750);
            var rows = new List<object?[]>();
            // Statement by statement, so the tests can make a database with one call.
            IntPtr text = Marshal.StringToHGlobalUni(sql);
            try
            {
                IntPtr next = text;
                while (Marshal.ReadInt16(next) != 0)
                {
                    if (sqlite3_prepare16_v2(db, next, -1, out IntPtr statement, out IntPtr rest) != 0)
                        throw new IOException($"Couldn't use {file}: {Error(db)}");
                    if (statement == IntPtr.Zero)
                    {
                        // Only spaces or comments were left.
                        if (rest == next) break;
                        next = rest;
                        continue;
                    }
                    next = rest;
                    try
                    {
                        while (true)
                        {
                            int step = sqlite3_step(statement);
                            if (step == Done) break;
                            if (step != Row) throw new IOException($"Couldn't use {file}: {Error(db)}");
                            var row = new object?[sqlite3_column_count(statement)];
                            for (int i = 0; i < row.Length; i++)
                                row[i] = sqlite3_column_type(statement, i) switch
                                {
                                    1 => sqlite3_column_int64(statement, i),
                                    2 => sqlite3_column_double(statement, i),
                                    3 => Marshal.PtrToStringUni(sqlite3_column_text16(statement, i)),
                                    _ => null,
                                };
                            rows.Add(row);
                        }
                    }
                    finally { sqlite3_finalize(statement); }
                }
            }
            finally { Marshal.FreeHGlobal(text); }
            return rows;
        }
        finally
        {
            if (db != IntPtr.Zero) sqlite3_close(db);
        }
    }

    static string Error(IntPtr db) => db == IntPtr.Zero ? "out of memory" : Marshal.PtrToStringUni(sqlite3_errmsg16(db)) ?? "unknown error";

    [DllImport(Library)] static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Library)] static extern int sqlite3_close(IntPtr db);
    [DllImport(Library, CharSet = CharSet.Ansi, ExactSpelling = true)]
    static extern IntPtr sqlite3_backup_init(IntPtr destination, string destName, IntPtr source, string sourceName);
    [DllImport(Library)] static extern int sqlite3_backup_step(IntPtr backup, int pages);
    [DllImport(Library)] static extern int sqlite3_backup_finish(IntPtr backup);
    [DllImport(Library)] static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
    [DllImport(Library)] static extern int sqlite3_prepare16_v2(IntPtr db, IntPtr sql, int bytes, out IntPtr statement, out IntPtr rest);
    [DllImport(Library)] static extern int sqlite3_step(IntPtr statement);
    [DllImport(Library)] static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Library)] static extern int sqlite3_column_count(IntPtr statement);
    [DllImport(Library)] static extern int sqlite3_column_type(IntPtr statement, int column);
    [DllImport(Library)] static extern long sqlite3_column_int64(IntPtr statement, int column);
    [DllImport(Library)] static extern double sqlite3_column_double(IntPtr statement, int column);
    [DllImport(Library)] static extern IntPtr sqlite3_column_text16(IntPtr statement, int column);
    [DllImport(Library)] static extern IntPtr sqlite3_errmsg16(IntPtr db);
}
