using System.Text.Json;
using System.Text.Json.Serialization;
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

    // ---- persistence (passwords are [JsonIgnore] and never saved) ----

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SwitchUpdater", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? new AppSettings();
        }
        catch
        {
            // Corrupt settings: fall back to defaults.
        }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
    }
}
