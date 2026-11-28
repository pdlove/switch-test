using CommunityToolkit.Mvvm.ComponentModel;

namespace SwitchUpdater.Models;

/// <summary>
/// Everything that differs between switch vendors: credentials, firmware and the CLI commands used.
/// Multi-line command fields run one command per line. Lines starting with '#' are ignored.
/// Placeholders: {tftp} {firmware} {backupfile} {name} {host} {date} {time} {type}
/// </summary>
public sealed partial class TypeProfile : ObservableObject
{
    [ObservableProperty] private string _username = "admin";

    /// <summary>Never written to disk.</summary>
    [ObservableProperty]
    [property: NotPersisted]
    private string _password = "";

    [ObservableProperty] private int _port = 22;

    /// <summary>Default firmware file name on the TFTP server (can be overridden per switch).</summary>
    [ObservableProperty] private string _firmwareFile = "";

    /// <summary>If set, the version reported after the update must contain this text.
    /// Also used to skip switches that already run it.</summary>
    [ObservableProperty] private string _targetVersion = "";

    [ObservableProperty] private string _backupFileName = "{hostname}_{date}_{time}.cfg";

    /// <summary>Run once after every login (e.g. disable paging).</summary>
    [ObservableProperty] private string _sessionInitCommands = "";

    [ObservableProperty] private string _identifyCommand = "";
    /// <summary>Regex that must match the identify output for the switch to be accepted as this type.
    /// The first capture group (if any) is shown as the model.</summary>
    [ObservableProperty] private string _identifyPattern = "";

    /// <summary>Regex whose first capture group is the hostname, applied to the identify output.
    /// Falls back to the CLI prompt when it doesn't match.</summary>
    [ObservableProperty] private string _hostnamePattern = DefaultHostnamePattern;

    public const string DefaultHostnamePattern = @"(?im)^\s*(?:Hostname|System Name)\s*:\s*(\S+)";

    [ObservableProperty] private string _versionCommand = "";
    /// <summary>Regex whose first capture group is the firmware version.</summary>
    [ObservableProperty] private string _versionPattern = "";

    [ObservableProperty] private string _backupCommands = "";
    [ObservableProperty] private string _preUpdateCommands = "";
    /// <summary>The last command is expected to make the switch reboot.</summary>
    [ObservableProperty] private string _upgradeCommands = "";
    [ObservableProperty] private string _postUpdateCommands = "";

    /// <summary>Output of backup/pre/upgrade/post commands matching this regex counts as an error.</summary>
    [ObservableProperty] private string _errorPattern = "";

    /// <summary>Sent (without Enter) when the switch asks a (y/n) question.</summary>
    [ObservableProperty] private string _confirmResponse = "y";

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
