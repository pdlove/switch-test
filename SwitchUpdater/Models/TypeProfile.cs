using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SwitchUpdater.Models;

/// <summary>
/// One switch type: how to recognise it, its credentials and firmware, and the CLI commands used.
/// Types are data: add one on the Switch types tab (blank or copied from an existing type), no code changes needed.
/// Multi-line command fields run one command per line. Lines starting with '#' are ignored.
/// Placeholders: {tftp} {firmware} {backupfile} {name} {hostname} {host} {date} {time} {type}
/// </summary>
public sealed partial class TypeProfile
{
    /// <summary>Short identifier used in the switch list and the {type} placeholder, e.g. "fortiswitch".</summary>
    public string Key { get; set; } = "";

    public string DisplayName { get; set; } = "";

    /// <summary>Other names accepted in the switch list's type column, comma separated.</summary>
    public string Aliases { get; set; } = "";

    public string Username { get; set; } = "admin";

    /// <summary>Never written to disk.</summary>
    [NotPersisted]
    [JsonIgnore]
    public string Password { get; set; } = "";

    /// <summary>
    /// Given to a switch that says the password has expired and asks for a new one; also tried when the
    /// password is rejected (the switch was changed already). Never written to disk (only saved encrypted, like Password).
    /// </summary>
    [NotPersisted]
    [JsonIgnore]
    public string NewPassword { get; set; } = "";

    public int Port { get; set; } = 22;

    /// <summary>Default firmware file name on the TFTP server (can be overridden per switch).</summary>
    public string FirmwareFile { get; set; } = "";

    /// <summary>If set, the version reported after the update must contain this text.
    /// Also used to skip switches that already run it.</summary>
    public string TargetVersion { get; set; } = "";

    public string BackupFileName { get; set; } = "{hostname}_{date}_{time}.cfg";

    /// <summary>Run once after every login (e.g. disable paging).</summary>
    public string SessionInitCommands { get; set; } = "";

    public string IdentifyCommand { get; set; } = "";
    /// <summary>Regex that must match the identify output for the switch to be accepted as this type.
    /// Also used to detect the type of switches listed as "auto". The first capture group (if any) is shown as the model.</summary>
    public string IdentifyPattern { get; set; } = "";

    /// <summary>Regex whose first capture group is the hostname, applied to the identify output.
    /// Falls back to the CLI prompt when it doesn't match.</summary>
    public string HostnamePattern { get; set; } = DefaultHostnamePattern;

    public const string DefaultHostnamePattern = @"(?im)^\s*(?:Hostname|System Name)\s*:\s*(\S+)";

    public string VersionCommand { get; set; } = "";
    /// <summary>Regex whose first capture group is the firmware version.</summary>
    public string VersionPattern { get; set; } = "";

    public string BackupCommands { get; set; } = "";
    public string PreUpdateCommands { get; set; } = "";
    /// <summary>The last command is expected to make the switch reboot.</summary>
    public string UpgradeCommands { get; set; } = "";
    public string PostUpdateCommands { get; set; } = "";

    /// <summary>
    /// Run when a new password is set and the switch still accepted the old one: change the login's password to
    /// {newpassword} ({username} is the login). Afterwards a second login with the new password must work.
    /// </summary>
    public string ChangePasswordCommands { get; set; } = "";
    /// <summary>Run after the password was changed (by those commands, or when the switch asked for it), e.g. to save the configuration.</summary>
    public string AfterPasswordChangeCommands { get; set; } = "";

    /// <summary>Staged deployment, step 1: download and install the image without rebooting.</summary>
    public string StageCommands { get; set; } = "";
    /// <summary>Staged deployment, step 2: boot into the staged image. The last command must make the switch reboot.</summary>
    public string ActivateCommands { get; set; } = "";

    // ---- Neighbor and address tables (net-loom compatible; see Models/NetLoomContracts.cs) ----
    // Each: a command and a regex with named groups, matched over the whole output (every match is a row).

