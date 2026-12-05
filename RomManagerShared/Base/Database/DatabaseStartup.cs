using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace RomManagerShared.Base.Database;

public static class DatabaseStartup
{
    // SQLite result codes that mean the file or its schema is unusable (not that it is busy, locked or the disk full).
    private const int SqliteError = 1, SqliteCorrupt = 11, SqliteSchema = 17, SqliteFormat = 24, SqliteNotADb = 26;

    // Rows that are not rebuilt by a scan: copied from the broken file into the new one when they can be read. The
    // drive catalog is user data too: the volumes and the rows of drives that are not plugged in (ADR 0004).
    private static readonly (string Table, string? Where)[] KeptTables =
    [
        ("RomMetadataOverrides", null), ("RomHashes", null), ("RomHashProperties", null), ("Volumes", null),
        ("LibraryFiles", "\"Detached\" = 1"),
    ];

    /// <summary>
    /// Creates or upgrades the library database. Most of it is a cache of scan results, so when the file is corrupt
    /// or its migration fails, it is moved aside as <c>&lt;name&gt;.broken-&lt;time&gt;</c> and a new one is created;
    /// metadata overrides, stored hashes and the drive catalog are copied over when they can still be read. Any other error (the file
    /// is locked, the disk is full, no access) is rethrown and the file is left alone. Returns where the old file went,
    /// or null.
    /// </summary>
    public static string? MigrateOrReset(Func<AppDbContext> create, string dbPath)
    {
        try
        {
            using var db = create();
            db.Database.Migrate();
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Error($"Database migration failed for '{dbPath}'", ex);
            if (!File.Exists(dbPath) || !IsBrokenDatabase(ex)) throw;
        }

        SqliteConnection.ClearAllPools(); // release the file before moving it
        var aside = $"{dbPath}.broken-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
        File.Move(dbPath, aside);
        foreach (var suffix in new[] { "-wal", "-shm" })
            if (File.Exists(dbPath + suffix)) File.Move(dbPath + suffix, aside + suffix);
        AppLog.Warn($"The library database was moved to '{aside}' and a new one is created; the next scan rebuilds it.");

        using (var db = create())
            db.Database.Migrate();
        CopyKeptRows(aside, dbPath);
        SqliteConnection.ClearAllPools();
        return aside;
    }

    /// <summary>True for errors that mean the file is corrupt or its schema cannot be migrated.</summary>
    internal static bool IsBrokenDatabase(Exception ex)
    {
        for (var e = (Exception?)ex; e is not null; e = e.InnerException)
            if (e is SqliteException sqlite)
                return (sqlite.SqliteErrorCode & 0xFF) is SqliteError or SqliteCorrupt or SqliteSchema or SqliteFormat or SqliteNotADb;
        return false;
    }

    // Best effort: rows that a corrupt file can no longer give are lost, the rest are copied.
    private static void CopyKeptRows(string from, string to)
    {
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = to }.ToString());
            connection.Open();
            using (var attach = connection.CreateCommand())
            {
                attach.CommandText = "ATTACH DATABASE $path AS old";
                attach.Parameters.AddWithValue("$path", from);
                attach.ExecuteNonQuery();
            }
            foreach (var (table, where) in KeptTables)
            {
                try
                {
                    var columns = Columns(connection, "main", table).Intersect(Columns(connection, "old", table), StringComparer.OrdinalIgnoreCase).ToList();
                    if (columns.Count == 0) continue;
                    var list = string.Join(", ", columns.Select(c => $"\"{c}\""));
                    using var copy = connection.CreateCommand();
                    copy.CommandText = $"INSERT OR IGNORE INTO main.\"{table}\" ({list}) SELECT {list} FROM old.\"{table}\"{(where is null ? "" : " WHERE " + where)}";
                    var rows = copy.ExecuteNonQuery();
                    if (rows > 0) AppLog.Info($"[Database] Kept {rows} row(s) of {table} from the old database.");
                }
                catch (SqliteException ex)
                {
                    AppLog.Warn($"[Database] Could not copy {table} from the old database: {ex.Message}");
                }
            }
        }
        catch (SqliteException ex)
        {
            AppLog.Warn($"[Database] Could not read the old database '{from}': {ex.Message}");
        }
    }

    private static List<string> Columns(SqliteConnection connection, string schema, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {schema}.table_info(\"{table}\")";
        using var reader = command.ExecuteReader();
        var columns = new List<string>();
        while (reader.Read()) columns.Add(reader.GetString(1));
        return columns;
    }
}
