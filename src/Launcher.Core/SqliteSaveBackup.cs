using System.Text;
using Microsoft.Data.Sqlite;

namespace Launcher.Core;

/// <summary>
/// SQLite online save backups (including committed WAL pages) and empty save database creation,
/// using <see cref="SqliteConnection.BackupDatabase"/> directly in .NET with no Python requirement.
/// </summary>
public static class SqliteSaveBackup
{
    /// <summary>
    /// Copies one save database (or a split <c>characters.db</c> + <c>auth.db</c> pair) in a single
    /// read-only SQLite transaction so both copies capture the exact same moment. Each copy is
    /// converted to <c>journal_mode=DELETE</c> (one standalone file) and verified with
    /// <c>PRAGMA integrity_check</c>.
    /// </summary>
    public static void Backup(IReadOnlyList<(string Source, string Destination)> pairs)
    {
        if (pairs.Count is not (1 or 2))
            throw new ArgumentException("Expected a source and a destination, and optionally a second pair.", nameof(pairs));

        var resolved = new (string Source, string Destination)[pairs.Count];
        for (int i = 0; i < pairs.Count; i++)
        {
            string src = Path.GetFullPath(pairs[i].Source);
            string dst = Path.GetFullPath(pairs[i].Destination);
            if (File.Exists(dst) || Directory.Exists(dst))
                throw new IOException("Backup destination already exists");
            resolved[i] = (src, dst);
        }

        using var sourceConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FileUri(resolved[0].Source, write: false),
            Pooling = false,
            DefaultTimeout = 10,
        }.ToString());
        sourceConn.Open();

        var schemas = new List<string>(2) { "main" };
        if (resolved.Length == 2)
        {
            using var attach = sourceConn.CreateCommand();
            attach.CommandText = "ATTACH DATABASE $uri AS second";
            attach.Parameters.AddWithValue("$uri", FileUri(resolved[1].Source, write: false));
            attach.ExecuteNonQuery();
            schemas.Add("second");
        }

        Execute(sourceConn, "BEGIN");
        try
        {
            foreach (string schema in schemas)
                Scalar(sourceConn, $"SELECT count(*) FROM \"{schema}\".sqlite_master");

            for (int i = 0; i < resolved.Length; i++)
            {
                string dstPath = resolved[i].Destination;
                if (Path.GetDirectoryName(dstPath) is { Length: > 0 } dir)
                    Directory.CreateDirectory(dir);

                using var destConn = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = dstPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false,
                    DefaultTimeout = 10,
                }.ToString());
                destConn.Open();

                sourceConn.BackupDatabase(destConn, "main", schemas[i]);
                // The copy keeps the source's WAL mode; a backup is one file, with no -wal or -shm beside it.
                Execute(destConn, "PRAGMA journal_mode=DELETE");
                if (!string.Equals(Scalar(destConn, "PRAGMA integrity_check")?.ToString(), "ok", StringComparison.Ordinal))
                    throw new IOException("Save backup failed its integrity check");
            }

            Execute(sourceConn, "COMMIT");
        }
        catch
        {
            try { Execute(sourceConn, "ROLLBACK"); } catch (SqliteException) { }
            throw;
        }
    }

    /// <summary>Creates an empty SQLite database file at <paramref name="path"/> (servers build its tables on start).</summary>
    public static void CreateEmpty(string path)
    {
        string full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { Length: > 0 } dir)
            Directory.CreateDirectory(dir);

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = full,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 10,
        }.ToString());
        conn.Open();
    }

    /// <summary>Builds a SQLite <c>file:</c> URI with <c>mode=ro</c> or <c>mode=rw</c>, escaping <c>%</c>, <c>?</c>, and <c>#</c>.</summary>
    internal static string FileUri(string fullPath, bool write)
    {
        string normalized = fullPath.Replace('\\', '/');
        var sb = new StringBuilder("file://");
        int start = 0;
        if (normalized.StartsWith("//", StringComparison.Ordinal))
        {
            // UNC path: //host/share/... -> file://host/share/...
            start = 2;
        }
        else if (!normalized.StartsWith('/'))
        {
            // Windows drive path: C:/... -> file:///C:/...
            sb.Append('/');
        }
        for (int i = start; i < normalized.Length; i++)
        {
            char c = normalized[i];
            switch (c)
            {
                case '%': sb.Append("%25"); break;
                case '?': sb.Append("%3F"); break;
                case '#': sb.Append("%23"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append(write ? "?mode=rw" : "?mode=ro");
        return sb.ToString();
    }

    static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static object? Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