    /// <summary>Optional: the ifIndex of each port, so rows can be matched to net-loom's interfaces.
    /// Groups: port, index (without index, ports are numbered 1, 2, … in the order they appear).</summary>
    public string IfIndexCommand { get; set; } = "";
    public string IfIndexPattern { get; set; } = "";
    /// <summary>LLDP neighbors. Groups: port (local, required), chassis, portid, portdesc, sysname, mgmtip.</summary>
    public string LldpCommand { get; set; } = "";
    public string LldpPattern { get; set; } = "";
    /// <summary>Optional regex that splits the LLDP output into one block per neighbor; the pattern is then matched once per block.</summary>
    public string LldpSeparator { get; set; } = "";
    /// <summary>ARP table. Groups: ip and mac (required), port, vlan.</summary>
    public string ArpCommand { get; set; } = "";
    public string ArpPattern { get; set; } = "";
    /// <summary>MAC address table. Groups: mac (required), vlan, port, flags (e.g. dynamic/static).</summary>
    public string MacTableCommand { get; set; } = "";
    public string MacTablePattern { get; set; } = "";

    [JsonIgnore]
    public bool CanCollectTables =>
        (LldpCommand.Trim().Length > 0 && LldpPattern.Trim().Length > 0) || (ArpCommand.Trim().Length > 0 && ArpPattern.Trim().Length > 0)
        || (MacTableCommand.Trim().Length > 0 && MacTablePattern.Trim().Length > 0);

    /// <summary>Config lines matching this regex are left out of config diffs (e.g. a save counter that changes every time).</summary>
    public string ConfigIgnorePattern { get; set; } = "";

    /// <summary>Output of backup/pre/upgrade/post commands matching this regex counts as an error.</summary>
    public string ErrorPattern { get; set; } = "";

    /// <summary>Sent (without Enter) when the switch asks a (y/n) question.</summary>
    public string ConfirmResponse { get; set; } = "y";

    /// <summary>
    /// Answers to specific prompts, one per line: <c>regex =&gt; answer</c>. Checked before the generic (y/n) answer.
    /// The regex is matched against the last line of output; <c>{enter}</c> in the answer sends Enter.
    /// E.g. <c>reboot now\? *\(y/n\) =&gt; n{enter}</c> or <c>\[confirm\] =&gt; y{enter}</c>.
    /// </summary>
    public string PromptAnswers { get; set; } = "";

    /// <summary>
    /// Placeholders read from the switch after it is identified, one per line: <c>name: command =&gt; regex</c>.
    /// The regex's first group becomes {name} in commands, e.g.
    /// <c>inactiveimage: show bootvar =&gt; (?m)^\s*\d+\s+(image-\d)\b.*Not active</c>.
    /// </summary>
    public string SwitchVariables { get; set; } = "";

    /// <summary>Placeholders that are always set; switch variables can't use these names.</summary>
    public static readonly string[] ReservedVariables = ["tftp", "firmware", "backupfile", "name", "hostname", "host", "date", "time", "type"];

    public sealed record PromptAnswer(Regex Prompt, string Answer);
    public sealed record SwitchVariable(string Name, string Command, string Pattern);

    /// <summary>Parses <see cref="PromptAnswers"/>. Throws <see cref="FormatException"/> naming the bad line.</summary>
    public List<PromptAnswer> ParsePromptAnswers()
    {
        var list = new List<PromptAnswer>();
        foreach (var (line, n) in Lines(PromptAnswers))
        {
            int i = line.LastIndexOf("=>", StringComparison.Ordinal);
            if (i <= 0) throw new FormatException($"{Name}: prompt answer line {n} should be 'regex => answer'");
            var rx = line[..i].Trim();
            try { list.Add(new PromptAnswer(new Regex(rx, RegexOptions.IgnoreCase), line[(i + 2)..].Trim().Replace("{enter}", "\r", StringComparison.OrdinalIgnoreCase))); }
            catch (ArgumentException ex) { throw new FormatException($"{Name}: prompt answer line {n}: invalid regex '{rx}': {ex.Message}"); }
        }
        return list;
    }

    /// <summary>Parses <see cref="SwitchVariables"/>. Throws <see cref="FormatException"/> naming the bad line.</summary>
    public List<SwitchVariable> ParseSwitchVariables()
    {
        var list = new List<SwitchVariable>();
        foreach (var (line, n) in Lines(SwitchVariables))
        {
            int colon = line.IndexOf(':');
            int arrow = line.IndexOf("=>", StringComparison.Ordinal);
            if (colon <= 0 || arrow < colon) throw new FormatException($"{Name}: switch placeholder line {n} should be 'name: command => regex'");
            var name = line[..colon].Trim().ToLowerInvariant();
            var cmd = line[(colon + 1)..arrow].Trim();
            var rx = line[(arrow + 2)..].Trim();
            if (!VariableNameRegex().IsMatch(name)) throw new FormatException($"{Name}: switch placeholder name '{name}' must be letters, digits and _");
            if (ReservedVariables.Contains(name)) throw new FormatException($"{Name}: '{{{name}}}' is a built-in placeholder");
            if (cmd.Length == 0 || rx.Length == 0) throw new FormatException($"{Name}: switch placeholder '{name}' needs a command and a regex");
            try { _ = new Regex(rx); }
            catch (ArgumentException ex) { throw new FormatException($"{Name}: switch placeholder '{name}': invalid regex '{rx}': {ex.Message}"); }
            if (list.Any(v => v.Name == name)) throw new FormatException($"{Name}: switch placeholder '{name}' is defined twice");
            list.Add(new SwitchVariable(name, cmd, rx));
        }
        return list;
    }

