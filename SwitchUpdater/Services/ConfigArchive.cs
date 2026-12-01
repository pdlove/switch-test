using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// One place for every switch's configuration backups: configs.db in the data folder.
/// Each backup the built-in TFTP server receives is stored as a version of its switch (identified by host:port),
/// together with how many lines changed since that switch's previous version. Identical contents are stored once.
/// Configurations contain secrets (password hashes, SNMP communities, keys): protect the data folder accordingly.
/// </summary>
public sealed class ConfigArchive(ILogger<ConfigArchive> log)
{
    private readonly string _dbPath = Path.Combine(AppSettings.DataFolder, "configs.db");
    private readonly object _lock = new();

    public sealed record Version(long Id, string Switch, string Name, string Hostname, string Host, string Type,
        DateTime ReceivedAt, string File, int Added, int Removed, long? PreviousId, long Size);

    public sealed record SwitchSummary(string Switch, string Name, string Hostname, string Host, string Type,
        int Versions, DateTime LastAt, int LastAdded, int LastRemoved, long? LastPreviousId, DateTime? LastChangedAt, long LastId);

    /// <summary>Result of storing a backup: the new version and its change against the switch's previous one.</summary>
    public sealed record Stored(Version Version, Version? Previous, string Content);

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS config_blobs (
                hash    TEXT PRIMARY KEY,
                content TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS config_versions (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                switch      TEXT NOT NULL,
                name        TEXT NOT NULL,
                hostname    TEXT NOT NULL,
                host        TEXT NOT NULL,
                type        TEXT NOT NULL,
                received_at TEXT NOT NULL,
                file        TEXT NOT NULL,
                hash        TEXT NOT NULL REFERENCES config_blobs(hash),
                added       INTEGER NOT NULL,
                removed     INTEGER NOT NULL,
                previous_id INTEGER,
                size        INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS config_versions_switch ON config_versions(switch, id);
            """;
        cmd.ExecuteNonQuery();
        return conn;
    }

    /// <summary>Lines of a config, with lines matching the type's "ignore in config diffs" regex left out.</summary>
    public static List<string> Lines(string content, string? ignorePattern)
    {
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (string.IsNullOrWhiteSpace(ignorePattern)) return lines;
        try
        {
            var rx = new Regex(ignorePattern);
            return lines.Where(l => !rx.IsMatch(l)).ToList();
        }
        catch (ArgumentException) { return lines; }
    }

    /// <summary>Stores a received backup as the switch's newest version and compares it with the previous one.</summary>
    public Stored Add(SwitchEntry e, string typeKey, string ignorePattern, string fileName, byte[] bytes)
    {
        var content = Decode(bytes);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        lock (_lock)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            var previous = Latest(conn, tx, e.HostKey);
            int added = 0, removed = 0;
            if (previous is not null)
            {
                var diff = LineDiff.Compare(Lines(Content(conn, tx, previous.Id)!, ignorePattern), Lines(content, ignorePattern));
                added = diff.Count(l => l.Kind == LineDiff.Kind.Added);
                removed = diff.Count(l => l.Kind == LineDiff.Kind.Removed);
            }
            using (var blob = conn.CreateCommand())
            {
                blob.Transaction = tx;
                blob.CommandText = "INSERT OR IGNORE INTO config_blobs (hash, content) VALUES ($h, $c)";
                blob.Parameters.AddWithValue("$h", hash);
                blob.Parameters.AddWithValue("$c", content);
                blob.ExecuteNonQuery();
            }
            var now = DateTime.Now;
            long id;
            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO config_versions (switch, name, hostname, host, type, received_at, file, hash, added, removed, previous_id, size)
                    VALUES ($s, $n, $hn, $host, $t, $at, $f, $h, $a, $r, $p, $size);
                    SELECT last_insert_rowid();
                    """;
                ins.Parameters.AddWithValue("$s", e.HostKey);
                ins.Parameters.AddWithValue("$n", e.Name);
                ins.Parameters.AddWithValue("$hn", e.Hostname);
                ins.Parameters.AddWithValue("$host", e.HostText);
                ins.Parameters.AddWithValue("$t", typeKey);
                ins.Parameters.AddWithValue("$at", now.ToString("o", CultureInfo.InvariantCulture));
                ins.Parameters.AddWithValue("$f", fileName);
                ins.Parameters.AddWithValue("$h", hash);
                ins.Parameters.AddWithValue("$a", added);
                ins.Parameters.AddWithValue("$r", removed);
                ins.Parameters.AddWithValue("$p", (object?)previous?.Id ?? DBNull.Value);
                ins.Parameters.AddWithValue("$size", bytes.LongLength);
                id = (long)ins.ExecuteScalar()!;
            }
            tx.Commit();
            var v = new Version(id, e.HostKey, e.Name, e.Hostname, e.HostText, typeKey, now, fileName, added, removed, previous?.Id, bytes.LongLength);
            return new Stored(v, previous, content);
        }
    }

    /// <summary>Backups are text; anything that isn't valid UTF-8 is read as Latin-1 so no byte is lost.</summary>
    private static string Decode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    public List<SwitchSummary> Switches()
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT v.switch, v.name, v.hostname, v.host, v.type, c.n, v.received_at, v.added, v.removed, v.previous_id,
                       (SELECT MAX(received_at) FROM config_versions x WHERE x.switch = v.switch AND (x.added > 0 OR x.removed > 0)), v.id
                FROM config_versions v
                JOIN (SELECT switch, COUNT(*) AS n, MAX(id) AS last FROM config_versions GROUP BY switch) c ON c.last = v.id
                ORDER BY v.name COLLATE NOCASE
                """;
            using var r = cmd.ExecuteReader();
            var list = new List<SwitchSummary>();
            while (r.Read())
                list.Add(new SwitchSummary(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5),
                    ParseDate(r.GetString(6)), r.GetInt32(7), r.GetInt32(8), r.IsDBNull(9) ? null : r.GetInt64(9),
                    r.IsDBNull(10) ? null : ParseDate(r.GetString(10)), r.GetInt64(11)));
            return list;
        }
    }

    public List<Version> Versions(string switchKey)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"{SelectVersion} WHERE switch = $s ORDER BY id DESC";
            cmd.Parameters.AddWithValue("$s", switchKey);
            return ReadVersions(cmd);
        }
    }

    public (Version Version, string Content)? Get(long id)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"{SelectVersion} WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            var v = ReadVersions(cmd).FirstOrDefault();
            return v is null ? null : (v, Content(conn, null, id)!);
        }
    }

    private const string SelectVersion =
        "SELECT id, switch, name, hostname, host, type, received_at, file, added, removed, previous_id, size FROM config_versions";

    private static List<Version> ReadVersions(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var list = new List<Version>();
        while (r.Read())
            list.Add(new Version(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                ParseDate(r.GetString(6)), r.GetString(7), r.GetInt32(8), r.GetInt32(9), r.IsDBNull(10) ? null : r.GetInt64(10), r.GetInt64(11)));
        return list;
    }

    private static Version? Latest(SqliteConnection conn, SqliteTransaction tx, string switchKey)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"{SelectVersion} WHERE switch = $s ORDER BY id DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$s", switchKey);
        return ReadVersions(cmd).FirstOrDefault();
    }

    private static string? Content(SqliteConnection conn, SqliteTransaction? tx, long id)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT b.content FROM config_versions v JOIN config_blobs b ON b.hash = v.hash WHERE v.id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    private static DateTime ParseDate(string s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : DateTime.MinValue;

    /// <summary>Reads a received backup file and stores it; logs and returns null on failure (the backup itself still succeeded).</summary>
    public Stored? TryAddFile(SwitchEntry e, string typeKey, string ignorePattern, string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length > 64L << 20) { e.Info($"Config archive: {info.Name} is over 64 MB, not archived"); return null; }
            return Add(e, typeKey, ignorePattern, info.Name, File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
        {
            log.LogError(ex, "Could not archive {Path}", path);
            e.Info($"Config archive: could not store {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }
}
