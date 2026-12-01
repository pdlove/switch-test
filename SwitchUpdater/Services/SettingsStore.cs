using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// Stores settings in a small SQLite database as (section, key, value) rows:
/// section "General" for <see cref="AppSettings"/>, "Type:&lt;key&gt;" for each switch type
/// (their order is General/TypeKeys). Only string/int/bool/enum properties are stored;
/// [NotPersisted] properties (passwords) are skipped.
/// Keys missing from the database keep their defaults, so new settings appear automatically.
/// A database without stored types gets the built-in types (embedded SwitchTypes/*.json) written into it;
/// older databases' "FortiSwitch" / "CiscoCbs" sections are applied to those first.
/// The "staged" table remembers firmware staged on switches but not yet activated.
/// </summary>
public sealed class SettingsStore(string path)
{
    private const string General = "General";
    private const string TypePrefix = "Type:";
    private const string TypeKeys = "TypeKeys";
    /// <summary>Built-in type keys already offered to this database; newer built-ins are added once, deleted ones stay deleted.</summary>
    private const string BuiltInsSeen = "BuiltInTypesSeen";
    /// <summary>The built-ins that existed before <see cref="BuiltInsSeen"/> was recorded.</summary>
    private static readonly string[] OriginalBuiltIns = ["fortiswitch", "cbs"];
    private static readonly Dictionary<string, string> LegacySections = new() { ["FortiSwitch"] = "fortiswitch", ["CiscoCbs"] = "cbs" };

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS settings (
                section TEXT NOT NULL,
                key     TEXT NOT NULL,
                value   TEXT,
                PRIMARY KEY (section, key)
            );
            CREATE TABLE IF NOT EXISTS firmware_versions (
                file    TEXT PRIMARY KEY COLLATE NOCASE,
                version TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS switch_state (
                host          TEXT PRIMARY KEY,
                hostname      TEXT NOT NULL,
                model         TEXT NOT NULL,
                type          TEXT NOT NULL,
                version       TEXT NOT NULL,
                last_action   TEXT NOT NULL,
                last_status   TEXT NOT NULL,
                last_message  TEXT NOT NULL,
                last_activity TEXT
            );
            CREATE TABLE IF NOT EXISTS staged (
                host      TEXT PRIMARY KEY,
                firmware  TEXT NOT NULL,
                staged_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
        return conn;
    }

    public AppSettings Load()
    {
        var settings = new AppSettings();
        var rows = new List<(string Section, string Key, string? Value)>();
        using (var conn = Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT section, key, value FROM settings";
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        }

        foreach (var (_, key, value) in rows.Where(r => r.Section == General))
            Apply(settings, key, value);

        // Types: the stored list, else the built-ins (customised by sections from older versions).
        var typeKeys = rows.FirstOrDefault(r => r.Section == General && r.Key == TypeKeys).Value;
        if (typeKeys is not null)
        {
            settings.Types = typeKeys.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(k => TypeProfile.BuiltIn(k) ?? TypeProfile.Blank(k, k)).ToList();
            foreach (var (section, key, value) in rows.Where(r => r.Section.StartsWith(TypePrefix)))
                if (settings.Profile(section[TypePrefix.Length..]) is { } t) Apply(t, key, value);

            // Built-in types added in a later version (e.g. Cisco CBS220) appear once in existing databases.
            var seenText = rows.FirstOrDefault(r => r.Section == General && r.Key == BuiltInsSeen).Value;
            var seen = seenText?.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet() ?? [.. OriginalBuiltIns];
            var builtIns = TypeProfile.BuiltIns();
            bool added = false;
            foreach (var b in builtIns.Where(b => !seen.Contains(b.Key) && settings.Profile(b.Key) is null))
            {
                var used = settings.Types.SelectMany(t => t.Names()).ToHashSet();
                if (b.Names().Any(used.Contains)) continue; // a user type already uses one of its names
                settings.Types.Add(b);
                added = true;
            }
            var allSeen = string.Join(',', seen.Union(builtIns.Select(b => b.Key)).Order());
            if (added || seenText != allSeen)
            {
                try
                {
                    if (added) Save(settings);
                    PutGeneral(BuiltInsSeen, allSeen);
                }
                catch (SqliteException) { /* read-only database: offered again next time */ }
            }
        }
        else
        {
            // New database (or one from before switch types existed): import the built-in types from the
            // embedded SwitchTypes/*.json, apply any old FortiSwitch/CiscoCbs settings, and store the result,
            // so later versions of the built-in files never change an existing installation's types.
            foreach (var (section, key, value) in rows.Where(r => LegacySections.ContainsKey(r.Section)))
                if (settings.Profile(LegacySections[section]) is { } t && key != nameof(TypeProfile.Key)) Apply(t, key, value);
            try
            {
                Save(settings);
                PutGeneral(BuiltInsSeen, string.Join(',', TypeProfile.BuiltIns().Select(b => b.Key).Order()));
            }
            catch (SqliteException) { /* read-only database: the types are simply imported again next time */ }
        }
        return settings;
    }

    public void Save(AppSettings settings)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            // Rewrite all types, so deleted and renamed ones disappear; drop pre-"Types" sections.
            del.Transaction = tx;
            del.CommandText = "DELETE FROM settings WHERE section LIKE 'Type:%' OR section IN ('FortiSwitch', 'CiscoCbs')";
            del.ExecuteNonQuery();
        }
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO settings (section, key, value) VALUES ($s, $k, $v)";
        var ps = cmd.Parameters.Add("$s", SqliteType.Text);
        var pk = cmd.Parameters.Add("$k", SqliteType.Text);
        var pv = cmd.Parameters.Add("$v", SqliteType.Text);
        void Put(string section, string key, object? value)
        {
            ps.Value = section;
            pk.Value = key;
            pv.Value = Convert.ToString(value, CultureInfo.InvariantCulture) ?? (object)DBNull.Value;
            cmd.ExecuteNonQuery();
        }

