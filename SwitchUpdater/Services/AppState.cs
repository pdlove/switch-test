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
    /// <summary>Changes whenever the list is re-parsed (switch ids are reassigned), so clients drop their selection.</summary>
    public int ListVersion { get; private set; }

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
            foreach (var t in incoming.Types)
                t.Password = Settings.Profile(t.Key)?.Password ?? "";
            incoming.SwitchListText = Settings.SwitchListText;
            incoming.ScriptText = Settings.ScriptText;
            incoming.ScriptWaitForReboot = Settings.ScriptWaitForReboot;
            bool tftpChanged = incoming.TftpEnabled != Settings.TftpEnabled || incoming.TftpPort != Settings.TftpPort
                               || incoming.TftpRootFolder != Settings.TftpRootFolder || incoming.TftpBackupFolder != Settings.TftpBackupFolder;
            bool listChanged = incoming.SubnetPrefixLength != Settings.SubnetPrefixLength || TypeNames(incoming) != TypeNames(Settings);
            Settings = incoming;
            Save();
            if (tftpChanged) _tftp.Configure(Settings);
            else _tftp.UseSettings(Settings); // timing settings apply without a restart
            if (listChanged) ApplyListLocked(Settings.SwitchListText);
            ChangeTracker.Bump();
            return null;
        }
    }

    /// <summary>What the list parser depends on: a change re-parses the list.</summary>
    private static string TypeNames(AppSettings s) =>
        string.Join('|', s.Types.Select(t => $"{t.Key}:{t.Port}:{string.Join(',', t.Names())}"));

    public void SetCredentials(string type, string? username, string password)
    {
        if (Settings.Profile(type) is not { } p) return;
        if (!string.IsNullOrWhiteSpace(username) && username.Trim() != p.Username)
        {
            p.Username = username.Trim();
            Save();
        }
        p.Password = password;
        ChangeTracker.Bump();
    }

    public string? RestoreDefaults(string type)
    {
        lock (_lock)
        {
            if (IsRunning) return "Not while a run is in progress.";
            if (TypeProfile.BuiltIn(type) is not { } from) return "Only built-in types have defaults.";
            if (Settings.Profile(type) is not { } to) return $"Unknown type '{type}'.";
            to.BackupFileName = from.BackupFileName;
            to.SessionInitCommands = from.SessionInitCommands;
            to.IdentifyCommand = from.IdentifyCommand;
            to.IdentifyPattern = from.IdentifyPattern;
            to.HostnamePattern = from.HostnamePattern;
            to.VersionCommand = from.VersionCommand;
            to.VersionPattern = from.VersionPattern;
            to.BackupCommands = from.BackupCommands;
            to.UpgradeCommands = from.UpgradeCommands;
            to.StageCommands = from.StageCommands;
            to.ActivateCommands = from.ActivateCommands;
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
        var staged = LoadStaged();
        foreach (var e in entries)
            if (staged.TryGetValue(e.HostKey, out var st))
            {
                e.StagedFirmware = st.Firmware;
                e.StagedAt = st.StagedAt;
            }
        Switches = entries;
        ListVersion++;
        ListErrors = errors.Count == 0
            ? $"{entries.Count} switches in {entries.Select(e => e.Subnet).Distinct().Count()} subnets."
            : string.Join('\n', errors);
        ChangeTracker.Bump();
    }

    private Dictionary<string, (string Firmware, DateTime StagedAt)> LoadStaged()
    {
        try { return new SettingsStore(AppSettings.DatabasePath).LoadStaged(); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not read staged firmware records");
            return [];
        }
    }

    // ---------------- run control ----------------

    /// <summary>Types whose password is needed: the listed type, or for "auto" entries every type that can be detected.</summary>
    public List<TypeProfile> MissingPasswords(IEnumerable<SwitchEntry> entries) =>
        entries.SelectMany(IEnumerable<TypeProfile> (e) => e.AutoDetect
                ? Settings.Types.Where(t => t.CanIdentify)
                : Settings.Profile(e.Type) is { } p ? [p] : [])
            .Distinct()
            .Where(t => string.IsNullOrEmpty(t.Password)).ToList();

    /// <summary>The given switches, or all of them when <paramref name="ids"/> is null.</summary>
    public List<SwitchEntry> ByIds(IEnumerable<int>? ids)
    {
        if (ids is null) return [.. Switches];
        var set = ids.ToHashSet();
        return Switches.Where(s => set.Contains(s.Id)).ToList();
    }

    /// <summary>Pending switches a Start would run: all, or only those in <paramref name="ids"/>.</summary>
    public List<SwitchEntry> PendingTargets(IEnumerable<int>? ids) => ByIds(ids).Where(s => s.Status == SwitchStatus.Pending).ToList();

    public enum StartResult { Started, AlreadyRunning, NothingPending, PasswordsMissing, NoSelection, NoCommands }

    /// <summary>Runs the pending switches: all, or only the selected ones (<paramref name="ids"/>).</summary>
    public StartResult Start(IReadOnlyCollection<int>? ids)
    {
        lock (_lock)
        {
            if (IsRunning) return StartResult.AlreadyRunning;
            if (ids is { Count: 0 }) return StartResult.NoSelection;
            var targets = PendingTargets(ids);
            if (targets.Count == 0) return StartResult.NothingPending;
            if (MissingPasswords(targets).Count > 0) return StartResult.PasswordsMissing;
            return LaunchLocked(targets, null);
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

    /// <summary>Resets all switches, or only the selected ones.</summary>
    public string? Reset(IReadOnlyCollection<int>? ids)
    {
        lock (_lock)
        {
            if (IsRunning) return "Not while a run is in progress.";
            foreach (var s in ByIds(ids)) s.Reset();
            return null;
        }
    }

    /// <summary>Resets failed and cancelled switches: all, or only among the selected ones.</summary>
    public string? RetryFailed(IReadOnlyCollection<int>? ids)
    {
        lock (_lock)
        {
            if (IsRunning) return "Not while a run is in progress.";
            foreach (var s in ByIds(ids).Where(s => s.Status is SwitchStatus.Failed or SwitchStatus.Cancelled)) s.Reset();
            return null;
        }
    }

    /// <summary>Forgets that firmware was staged on the selected switches (e.g. it was activated by hand).</summary>
    public string? ForgetStaged(IReadOnlyCollection<int>? ids)
    {
        lock (_lock)
        {
            if (IsRunning) return "Not while a run is in progress.";
            var store = new SettingsStore(AppSettings.DatabasePath);
            foreach (var s in ByIds(ids).Where(s => s.StagedFirmware.Length > 0))
            {
                store.SetStaged(s.HostKey, null, DateTime.Now);
                s.StagedFirmware = "";
                s.StagedAt = null;
            }
            return null;
        }
    }
}
