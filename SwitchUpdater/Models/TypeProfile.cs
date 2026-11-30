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

    /// <summary>Staged deployment, step 1: download and install the image without rebooting.</summary>
    public string StageCommands { get; set; } = "";
    /// <summary>Staged deployment, step 2: boot into the staged image. The last command must make the switch reboot.</summary>
    public string ActivateCommands { get; set; } = "";

    /// <summary>Output of backup/pre/upgrade/post commands matching this regex counts as an error.</summary>
    public string ErrorPattern { get; set; } = "";

    /// <summary>Sent (without Enter) when the switch asks a (y/n) question.</summary>
    public string ConfirmResponse { get; set; } = "y";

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

    public static IReadOnlyList<TypeProfile> BuiltIns() => [DefaultFortiSwitch(), DefaultCiscoCbs()];

    public static TypeProfile? BuiltIn(string key) => BuiltIns().FirstOrDefault(t => t.Key == key);

    public static TypeProfile DefaultFortiSwitch() => new()
    {
        Key = "fortiswitch",
        DisplayName = "FortiSwitch",
        Aliases = "forti, fsw, fortinet",
        Username = "admin",
        BackupFileName = "{hostname}_{date}_{time}.conf",
        SessionInitCommands = "",
        IdentifyCommand = "get system status",
        IdentifyPattern = @"(FortiSwitch[\w-]*)",
        VersionCommand = "get system status",
        VersionPattern = @"Version:.*?\b(v\d+\.\d+\.\d+[^\s,]*(?:,build\d+)?)",
        BackupCommands = "execute backup config tftp {backupfile} {tftp}",
        PreUpdateCommands = "",
        UpgradeCommands = "execute restore image tftp {firmware} {tftp}",
        PostUpdateCommands = "",
        // "execute restore image" downloads and reboots in one go, so staging isn't set up by default.
        StageCommands = "",
        ActivateCommands = "",
        ErrorPattern = @"(?i)(command fail|\bfail(ed|ure)?\b|unknown action|parse error|\berror:|invalid)",
        ConfirmResponse = "y",
    };

    public static TypeProfile DefaultCiscoCbs() => new()
    {
        Key = "cbs",
        DisplayName = "Cisco CBS",
        Aliases = "cisco, ciscocbs, cbs250, cbs350",
        Username = "cisco",
        BackupFileName = "{hostname}_{date}_{time}.cfg",
        SessionInitCommands = "terminal datadump",
        IdentifyCommand = "show system",
        IdentifyPattern = @"\b(CBS\d+[\w-]*)",
        VersionCommand = "show version",
        VersionPattern = @"Version:\s*([\d.]+)",
        BackupCommands = "copy running-config tftp://{tftp}/{backupfile}",
        PreUpdateCommands = "",
        UpgradeCommands = "boot system tftp://{tftp}/{firmware}\nreload",
        PostUpdateCommands = "",
        // "boot system" writes the image to the inactive slot and makes it active at the next reboot.
        StageCommands = "boot system tftp://{tftp}/{firmware}",
        ActivateCommands = "reload",
        ErrorPattern = @"(?im)(^\s*% |\bfail(ed|ure)?\b|\berror:|unrecognized|incomplete command|invalid)",
        ConfirmResponse = "Y",
    };

    /// <summary>A new type: generic prompts and patterns, commands left for the user to fill in.</summary>
    public static TypeProfile Blank(string key, string displayName) => new()
    {
        Key = key,
        DisplayName = displayName,
        ErrorPattern = @"(?i)(\bfail(ed|ure)?\b|\berror\b|invalid|unrecognized|unknown command)",
    };
}
