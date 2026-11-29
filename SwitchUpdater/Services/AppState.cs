using SwitchUpdater.Models;
using SwitchUpdater.Services.Tftp;

namespace SwitchUpdater.Services;

/// <summary>Holds settings, the switch list and the current run. Shared by all web clients.</summary>
public sealed class AppState
{
    private readonly TftpServer _tftp;
    private readonly ILogger<AppState> _log;
    private readonly object _lock = new();
    private CancellationTokenSource? _abortCts;
    private CancellationTokenSource? _stopNewCts;

    public AppSettings Settings { get; private set; }
    public IReadOnlyList<SwitchEntry> Switches { get; private set; } = [];
    public string ListErrors { get; private set; } = "";
    public bool IsRunning { get; private set; }
    public bool IsStopping => _stopNewCts?.IsCancellationRequested == true;
    public string LastRunFolder { get; private set; } = "";
    public string LastError { get; private set; } = "";

    public AppState(TftpServer tftp, ILogger<AppState> log)
    {
        _tftp = tftp;
        _log = log;
        Settings = AppSettings.Load();
        ApplyList(Settings.SwitchListText);
        _tftp.Configure(Settings);
    }

    // ---------------- settings ----------------

    /// <summary>Replaces all settings (passwords are kept). Restarts the TFTP server when its settings changed.</summary>
    public string? UpdateSettings(AppSettings incoming)
    {
        lock (_lock)
        {
            if (IsRunning) return "Settings cannot be changed while a run is in progress.";
            incoming.FortiSwitch.Password = Settings.FortiSwitch.Password;
            incoming.CiscoCbs.Password = Settings.CiscoCbs.Password;
            incoming.SwitchListText = Settings.SwitchListText;
            incoming.ScriptText = Settings.ScriptText;
            incoming.ScriptWaitForReboot = Settings.ScriptWaitForReboot;
            bool tftpChanged = incoming.TftpEnabled != Settings.TftpEnabled || incoming.TftpPort != Settings.TftpPort
                               || incoming.TftpRootFolder != Settings.TftpRootFolder || incoming.TftpBackupFolder != Settings.TftpBackupFolder;
            bool prefixChanged = incoming.SubnetPrefixLength != Settings.SubnetPrefixLength;
            Settings = incoming;
            Save();
            if (tftpChanged) _tftp.Configure(Settings);
            else _tftp.UseSettings(Settings); // timing settings apply without a restart
            if (prefixChanged) ApplyListLocked(Settings.SwitchListText);
            ChangeTracker.Bump();
            return null;
        }
    }

    public void SetCredentials(SwitchType type, string? username, string password)
    {
        var p = Settings.Profile(type);
        if (!string.IsNullOrWhiteSpace(username) && username.Trim() != p.Username)
        {
            p.Username = username.Trim();
            Save();
        }
        p.Password = password;
        ChangeTracker.Bump();
    }

    public string? RestoreDefaults(SwitchType type)
    {
        lock (_lock)
        {
            if (IsRunning) return "Not while a run is in progress.";
            var from = type == SwitchType.FortiSwitch ? TypeProfile.DefaultFortiSwitch() : TypeProfile.DefaultCiscoCbs();
            var to = Settings.Profile(type);
            to.BackupFileName = from.BackupFileName;
            to.SessionInitCommands = from.SessionInitCommands;
            to.IdentifyCommand = from.IdentifyCommand;
            to.IdentifyPattern = from.IdentifyPattern;
            to.HostnamePattern = from.HostnamePattern;
            to.VersionCommand = from.VersionCommand;
            to.VersionPattern = from.VersionPattern;
            to.BackupCommands = from.BackupCommands;
            to.UpgradeCommands = from.UpgradeCommands;
            to.ErrorPattern = from.ErrorPattern;
            to.ConfirmResponse = from.ConfirmResponse;
            Save();
            ChangeTracker.Bump();
            return null;
        }
    }

    private void Save()
    {
        try { Settings.Save(); }
        catch (Exception ex) { _log.LogError(ex, "Could not save settings"); }
    }

    // ---------------- list ----------------

    public string? ApplyList(string text)
    {
        lock (_lock)
        {
            if (IsRunning) return "The list cannot be changed while a run is in progress.";
            ApplyListLocked(text);
            Save();
            return null;
        }
    }

