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

    private readonly PasswordVault _vault;
    /// <summary>Version each firmware file installs (Firmware tab), by path relative to the TFTP folder.</summary>
    private readonly Dictionary<string, string> _fwVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _saved = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConfigArchive _archive;
    private readonly ConfigTemplates _templates;
    private readonly NeighborTables _tables;

    public AppState(TftpServer tftp, PasswordVault vault, ConfigArchive archive, ConfigTemplates templates, NeighborTables tables,
        ILogger<AppState> log)
    {
        _tables = tables;
        _tftp = tftp;
        _archive = archive;
        _templates = templates;
        _vault = vault;
        _log = log;
        Settings = AppSettings.Load();
        _saved.UnionWith(_vault.LoadInto(Settings.Types));
        try { foreach (var (f, v) in new SettingsStore(AppSettings.DatabasePath).LoadFirmwareVersions()) _fwVersions[f] = v; }
        catch (Exception ex) { _log.LogError(ex, "Could not read firmware versions"); }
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
            {
                t.Password = Settings.Profile(t.Key)?.Password ?? "";
                t.NewPassword = Settings.Profile(t.Key)?.NewPassword ?? "";
            }
            incoming.SwitchListText = Settings.SwitchListText;
            incoming.ScriptText = Settings.ScriptText;
            incoming.ScriptWaitForReboot = Settings.ScriptWaitForReboot;
            bool tftpChanged = incoming.TftpEnabled != Settings.TftpEnabled || incoming.TftpPort != Settings.TftpPort
                               || incoming.TftpRootFolder != Settings.TftpRootFolder || incoming.TftpBackupFolder != Settings.TftpBackupFolder;
            bool listChanged = incoming.SubnetPrefixLength != Settings.SubnetPrefixLength || TypeNames(incoming) != TypeNames(Settings);
            Settings = incoming;
            Save();
            if (_saved.RemoveWhere(k => Settings.Profile(k.Replace(PasswordVault.NewSuffix, "")) is null) > 0)
                try { _vault.Retain(Settings.Types.Select(t => t.Key)); }
                catch (Exception ex) { _log.LogError(ex, "Could not remove saved passwords of deleted types"); }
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

    /// <summary>True when the type's password is saved (encrypted) and survives restarts.</summary>
    public bool IsPasswordSaved(string type) => _saved.Contains(type);

    /// <summary>
    /// Sets a type's password for this session. With <paramref name="remember"/> it is also saved (encrypted);
    /// without, a previously saved password for the type is forgotten. Returns an error message, or null.
    /// </summary>
    public string? SetCredentials(string type, string? username, string password, bool remember = false)
    {
        if (Settings.Profile(type) is not { } p) return $"Unknown switch type '{type}'";
        if (!string.IsNullOrWhiteSpace(username) && username.Trim() != p.Username)
        {
            p.Username = username.Trim();
            Save();
        }
        p.Password = password;
        ChangeTracker.Bump();
        try
        {
            if (remember) { _vault.Save(p.Key, password); _saved.Add(p.Key); }
            else if (_saved.Remove(p.Key)) _vault.Forget(p.Key);
            return null;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not update the saved password for {Type}", p.Key);
            return $"The password is set for this session, but could not be saved: {ex.Message}";
        }
        finally { ChangeTracker.Bump(); }
    }

    public bool IsNewPasswordSaved(string type) => _saved.Contains(type + PasswordVault.NewSuffix);

    /// <summary>
    /// Sets (or with an empty password clears) the new password a switch gets when it says its password has expired.
    /// With <paramref name="remember"/> it is saved encrypted. Returns an error message, or null.
    /// </summary>
    public string? SetNewPassword(string type, string password, bool remember)
    {
        if (Settings.Profile(type) is not { } p) return $"Unknown switch type '{type}'";
        p.NewPassword = password;
        var key = p.Key + PasswordVault.NewSuffix;
        try
        {
            if (remember && password.Length > 0) { _vault.Save(key, password); _saved.Add(key); }
            else if (_saved.Remove(key)) _vault.Forget(key);
            return null;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not update the saved new password for {Type}", p.Key);
            return $"The new password is set for this session, but could not be saved: {ex.Message}";
        }
        finally { ChangeTracker.Bump(); }
    }

    /// <summary>Once all switches are changed: the new password becomes the type's password (saved if either was).</summary>
    public string? PromoteNewPassword(string type)
    {
        if (Settings.Profile(type) is not { } p) return $"Unknown switch type '{type}'";
        if (p.NewPassword.Length == 0) return "No new password is set";
        bool remember = IsPasswordSaved(p.Key) || IsNewPasswordSaved(p.Key);
        var pw = p.NewPassword;
        return SetCredentials(p.Key, null, pw, remember) ?? SetNewPassword(p.Key, "", false);
    }

    /// <summary>Clears a type's password, from memory and from the saved passwords.</summary>
    public void ForgetPassword(string type)
    {
        if (Settings.Profile(type) is { } p) p.Password = "";
        if (_saved.Remove(type))
            try { _vault.Forget(type); }
            catch (Exception ex) { _log.LogError(ex, "Could not forget the saved password for {Type}", type); }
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
            to.ChangePasswordCommands = from.ChangePasswordCommands;
            to.AfterPasswordChangeCommands = from.AfterPasswordChangeCommands;
            to.PromptAnswers = from.PromptAnswers;
            to.SwitchVariables = from.SwitchVariables;
            to.ConfigIgnorePattern = from.ConfigIgnorePattern;
            to.IfIndexCommand = from.IfIndexCommand;
            to.IfIndexPattern = from.IfIndexPattern;
            to.LldpCommand = from.LldpCommand;
            to.LldpPattern = from.LldpPattern;
            to.LldpSeparator = from.LldpSeparator;
            to.ArpCommand = from.ArpCommand;
            to.ArpPattern = from.ArpPattern;
            to.MacTableCommand = from.MacTableCommand;
            to.MacTablePattern = from.MacTablePattern;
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
        Dictionary<string, SettingsStore.SwitchState> states;
        try { states = new SettingsStore(AppSettings.DatabasePath).LoadSwitchStates(); }
        catch (Exception ex) { _log.LogError(ex, "Could not read saved switch information"); states = []; }
        foreach (var e in entries)
            if (states.TryGetValue(e.HostKey, out var st)) Restore(e, st);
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

    /// <summary>Puts back what was learned about a switch before the list was (re)parsed or the program restarted.</summary>
    private static void Restore(SwitchEntry e, SettingsStore.SwitchState st)
    {
        e.Hostname = st.Hostname;
        if (!e.NameFromList && st.Hostname.Length > 0) e.Name = st.Hostname;
        e.Model = st.Model;
        if (e.AutoDetect) e.Type = st.Type; // shown as "auto → type"; still detected again on every connection
        e.KnownVersion = st.Version;
        e.LastAction = st.LastAction;
        e.LastStatus = Enum.TryParse<SwitchStatus>(st.LastStatus, out var s) ? s : null;
        e.LastMessage = st.LastMessage;
        e.LastActivityAt = st.LastActivity;
    }

    private readonly object _stateLock = new();

    /// <summary>Called when a run is done with a switch: records its name, version and this activity, in memory and in settings.db.</summary>
    private void RememberSwitch(SwitchEntry e, string action)
    {
        if (e.StartedAt is null) return; // never started (stopped before its turn)
        var version = e.VersionAfter.Length > 0 ? e.VersionAfter : e.VersionBefore;
        if (version.Length > 0) e.KnownVersion = version;
        e.LastAction = action;
        e.LastStatus = e.Status;
        e.LastMessage = e.Message;
        e.LastActivityAt = e.FinishedAt ?? DateTime.Now;
        var state = new SettingsStore.SwitchState(e.Hostname, e.Model, e.Type, e.KnownVersion, action, e.Status.ToString(), e.Message, e.LastActivityAt);
        lock (_stateLock)
        {
            try { new SettingsStore(AppSettings.DatabasePath).SaveSwitchState(e.HostKey, state); }
            catch (Exception ex) { _log.LogError(ex, "Could not save information about {Host}", e.HostText); }
        }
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

    /// <summary>Firmware file names (relative to the TFTP folder) each type and switch would use.</summary>
    public IEnumerable<(string File, SwitchEntry? Switch, TypeProfile? Type)> FirmwareReferences()
    {
        foreach (var t in Settings.Types.Where(t => t.FirmwareFile.Trim().Length > 0))
            yield return (Tftp.TftpExpectation.Normalize(t.FirmwareFile.Trim()), null, t);
        foreach (var e in Switches.Where(e => e.Firmware is { Length: > 0 }))
            yield return (Tftp.TftpExpectation.Normalize(e.Firmware!.Trim()), e, null);
    }

    /// <summary>
    /// The name of a queued or running switch that needs this firmware file, if any: the file must not be
    /// deleted, renamed or replaced until the run is over.
    /// </summary>
    public string? FirmwareNeededByRun(string rel)
    {
        if (!IsRunning) return null;
        rel = Tftp.TftpExpectation.Normalize(rel);
        foreach (var e in Switches.Where(e => e.Status is SwitchStatus.Queued or SwitchStatus.Running))
        {
            var files = e.Firmware is { Length: > 0 } f ? [f]
                : Settings.Profile(e.Type) is { } p ? [p.FirmwareFile]
                : Settings.Types.Select(t => t.FirmwareFile); // "auto" not yet detected: any type's default
            if (files.Any(x => string.Equals(Tftp.TftpExpectation.Normalize(x.Trim()), rel, StringComparison.OrdinalIgnoreCase)))
                return e.Name;
        }
        return null;
    }

    /// <summary>The version a firmware file installs, as set on the Firmware tab (null if not set).</summary>
    public string? FirmwareVersion(string file)
    {
        lock (_fwVersions) return _fwVersions.GetValueOrDefault(Tftp.TftpExpectation.Normalize(file.Trim()));
    }

    /// <summary>Sets (or with null/empty, clears) the version a firmware file installs: the target version of every switch that gets it.</summary>
    public string? SetFirmwareVersion(string file, string? version)
    {
        file = Tftp.TftpExpectation.Normalize(file.Trim());
        version = version?.Trim();
        if (version is { Length: > 64 } || version?.Any(char.IsControl) == true) return "The version must be up to 64 characters on one line";
        if (FirmwareNeededByRun(file) is { } sw) return $"'{file}' is needed by {sw} in the current run";
        try { new SettingsStore(AppSettings.DatabasePath).SetFirmwareVersion(file, version); }
        catch (Exception ex) { return $"Could not save: {ex.Message}"; }
        lock (_fwVersions)
        {
            if (string.IsNullOrEmpty(version)) _fwVersions.Remove(file);
            else _fwVersions[file] = version;
        }
        ChangeTracker.Bump();
        return null;
    }

    /// <summary>Keeps a file's version when it is renamed; forgets it when the file is deleted or replaced (new == null).</summary>
    public void MoveFirmwareVersion(string oldFile, string? newFile)
    {
        var v = FirmwareVersion(oldFile);
        if (v is null) return;
        SetFirmwareVersion(oldFile, null);
        if (newFile is not null) SetFirmwareVersion(newFile, v);
    }

    /// <summary>After a rename: types whose default firmware was the old name now use the new one. Returns their names.</summary>
    public List<string> RenameFirmwareDefaults(string oldRel, string newRel)
    {
        lock (_lock)
        {
            var changed = Settings.Types.Where(t => string.Equals(Tftp.TftpExpectation.Normalize(t.FirmwareFile.Trim()), oldRel, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var t in changed) t.FirmwareFile = newRel;
            if (changed.Count > 0) { Save(); ChangeTracker.Bump(); }
            return changed.Select(t => t.Name).ToList();
        }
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
        Dictionary<string, string> versions;
        lock (_fwVersions) versions = new(_fwVersions, StringComparer.OrdinalIgnoreCase); // fixed for the whole run
        var runner = new UpdateRunner(Settings, _tftp, script, versions, _archive, RememberSwitch, _templates, _tables);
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
