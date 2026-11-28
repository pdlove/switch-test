using CommunityToolkit.Mvvm.ComponentModel;

namespace SwitchUpdater.Models;

public sealed partial class AppSettings : ObservableObject
{
    [ObservableProperty] private string _tftpServer = "";
    [ObservableProperty] private int _maxConcurrentSubnets = 4;
    /// <summary>Prefix length used to work out a switch's subnet when the list doesn't give one.</summary>
    [ObservableProperty] private int _subnetPrefixLength = 24;

    [ObservableProperty] private bool _doBackup = true;
    [ObservableProperty] private bool _doPreCommands = true;
    [ObservableProperty] private bool _doUpgrade = true;
    [ObservableProperty] private bool _doPostCommands = true;
    [ObservableProperty] private bool _skipIfOnTargetVersion = true;
    [ObservableProperty] private bool _abortOnPreCommandError = true;

    [ObservableProperty] private int _commandTimeoutSeconds = 120;
    [ObservableProperty] private int _upgradeTimeoutMinutes = 30;
    [ObservableProperty] private int _rebootInitialWaitSeconds = 90;
    [ObservableProperty] private int _rebootTimeoutMinutes = 20;

    [ObservableProperty] private string _logFolder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SwitchUpdater", "logs");

    [ObservableProperty] private string _switchListText =
        "# host, type (fortiswitch|cbs), name (optional), firmware file (optional), subnet (optional)\n" +
        "# 10.0.1.10, fortiswitch, core-sw1, FSW_148F-v7-build0453-FORTINET.out\n" +
        "# 10.0.1.20, cbs, access-sw1\n";

    public TypeProfile FortiSwitch { get; set; } = TypeProfile.DefaultFortiSwitch();
    public TypeProfile CiscoCbs { get; set; } = TypeProfile.DefaultCiscoCbs();

    public TypeProfile Profile(SwitchType type) => type == SwitchType.FortiSwitch ? FortiSwitch : CiscoCbs;

    // ---- persistence (SQLite; properties marked [NotPersisted], i.e. passwords, are never saved) ----

    public static string DataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SwitchUpdater");

    public static string DatabasePath => Path.Combine(DataFolder, "settings.db");

    public static AppSettings Load()
    {
        try
        {
            return new Services.SettingsStore(DatabasePath).Load();
        }
        catch
        {
            // Unreadable database: start from defaults rather than refusing to open.
            return new AppSettings();
        }
    }

    public void Save() => new Services.SettingsStore(DatabasePath).Save(this);
}

/// <summary>Marks a settings property that must never be written to disk.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class NotPersistedAttribute : Attribute;
