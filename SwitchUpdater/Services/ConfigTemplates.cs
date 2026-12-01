using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// Reference configurations ("golden configs"), several named ones per switch type with one as the default, stored in
/// configs.db, and the check of a switch's configuration against one. A switch uses the template named in the switch
/// list's template column, else its type's default. Template lines may use {hostname}, {name}, {host}, {model}
/// (filled in per switch) and {*} (any text). Result: lines of the template missing on the switch, and lines on the
/// switch the template doesn't have (which can be allowed, for templates that only list what must be present).
/// </summary>
public sealed partial class ConfigTemplates(ILogger<ConfigTemplates> log)
{
    private readonly string _dbPath = Path.Combine(AppSettings.DataFolder, "configs.db");
    private readonly object _lock = new();

    public sealed record Template(string Type, string Name, string FileName, string Content, string Ignore, bool ExtraOk,
        bool IsDefault, DateTime UpdatedAt)
    {
        public int LineCount => ConfigArchive.Lines(Content, null).Count;
    }

    /// <summary>Values filled into a template for one switch.</summary>
    public sealed record SwitchValues(string Hostname, string Name, string Host, string Model);

    public sealed record CheckResult(int Missing, int Extra, bool Compliant, List<LineDiff.Line> Lines, int Ignored);

    [GeneratedRegex(@"^[\w][\w .\-]{0,63}$")]
    private static partial Regex NameRegex();

    public static string? CheckName(string name) =>
        NameRegex().IsMatch(name) ? null : "Template names are 1-64 letters, digits, spaces, '.', '_' or '-'";

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS type_templates (type TEXT NOT NULL, name TEXT NOT NULL COLLATE NOCASE, file_name TEXT NOT NULL, " +
                          "content TEXT NOT NULL, ignore TEXT NOT NULL, extra_ok INTEGER NOT NULL, is_default INTEGER NOT NULL, " +
                          "updated_at TEXT NOT NULL, PRIMARY KEY (type, name))";
        cmd.ExecuteNonQuery();
        return conn;
    }

