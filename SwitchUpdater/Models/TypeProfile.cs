using System.Text.Json.Serialization;

namespace SwitchUpdater.Models;

/// <summary>
/// Everything that differs between switch vendors: credentials, firmware and the CLI commands used.
/// Multi-line command fields run one command per line. Lines starting with '#' are ignored.
/// Placeholders: {tftp} {firmware} {backupfile} {name} {host} {date} {time} {type}
/// </summary>
public sealed class TypeProfile
{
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
    /// The first capture group (if any) is shown as the model.</summary>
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

    /// <summary>Output of backup/pre/upgrade/post commands matching this regex counts as an error.</summary>
    public string ErrorPattern { get; set; } = "";

    /// <summary>Sent (without Enter) when the switch asks a (y/n) question.</summary>
    public string ConfirmResponse { get; set; } = "y";

    public static TypeProfile DefaultFortiSwitch() => new()
    {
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
        ErrorPattern = @"(?i)(command fail|\bfail(ed|ure)?\b|unknown action|parse error|\berror:|invalid)",
        ConfirmResponse = "y",
    };

    public static TypeProfile DefaultCiscoCbs() => new()
    {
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
        ErrorPattern = @"(?im)(^\s*% |\bfail(ed|ure)?\b|\berror:|unrecognized|incomplete command|invalid)",
        ConfirmResponse = "Y",
    };
}