    private void ApplyListLocked(string text)
    {
        Settings.SwitchListText = text;
        var (entries, errors) = SwitchListParser.Parse(text, Settings.SubnetPrefixLength, Settings);
        Switches = entries;
        ListErrors = errors.Count == 0
            ? $"{entries.Count} switches in {entries.Select(e => e.Subnet).Distinct().Count()} subnets."
            : string.Join('\n', errors);
        ChangeTracker.Bump();
    }

    // ---------------- run control ----------------

    public List<SwitchType> MissingPasswords() => MissingPasswords(Switches.Where(s => s.Status == SwitchStatus.Pending));

    public List<SwitchType> MissingPasswords(IEnumerable<SwitchEntry> entries) =>
        entries.Select(s => s.Type).Distinct()
            .Where(t => string.IsNullOrEmpty(Settings.Profile(t).Password)).ToList();

    public List<SwitchEntry> ByIds(IEnumerable<int> ids)
    {
        var set = ids.ToHashSet();
        return Switches.Where(s => set.Contains(s.Id)).ToList();
    }

    public enum StartResult { Started, AlreadyRunning, NothingPending, PasswordsMissing, NoSelection, NoCommands }

    public StartResult Start()
    {
        lock (_lock)
        {
            if (IsRunning) return StartResult.AlreadyRunning;
            var list = Switches;
            if (!list.Any(s => s.Status == SwitchStatus.Pending)) return StartResult.NothingPending;
            if (MissingPasswords().Count > 0) return StartResult.PasswordsMissing;
            return LaunchLocked(list, null);
        }
    }

    /// <summary>Sends the same commands to the selected switches (same subnet scheduling as an update run).</summary>
    public StartResult StartScript(IEnumerable<int> ids, string script, bool waitForReboot)
    {
        lock (_lock)
        {
            if (IsRunning) return StartResult.AlreadyRunning;
            var targets = ByIds(ids);
            if (targets.Count == 0) return StartResult.NoSelection;
            if (!SwitchWorker.Commands(script, new()).Any()) return StartResult.NoCommands;
            if (MissingPasswords(targets).Count > 0) return StartResult.PasswordsMissing;

            Settings.ScriptText = script;
            Settings.ScriptWaitForReboot = waitForReboot;
            Save();
            foreach (var t in targets) t.Reset();
            return LaunchLocked(targets, new ScriptJob(script, waitForReboot));
        }
    }

    private StartResult LaunchLocked(IReadOnlyList<SwitchEntry> list, ScriptJob? script)
    {
        _abortCts = new CancellationTokenSource();
        _stopNewCts = new CancellationTokenSource();
        IsRunning = true;
        LastError = "";
        var runner = new UpdateRunner(Settings, _tftp, script);
        LastRunFolder = runner.RunLogFolder;
        ChangeTracker.Bump();

        var abort = _abortCts.Token;
        var stopNew = _stopNewCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await runner.RunAsync(list, abort, stopNew);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _log.LogError(ex, "Run failed");
            }
            finally
            {
                lock (_lock)
                {
                    IsRunning = false;
                    _abortCts?.Dispose();
                    _stopNewCts?.Dispose();
                    _abortCts = _stopNewCts = null;
                }
                ChangeTracker.Bump();
            }
        });
        return StartResult.Started;
    }

    public void StopAfterCurrent()
    {
        lock (_lock) _stopNewCts?.Cancel();
        ChangeTracker.Bump();
    }

    public void Abort()
    {
        lock (_lock)
        {
            _stopNewCts?.Cancel();
            _abortCts?.Cancel();
        }
        ChangeTracker.Bump();
    }

    public string? ResetAll()
    {
        lock (_lock)
        {
            if (IsRunning) return "Not while a run is in progress.";
            foreach (var s in Switches) s.Reset();
            return null;
        }
    }

    public string? RetryFailed()
    {
        lock (_lock)
        {
            if (IsRunning) return "Not while a run is in progress.";
            foreach (var s in Switches.Where(s => s.Status is SwitchStatus.Failed or SwitchStatus.Cancelled)) s.Reset();
            return null;
        }
    }
}
