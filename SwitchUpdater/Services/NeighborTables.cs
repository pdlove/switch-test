using System.Globalization;
using Microsoft.Data.Sqlite;
using SwitchUpdater.Models;
using SwitchUpdater.Models.NetLoom;

namespace SwitchUpdater.Services;

/// <summary>
/// The collected LLDP neighbor, ARP and MAC tables, in tables.db next to settings.db. One "collection" per switch
/// and run (the newest few are kept); its rows are stored in tables named and shaped after net-loom's records
/// (ArpEntries = NetSeenArp, ConnectionObservations = NetSeenConnection, MacTableEntries = MacTableEntry), with the
/// same column names as the records' properties, plus the raw command output for checking the regexes.
/// </summary>
public sealed class NeighborTables(ILogger<NeighborTables> log)
{
    public const int KeepPerSwitch = 20;
    private readonly string _dbPath = Path.Combine(AppSettings.DataFolder, "tables.db");
    private readonly object _lock = new();

    public sealed record Snapshot(
        long Id, string Switch, string Name, string Hostname, string Host, string Type, string Model,
        DateTime CollectedUtc, string Errors,
        List<NetSeenConnection> Connections, List<NetSeenArp> Arp, List<MacTableEntry> MacTable,
        Dictionary<string, int> IfIndexes, List<RawOutput> Raw)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public IEnumerable<NetSeenConnection> Lldp => Connections.Where(c => c.DetectionType == ConnectionDetectionType.Lldp);
    }

    public sealed record RawOutput(string Table, string Command, string Output);

    public sealed record Summary(long Id, string Switch, string Name, string Hostname, string Host, string Type, string Model,
        DateTime CollectedUtc, string Errors, int Lldp, int Arp, int Mac, int Collections);

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS "Collections" (
                "Id" INTEGER PRIMARY KEY AUTOINCREMENT, "Switch" TEXT NOT NULL, "Name" TEXT NOT NULL, "Hostname" TEXT NOT NULL,
                "Host" TEXT NOT NULL, "Type" TEXT NOT NULL, "Model" TEXT NOT NULL, "CollectedUtc" TEXT NOT NULL, "Errors" TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS "IX_Collections_Switch" ON "Collections" ("Switch", "Id");
            CREATE TABLE IF NOT EXISTS "RawOutputs" (
                "CollectionId" INTEGER NOT NULL REFERENCES "Collections"("Id") ON DELETE CASCADE,
                "TableName" TEXT NOT NULL, "Command" TEXT NOT NULL, "Output" TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS "IfIndexes" (
                "CollectionId" INTEGER NOT NULL REFERENCES "Collections"("Id") ON DELETE CASCADE,
                "PortName" TEXT NOT NULL, "IfIndex" INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS "ArpEntries" (
                "CollectionId" INTEGER NOT NULL REFERENCES "Collections"("Id") ON DELETE CASCADE,
                "IpAddress" TEXT NOT NULL, "MacAddress" TEXT NOT NULL, "IfIndex" INTEGER, "ObservedUtc" TEXT NOT NULL,
                "PortName" TEXT, "VlanId" INTEGER);
            CREATE TABLE IF NOT EXISTS "ConnectionObservations" (
                "CollectionId" INTEGER NOT NULL REFERENCES "Collections"("Id") ON DELETE CASCADE,
                "DetectionType" TEXT NOT NULL, "LocalIfIndex" INTEGER NOT NULL, "ObservedUtc" TEXT NOT NULL,
                "RemoteChassisId" TEXT, "RemoteSystemName" TEXT, "RemotePortId" TEXT, "RemoteMgmtIp" TEXT,
                "RemoteMacAddress" TEXT, "VlanId" INTEGER, "EntryStatus" TEXT,
                "LocalPortName" TEXT, "RemotePortDescription" TEXT);
            CREATE TABLE IF NOT EXISTS "MacTableEntries" (
                "CollectionId" INTEGER NOT NULL REFERENCES "Collections"("Id") ON DELETE CASCADE,
                "Mac" TEXT NOT NULL, "VlanId" INTEGER NOT NULL, "PortName" TEXT NOT NULL, "Flags" TEXT NOT NULL, "LocalIfIndex" INTEGER);
            """;
        cmd.ExecuteNonQuery();
        return conn;
    }

    private static string Iso(DateTime d) => d.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
    private static DateTime ParseUtc(string s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : DateTime.MinValue;
    private static object Db(object? v) => v ?? DBNull.Value;

    /// <summary>Stores a collection (its Id is ignored) and drops the oldest beyond <see cref="KeepPerSwitch"/>. Returns the new Id.</summary>
    public long Save(Snapshot s)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            SqliteCommand Cmd(string sql)
            {
                var c = conn.CreateCommand();
                c.Transaction = tx;
                c.CommandText = sql;
                return c;
            }
            long id;
            using (var c = Cmd("""
                INSERT INTO "Collections" ("Switch", "Name", "Hostname", "Host", "Type", "Model", "CollectedUtc", "Errors")
                VALUES ($s, $n, $h, $host, $t, $m, $c, $e); SELECT last_insert_rowid();
                """))
            {
                c.Parameters.AddWithValue("$s", s.Switch);
                c.Parameters.AddWithValue("$n", s.Name);
                c.Parameters.AddWithValue("$h", s.Hostname);
                c.Parameters.AddWithValue("$host", s.Host);
                c.Parameters.AddWithValue("$t", s.Type);
                c.Parameters.AddWithValue("$m", s.Model);
                c.Parameters.AddWithValue("$c", Iso(s.CollectedUtc));
                c.Parameters.AddWithValue("$e", s.Errors);
                id = (long)c.ExecuteScalar()!;
            }
            void Rows<T>(IEnumerable<T> rows, string sql, Func<T, object?[]> values)
            {
                using var c = Cmd(sql);
                var ps = Enumerable.Range(0, sql.Count(ch => ch == '$') - 1).Select(i =>
                {
                    var p = c.CreateParameter();
                    p.ParameterName = $"$p{i}";
                    c.Parameters.Add(p);
                    return p;
                }).ToList();
                c.Parameters.AddWithValue("$id", id);
                foreach (var r in rows)
                {
                    var v = values(r);
                    for (int i = 0; i < ps.Count; i++) ps[i].Value = Db(v[i]);
                    c.ExecuteNonQuery();
                }
            }
            Rows(s.Raw, """INSERT INTO "RawOutputs" VALUES ($id, $p0, $p1, $p2)""", r => [r.Table, r.Command, r.Output]);
            Rows(s.IfIndexes, """INSERT INTO "IfIndexes" VALUES ($id, $p0, $p1)""", r => [r.Key, r.Value]);
            Rows(s.Arp, """INSERT INTO "ArpEntries" VALUES ($id, $p0, $p1, $p2, $p3, $p4, $p5)""",
                r => [r.IpAddress, r.MacAddress, r.IfIndex, Iso(r.ObservedUtc), r.PortName, r.VlanId]);
            Rows(s.Connections, """INSERT INTO "ConnectionObservations" VALUES ($id, $p0, $p1, $p2, $p3, $p4, $p5, $p6, $p7, $p8, $p9, $p10, $p11)""",
                r => [r.DetectionType.ToString(), r.LocalIfIndex, Iso(r.ObservedUtc), r.RemoteChassisId, r.RemoteSystemName, r.RemotePortId,
                      r.RemoteMgmtIp, r.RemoteMacAddress, r.VlanId, r.EntryStatus, r.LocalPortName, r.RemotePortDescription]);
            Rows(s.MacTable, """INSERT INTO "MacTableEntries" VALUES ($id, $p0, $p1, $p2, $p3, $p4)""",
                r => [r.Mac, r.VlanId, r.PortName, r.Flags, r.LocalIfIndex]);
            using (var c = Cmd("""
                DELETE FROM "Collections" WHERE "Switch" = $s AND "Id" NOT IN
                    (SELECT "Id" FROM "Collections" WHERE "Switch" = $s ORDER BY "Id" DESC LIMIT $keep)
                """))
            {
                c.Parameters.AddWithValue("$s", s.Switch);
                c.Parameters.AddWithValue("$keep", KeepPerSwitch);
                c.ExecuteNonQuery();
            }
            tx.Commit();
            return id;
        }
    }

    /// <summary>Each switch's newest collection with its row counts, by name.</summary>
    public List<Summary> Switches()
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT c."Id", c."Switch", c."Name", c."Hostname", c."Host", c."Type", c."Model", c."CollectedUtc", c."Errors",
                  (SELECT COUNT(*) FROM "ConnectionObservations" o WHERE o."CollectionId" = c."Id" AND o."DetectionType" = 'Lldp'),
                  (SELECT COUNT(*) FROM "ArpEntries" a WHERE a."CollectionId" = c."Id"),
                  (SELECT COUNT(*) FROM "MacTableEntries" m WHERE m."CollectionId" = c."Id"),
                  (SELECT COUNT(*) FROM "Collections" x WHERE x."Switch" = c."Switch")
                FROM "Collections" c
                WHERE c."Id" = (SELECT MAX("Id") FROM "Collections" y WHERE y."Switch" = c."Switch")
                ORDER BY c."Name" COLLATE NOCASE
                """;
            using var r = cmd.ExecuteReader();
            var list = new List<Summary>();
            while (r.Read())
                list.Add(new Summary(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                    r.GetString(6), ParseUtc(r.GetString(7)), r.GetString(8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11), r.GetInt32(12)));
            return list;
        }
    }

    /// <summary>A switch's collections, newest first (Id and time only).</summary>
    public List<(long Id, DateTime CollectedUtc, string Errors)> History(string switchKey)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """SELECT "Id", "CollectedUtc", "Errors" FROM "Collections" WHERE "Switch" = $s ORDER BY "Id" DESC""";
            cmd.Parameters.AddWithValue("$s", switchKey);
            using var r = cmd.ExecuteReader();
            var list = new List<(long, DateTime, string)>();
            while (r.Read()) list.Add((r.GetInt64(0), ParseUtc(r.GetString(1)), r.GetString(2)));
            return list;
        }
    }

    public Snapshot? Get(long id)
    {
        lock (_lock)
        {
            using var conn = Open();
            SqliteDataReader Query(string sql)
            {
                var c = conn.CreateCommand();
                c.CommandText = sql;
                c.Parameters.AddWithValue("$id", id);
                return c.ExecuteReader();
            }
            string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
            int? I(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
            DateTimeOffset T(SqliteDataReader r, int i) => new(DateTime.SpecifyKind(ParseUtc(r.GetString(i)), DateTimeKind.Utc));

            Snapshot s;
            using (var r = Query("""SELECT "Switch", "Name", "Hostname", "Host", "Type", "Model", "CollectedUtc", "Errors" FROM "Collections" WHERE "Id" = $id"""))
            {
                if (!r.Read()) return null;
                s = new Snapshot(id, r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                    ParseUtc(r.GetString(6)), r.GetString(7), [], [], [], new(StringComparer.OrdinalIgnoreCase), []);
            }
            using (var r = Query("""SELECT "TableName", "Command", "Output" FROM "RawOutputs" WHERE "CollectionId" = $id ORDER BY rowid"""))
                while (r.Read()) s.Raw.Add(new RawOutput(r.GetString(0), r.GetString(1), r.GetString(2)));
            using (var r = Query("""SELECT "PortName", "IfIndex" FROM "IfIndexes" WHERE "CollectionId" = $id ORDER BY rowid"""))
                while (r.Read()) s.IfIndexes.TryAdd(r.GetString(0), r.GetInt32(1));
            using (var r = Query("""SELECT * FROM "ArpEntries" WHERE "CollectionId" = $id ORDER BY rowid"""))
                while (r.Read())
                    s.Arp.Add(new NetSeenArp(r.GetString(1), r.GetString(2), I(r, 3), T(r, 4)) { PortName = S(r, 5), VlanId = I(r, 6) });
            using (var r = Query("""SELECT * FROM "ConnectionObservations" WHERE "CollectionId" = $id ORDER BY rowid"""))
                while (r.Read())
                    s.Connections.Add(new NetSeenConnection(Enum.Parse<ConnectionDetectionType>(r.GetString(1)), r.GetInt32(2), T(r, 3),
                        S(r, 4), S(r, 5), S(r, 6), S(r, 7), S(r, 8), I(r, 9), S(r, 10))
                    { LocalPortName = S(r, 11), RemotePortDescription = S(r, 12) });
            using (var r = Query("""SELECT * FROM "MacTableEntries" WHERE "CollectionId" = $id ORDER BY rowid"""))
                while (r.Read()) s.MacTable.Add(new MacTableEntry(r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4), I(r, 5)));
            return s;
        }
    }

    /// <summary>A switch's newest collection.</summary>
    public Snapshot? Latest(string switchKey) => History(switchKey) is { Count: > 0 } h ? Get(h[0].Id) : null;

    /// <summary>Deletes all collections of one switch.</summary>
    public void Forget(string switchKey)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """PRAGMA foreign_keys = ON; DELETE FROM "Collections" WHERE "Switch" = $s""";
            cmd.Parameters.AddWithValue("$s", switchKey);
            cmd.ExecuteNonQuery();
        }
        log.LogInformation("Deleted the collected tables of {Switch}", switchKey);
    }
}
