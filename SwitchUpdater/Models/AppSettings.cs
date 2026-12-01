namespace SwitchUpdater.Models;

public sealed class AppSettings
{
    /// <summary>Address switches use to reach the TFTP server. Empty = this server's address on the route to each switch.</summary>
    public string TftpServer { get; set; } = "";

    // Built-in TFTP server
    public bool TftpEnabled { get; set; } = true;
    public int TftpPort { get; set; } = 69;
    /// <summary>Firmware is served from here (read requests).</summary>
    public string TftpRootFolder { get; set; } = Path.Combine(DataFolder, "tftp");
    /// <summary>Config backups are written here (write requests). Never served back over TFTP.</summary>
    public string TftpBackupFolder { get; set; } = Path.Combine(DataFolder, "backups");
    /// <summary>Accept uploads from any address, not only from switches in the current run.</summary>
    public bool TftpAllowUploadsFromAnyHost { get; set; }
    /// <summary>Largest block size granted to clients that ask for one. Lower it for links with a small MTU (VPNs).</summary>
    public int TftpMaxBlockSize { get; set; } = 1468;
    /// <summary>Retransmit after this many seconds without an answer (unless the client negotiates its own timeout).</summary>
    public int TftpRetransmitSeconds { get; set; } = 5;
    /// <summary>Retransmissions of the same packet before a transfer is given up.</summary>
    public int TftpRetries { get; set; } = 10;
    public int MaxConcurrentSubnets { get; set; } = 4;
    /// <summary>Prefix length used to work out a switch's subnet when the list doesn't give one.</summary>
    public int SubnetPrefixLength { get; set; } = 24;

    public bool DoBackup { get; set; } = true;
    public bool DoPreCommands { get; set; } = true;
    public bool DoUpgrade { get; set; } = true;
    public bool DoPostCommands { get; set; } = true;
    /// <summary>Collect the LLDP neighbor, ARP and MAC tables (types with table commands), right after the backup.</summary>
    public bool DoTables { get; set; }
    public bool SkipIfOnTargetVersion { get; set; } = true;
    /// <summary>Full update, stage only (no reboot), or activate what was staged.</summary>
    public UpgradeMode UpgradeMode { get; set; } = UpgradeMode.Full;
    public bool AbortOnPreCommandError { get; set; } = true;

    public int SshConnectTimeoutSeconds { get; set; } = 30;
    public int ConnectAttempts { get; set; } = 3;
    public int CommandTimeoutSeconds { get; set; } = 120;
    public int UpgradeTimeoutMinutes { get; set; } = 30;
    public int RebootInitialWaitSeconds { get; set; } = 90;
    public int RebootTimeoutMinutes { get; set; } = 20;

    /// <summary>Last script sent with "Run script on selected" (remembered for next time).</summary>
    public string ScriptText { get; set; } = "execute reboot";
    public bool ScriptWaitForReboot { get; set; }

    public string LogFolder { get; set; } = Path.Combine(DataFolder, "logs");

    public string SwitchListText { get; set; } = "# host, type (fortiswitch|cbs|cbs220|auto), name, firmware file, subnet, config template (all optional but host)\n" +
        "# 10.0.1.10, fortiswitch, core-sw1, FSW_148F-v7-build0453-FORTINET.out\n" +
        "# 10.0.1.20, cbs, access-sw1\n" +
        "# 10.0.1.30\n";

    /// <summary>Switch types, in the order they are tried when detecting a type.</summary>
    public List<TypeProfile> Types { get; set; } = [.. TypeProfile.BuiltIns()];

    public TypeProfile? Profile(string key) => Types.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Display text for an entry's type: "FortiSwitch", "auto", or "auto → FortiSwitch" once detected.</summary>
    public string TypeText(SwitchEntry e)
    {
        var name = e.Type.Length == 0 ? "" : Profile(e.Type)?.Name ?? e.Type;
        return !e.AutoDetect ? name : name.Length == 0 ? "auto" : $"auto → {name}";
    }

    /// <summary>Finds a type by key, display name or alias (ignoring case, spaces and dashes).</summary>
    public TypeProfile? FindType(string name)
    {
        var n = TypeProfile.NormalizeName(name);
        return n.Length == 0 ? null : Types.FirstOrDefault(t => t.Names().Contains(n));
    }

    // ---- persistence (SQLite; properties marked [NotPersisted], i.e. passwords, are never saved) ----

    public static string DataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "SwitchUpdater");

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