        foreach (var prop in StoredProperties(typeof(AppSettings)))
            Put(General, prop.Name, prop.GetValue(settings));
        Put(General, TypeKeys, string.Join(',', settings.Types.Select(t => t.Key)));
        foreach (var t in settings.Types)
            foreach (var prop in StoredProperties(typeof(TypeProfile)))
                Put(TypePrefix + t.Key, prop.Name, prop.GetValue(t));
        tx.Commit();
    }

    private void PutGeneral(string key, string value)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO settings (section, key, value) VALUES ($s, $k, $v)";
        cmd.Parameters.AddWithValue("$s", General);
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    // ---------------- firmware versions (Firmware tab) ----------------

    public Dictionary<string, string> LoadFirmwareVersions()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT file, version FROM firmware_versions";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetString(0)] = r.GetString(1);
        return result;
    }

    /// <summary>Sets (or with null/empty, removes) the version a firmware file installs.</summary>
    public void SetFirmwareVersion(string file, string? version)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = string.IsNullOrEmpty(version)
            ? "DELETE FROM firmware_versions WHERE file = $f"
            : "INSERT OR REPLACE INTO firmware_versions (file, version) VALUES ($f, $v)";
        cmd.Parameters.AddWithValue("$f", file);
        if (!string.IsNullOrEmpty(version)) cmd.Parameters.AddWithValue("$v", version);
        cmd.ExecuteNonQuery();
    }

    // ---------------- what was learned about each switch ----------------

    /// <summary>Per switch (host:port): hostname, model, detected type, last seen version and the last thing done to it.</summary>
    public sealed record SwitchState(string Hostname, string Model, string Type, string Version,
        string LastAction, string LastStatus, string LastMessage, DateTime? LastActivity);

    public Dictionary<string, SwitchState> LoadSwitchStates()
    {
        var result = new Dictionary<string, SwitchState>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT host, hostname, model, type, version, last_action, last_status, last_message, last_activity FROM switch_state";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result[r.GetString(0)] = new SwitchState(r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.GetString(6), r.GetString(7),
                !r.IsDBNull(8) && DateTime.TryParse(r.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : null);
        return result;
    }

    public void SaveSwitchState(string host, SwitchState s)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO switch_state (host, hostname, model, type, version, last_action, last_status, last_message, last_activity) " +
                          "VALUES ($h, $hn, $m, $t, $v, $a, $s, $msg, $at)";
        cmd.Parameters.AddWithValue("$h", host);
        cmd.Parameters.AddWithValue("$hn", s.Hostname);
        cmd.Parameters.AddWithValue("$m", s.Model);
        cmd.Parameters.AddWithValue("$t", s.Type);
        cmd.Parameters.AddWithValue("$v", s.Version);
        cmd.Parameters.AddWithValue("$a", s.LastAction);
        cmd.Parameters.AddWithValue("$s", s.LastStatus);
        cmd.Parameters.AddWithValue("$msg", s.LastMessage);
        cmd.Parameters.AddWithValue("$at", (object?)s.LastActivity?.ToString("o", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    // ---------------- staged firmware ----------------

    public Dictionary<string, (string Firmware, DateTime StagedAt)> LoadStaged()
    {
        var result = new Dictionary<string, (string, DateTime)>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT host, firmware, staged_at FROM staged";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result[r.GetString(0)] = (r.GetString(1),
                DateTime.TryParse(r.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : DateTime.MinValue);
        return result;
    }

    /// <summary>Records (or with a null firmware, forgets) what is staged on a switch.</summary>
    public void SetStaged(string host, string? firmware, DateTime stagedAt)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        if (firmware is null)
        {
            cmd.CommandText = "DELETE FROM staged WHERE host = $h";
        }
        else
        {
            cmd.CommandText = "INSERT OR REPLACE INTO staged (host, firmware, staged_at) VALUES ($h, $f, $t)";
            cmd.Parameters.AddWithValue("$f", firmware);
            cmd.Parameters.AddWithValue("$t", stagedAt.ToString("o", CultureInfo.InvariantCulture));
        }
        cmd.Parameters.AddWithValue("$h", host);
        cmd.ExecuteNonQuery();
    }

    // ---------------- helpers ----------------

    private static void Apply(object target, string key, string? value)
    {
        var prop = StoredProperties(target.GetType()).FirstOrDefault(p => p.Name == key);
        if (prop is null || value is null) return;
        if (TryConvert(value, prop.PropertyType, out var v)) prop.SetValue(target, v);
    }

    private static IEnumerable<PropertyInfo> StoredProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite
                        && (p.PropertyType == typeof(string) || p.PropertyType == typeof(int) || p.PropertyType == typeof(bool) || p.PropertyType.IsEnum)
                        && p.GetCustomAttribute<NotPersistedAttribute>() is null);

    private static bool TryConvert(string text, Type type, out object? value)
    {
        value = null;
        if (type == typeof(string)) { value = text; return true; }
        if (type == typeof(int) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) { value = i; return true; }
        if (type == typeof(bool) && bool.TryParse(text, out var b)) { value = b; return true; }
        if (type.IsEnum && Enum.TryParse(type, text, ignoreCase: true, out var e)) { value = e; return true; }
        return false;
    }
}