    private static IEnumerable<(string Line, int Number)> Lines(string text) =>
        text.Replace("\r", "").Split('\n').Select((l, i) => (l.Trim(), i + 1)).Where(x => x.Item1.Length > 0 && !x.Item1.StartsWith('#'));

    [GeneratedRegex(@"^[a-z][a-z0-9_]{0,31}$")]
    private static partial Regex VariableNameRegex();

    /// <summary>True when the type has both stage and activate commands.</summary>
    [JsonIgnore]
    public bool CanStage => HasCommands(StageCommands) && HasCommands(ActivateCommands);

    [JsonIgnore]
    public bool CanIdentify => !string.IsNullOrWhiteSpace(IdentifyCommand) && !string.IsNullOrWhiteSpace(IdentifyPattern);

    [JsonIgnore]
    public string Name => DisplayName.Length > 0 ? DisplayName : Key;

    private static bool HasCommands(string text) =>
        text.Replace("\r", "").Split('\n').Any(l => l.Trim() is { Length: > 0 } t && !t.StartsWith('#'));

    /// <summary>Lower case, without spaces, dashes and underscores, so "Cisco CBS", "cisco-cbs" and "ciscocbs" are equal.</summary>
    public static string NormalizeName(string s) => NonAlnumRegex().Replace(s.Trim().ToLowerInvariant(), "");

    [GeneratedRegex(@"[\s\-_]")]
    private static partial Regex NonAlnumRegex();

    /// <summary>Key, display name and aliases, normalised.</summary>
    public IEnumerable<string> Names() =>
        new[] { Key, DisplayName }.Concat(Aliases.Split([',', ';'], StringSplitOptions.TrimEntries))
            .Select(NormalizeName).Where(n => n.Length > 0).Distinct();

    public TypeProfile Clone() => (TypeProfile)MemberwiseClone();

    /// <summary>Reserved word in the list's type column: detect the type by connecting.</summary>
    public const string AutoKey = "auto";

    // ---------------- built-in types ----------------
    // Defined in SwitchTypes/*.json, compiled in as embedded resources (in file-name order).

    private static readonly Lazy<IReadOnlyList<TypeProfile>> EmbeddedBuiltIns = new(LoadBuiltIns);

    /// <summary>The built-in types, as fresh copies.</summary>
    public static IReadOnlyList<TypeProfile> BuiltIns() => EmbeddedBuiltIns.Value.Select(t => t.Clone()).ToList();

    public static TypeProfile? BuiltIn(string key) =>
        EmbeddedBuiltIns.Value.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase))?.Clone();

    private static IReadOnlyList<TypeProfile> LoadBuiltIns()
    {
        var asm = typeof(TypeProfile).Assembly;
        var list = new List<TypeProfile>();
        foreach (var name in asm.GetManifestResourceNames()
                     .Where(n => n.StartsWith("SwitchTypes/", StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                     .Order(StringComparer.Ordinal))
        {
            using var stream = asm.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            try
            {
                // basedOn may refer to a built-in defined in an earlier file.
                list.AddRange(Services.TypeJson.Import(reader.ReadToEnd(),
                    n => list.FirstOrDefault(t => t.Names().Contains(NormalizeName(n)))).Types);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException($"Built-in switch type resource {name} is invalid: {ex.Message}", ex);
            }
        }
        return list;
    }

    /// <summary>A new type: generic prompts and patterns, commands left for the user to fill in.</summary>
    public static TypeProfile Blank(string key, string displayName) => new()
    {
        Key = key,
        DisplayName = displayName,
        ErrorPattern = @"(?i)(\bfail(ed|ure)?\b|\berror\b|invalid|unrecognized|unknown command)",
    };
}
