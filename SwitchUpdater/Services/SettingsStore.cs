using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// Stores settings in a small SQLite database as (section, key, value) rows:
/// section "General" for <see cref="AppSettings"/>, "FortiSwitch" / "CiscoCbs" for the vendor profiles.
/// Only string/int/bool properties are stored; [NotPersisted] properties (passwords) are skipped.
/// Keys missing from the database keep their defaults, so new settings appear automatically.
/// </summary>
public sealed class SettingsStore(string path)
{
    private const string General = "General";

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
            """;
        cmd.ExecuteNonQuery();
        return conn;
    }

    public AppSettings Load()
    {
        var settings = new AppSettings();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT section, key, value FROM settings";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var section = r.GetString(0);
            object? target = section switch
            {
                General => settings,
                nameof(AppSettings.FortiSwitch) => settings.FortiSwitch,
                nameof(AppSettings.CiscoCbs) => settings.CiscoCbs,
                _ => null,
            };
            if (target is null) continue;
            var prop = StoredProperties(target.GetType()).FirstOrDefault(p => p.Name == r.GetString(1));
            if (prop is null || r.IsDBNull(2)) continue;
            if (TryConvert(r.GetString(2), prop.PropertyType, out var value))
                prop.SetValue(target, value);
        }
        return settings;
    }

    public void Save(AppSettings settings)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO settings (section, key, value) VALUES ($s, $k, $v)";
        var ps = cmd.Parameters.Add("$s", SqliteType.Text);
        var pk = cmd.Parameters.Add("$k", SqliteType.Text);
        var pv = cmd.Parameters.Add("$v", SqliteType.Text);

        foreach (var (section, target) in new (string, object)[]
                 {
                     (General, settings),
                     (nameof(AppSettings.FortiSwitch), settings.FortiSwitch),
                     (nameof(AppSettings.CiscoCbs), settings.CiscoCbs),
                 })
        {
            foreach (var prop in StoredProperties(target.GetType()))
            {
                ps.Value = section;
                pk.Value = prop.Name;
                pv.Value = Convert.ToString(prop.GetValue(target), CultureInfo.InvariantCulture) ?? (object)DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    private static IEnumerable<PropertyInfo> StoredProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite
                        && (p.PropertyType == typeof(string) || p.PropertyType == typeof(int) || p.PropertyType == typeof(bool))
                        && p.GetCustomAttribute<NotPersistedAttribute>() is null);

    private static bool TryConvert(string text, Type type, out object? value)
    {
        value = null;
        if (type == typeof(string)) { value = text; return true; }
        if (type == typeof(int) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) { value = i; return true; }
        if (type == typeof(bool) && bool.TryParse(text, out var b)) { value = b; return true; }
        return false;
    }
}