    /// <summary>Templates of one type (or of all types when null), default first.</summary>
    public List<Template> List(string? type = null)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT type, name, file_name, content, ignore, extra_ok, is_default, updated_at FROM type_templates" +
                              (type is null ? "" : " WHERE type = $t COLLATE NOCASE") + " ORDER BY type, is_default DESC, name";
            if (type is not null) cmd.Parameters.AddWithValue("$t", type);
            using var r = cmd.ExecuteReader();
            var list = new List<Template>();
            while (r.Read())
                list.Add(new Template(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5) != 0,
                    r.GetInt64(6) != 0,
                    DateTime.TryParse(r.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : DateTime.MinValue));
            return list;
        }
    }

    public Template? Get(string type, string name) =>
        List(type).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The template a switch is checked against: the one named in the list, else the type's default.
    /// <paramref name="missingName"/> is set when the list names a template that doesn't exist.
    /// </summary>
    public Template? For(string type, string? assigned, out string? missingName)
    {
        missingName = null;
        var all = List(type);
        if (!string.IsNullOrWhiteSpace(assigned))
        {
            var t = all.FirstOrDefault(x => string.Equals(x.Name, assigned.Trim(), StringComparison.OrdinalIgnoreCase));
            if (t is null) missingName = assigned.Trim();
            return t;
        }
        return all.FirstOrDefault(x => x.IsDefault);
    }

    /// <summary>
    /// Adds or updates a template (renaming it from <paramref name="oldName"/> if given). The first template of a type
    /// becomes its default; making one the default clears the flag on the others.
    /// </summary>
    public void Save(Template t, string? oldName = null)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            void Exec(string sql, params (string, object)[] ps)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
                cmd.ExecuteNonQuery();
            }
            long Count()
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT COUNT(*) FROM type_templates WHERE type = $t AND is_default = 1";
                cmd.Parameters.AddWithValue("$t", t.Type);
                return (long)cmd.ExecuteScalar()!;
            }
            if (oldName is not null && !string.Equals(oldName, t.Name, StringComparison.OrdinalIgnoreCase))
                Exec("DELETE FROM type_templates WHERE type = $t AND name = $n", ("$t", t.Type), ("$n", oldName));
            if (t.IsDefault) Exec("UPDATE type_templates SET is_default = 0 WHERE type = $t", ("$t", t.Type));
            Exec("INSERT OR REPLACE INTO type_templates (type, name, file_name, content, ignore, extra_ok, is_default, updated_at) " +
                 "VALUES ($t, $n, $f, $c, $i, $x, $d, $u)",
                ("$t", t.Type), ("$n", t.Name), ("$f", t.FileName), ("$c", t.Content), ("$i", t.Ignore), ("$x", t.ExtraOk ? 1 : 0),
                ("$d", t.IsDefault ? 1 : 0), ("$u", t.UpdatedAt.ToString("o", CultureInfo.InvariantCulture)));
            if (Count() == 0) // no default yet: this one
                Exec("UPDATE type_templates SET is_default = 1 WHERE type = $t AND name = $n", ("$t", t.Type), ("$n", t.Name));
            tx.Commit();
        }
    }

    /// <summary>Deletes a template; if it was the default, the first remaining one (by name) becomes the default.</summary>
    public void Delete(string type, string name)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM type_templates WHERE type = $t AND name = $n;
                UPDATE type_templates SET is_default = 1
                WHERE type = $t AND NOT EXISTS (SELECT 1 FROM type_templates WHERE type = $t AND is_default = 1)
                  AND name = (SELECT MIN(name) FROM type_templates WHERE type = $t);
                """;
            cmd.Parameters.AddWithValue("$t", type);
            cmd.Parameters.AddWithValue("$n", name);
            cmd.ExecuteNonQuery();
        }
    }

    [GeneratedRegex(@"\{(hostname|name|host|model)\}", RegexOptions.IgnoreCase)]
    private static partial Regex ValueRegex();

    /// <summary>
    /// Compares a switch's configuration with a template. In the returned lines the template is the "old" side:
    /// Removed = in the template but missing on the switch, Added = on the switch but not in the template.
    /// </summary>
    /// <param name="typeIgnore">The switch type's "ignore in config diffs" regex, applied to both sides.</param>
    public static CheckResult Check(Template t, string config, SwitchValues values, string? typeIgnore)
    {
        var ignores = new List<Regex>();
        foreach (var rx in new[] { typeIgnore, t.Ignore })
            if (!string.IsNullOrWhiteSpace(rx))
                try { ignores.Add(new Regex(rx, RegexOptions.None, TimeSpan.FromSeconds(1))); }
                catch (ArgumentException) { /* validated on save */ }
        bool Keep(string l) => !ignores.Any(r => r.IsMatch(l));

        var allSwitch = ConfigArchive.Lines(config, null);
        var switchLines = allSwitch.Where(Keep).ToList();
        var templateLines = ConfigArchive.Lines(t.Content, null)
            .Select(l => ValueRegex().Replace(l, m => m.Groups[1].Value.ToLowerInvariant() switch
            {
                "hostname" => values.Hostname,
                "name" => values.Name,
                "host" => values.Host,
                _ => values.Model,
            }))
            .Where(Keep).ToList();

        // Template lines with {*} match any switch line that fits the pattern: such a switch line is compared
        // as the template line itself, so the diff sees them as equal. The switch's own text is shown afterwards.
        // A line that is literally in the template stays itself; otherwise the most specific pattern wins
        // (the one with the most literal text), so " ip address {*}" beats a bare "{*}".
        var literal = templateLines.Where(l => !l.Contains("{*}")).ToHashSet(StringComparer.Ordinal);
        var patterns = templateLines.Where(l => l.Contains("{*}")).Distinct()
            .Select(l => (Line: l, Literal: l.Replace("{*}", "").Length,
                          Rx: new Regex("^" + string.Join(".*", l.Split("{*}").Select(Regex.Escape)) + "$", RegexOptions.None, TimeSpan.FromSeconds(1))))
            .OrderByDescending(p => p.Literal)
            .ToList();
        var compared = switchLines
            .Select(l => literal.Contains(l) ? l : patterns.FirstOrDefault(p => p.Rx.IsMatch(l)).Line ?? l)
            .ToList();

        var diff = LineDiff.Compare(templateLines, compared)
            .Select(l => l.Kind == LineDiff.Kind.Removed ? l : l with { Text = switchLines[l.New!.Value - 1] })
            .ToList();
        int missing = diff.Count(l => l.Kind == LineDiff.Kind.Removed);
        int extra = diff.Count(l => l.Kind == LineDiff.Kind.Added);
        return new CheckResult(missing, extra, missing == 0 && (t.ExtraOk || extra == 0), diff, allSwitch.Count - switchLines.Count);
    }

    /// <summary>One-line summary, e.g. "matches the template" or "3 missing, 2 extra".</summary>
    public static string Summary(CheckResult r, bool extraOk) =>
        r.Compliant
            ? (r.Extra > 0 && extraOk ? $"matches the template ({r.Extra} extra allowed)" : "matches the template")
            : string.Join(", ", new[] { r.Missing > 0 ? $"{r.Missing} missing" : null, r.Extra > 0 && !extraOk ? $"{r.Extra} extra" : null }.OfType<string>());

    /// <summary>Checks a just-archived backup against the switch's template and logs it; returns the summary, or null without one.</summary>
    public string? TryCheck(SwitchEntry e, TypeProfile profile, string config)
    {
        try
        {
            var t = For(profile.Key, e.Template, out var missingName);
            if (missingName is not null)
            {
                e.Info($"Template '{missingName}' (from the switch list) doesn't exist for {profile.Name}");
                return $"template '{missingName}' not found";
            }
            if (t is null) return null;
            var r = Check(t, config, new SwitchValues(e.Hostname, e.Name, e.HostText, e.Model), profile.ConfigIgnorePattern);
            var summary = Summary(r, t.ExtraOk);
            e.Info($"Template '{t.Name}' ({t.FileName}): {summary}");
            return summary;
        }
        catch (Exception ex) when (ex is SqliteException or RegexMatchTimeoutException)
        {
            log.LogError(ex, "Template check failed for {Host}", e.HostText);
            e.Info($"Template check failed: {ex.Message}");
            return null;
        }
    }
}
