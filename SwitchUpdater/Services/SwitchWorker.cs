using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using SwitchUpdater.Models;
using SwitchUpdater.Services.Tftp;

namespace SwitchUpdater.Services;

/// <summary>
/// Runs the workflow for one switch:
/// Starting → Fetching Switch Information (type, hostname, version, upgrade decision) → Backing Up Configuration →
/// Running PreCommands → Downloading File → Validating File → Rebooting for update → Verifying Version → Running Post Commands.
/// With <see cref="UpgradeMode.StageOnly"/> the firmware is only downloaded and installed (no pre/post commands, no reboot);
/// <see cref="UpgradeMode.ActivateStaged"/> then reboots into it instead of downloading again.
/// </summary>
/// <param name="firmwareVersions">Version each firmware file installs (Firmware tab); the switch's target version.</param>
public sealed class SwitchWorker(AppSettings settings, string runLogFolder, TftpServer? tftp,
    IReadOnlyDictionary<string, string>? firmwareVersions = null, ConfigArchive? archive = null, ConfigTemplates? templates = null,
    NeighborTables? tables = null)
{
    private sealed class StepFailed(string message) : Exception(message);

    private enum FirmwareAction { None, Full, Stage, Activate }

    private const string UpgradeTimeoutSetting = "Firmware download/upgrade timeout";

    private bool IntegratedTftp => tftp is { Enabled: true, IsListening: true };

    public async Task RunAsync(SwitchEntry e, CancellationToken ct)
    {
        var profile = e.AutoDetect ? null : settings.Profile(e.Type);
        var mode = settings.DoUpgrade ? settings.UpgradeMode : UpgradeMode.Full;
        var warnings = new List<string>();
        string name = e.Name;
        var vars = BaseVars(e);

        e.StartedAt = DateTime.Now;
        e.FinishedAt = null;
        e.Status = SwitchStatus.Running;
        e.Progress = null;
        e.TransferBytes = 0;
        e.TransferTotal = null;
        e.FirmwareUsed = "";
        e.BackupFile = "";
        e.EnterStage(Stage.Starting);

        var cmdTimeout = TimeSpan.FromSeconds(Math.Max(10, settings.CommandTimeoutSeconds));
        SshSession? s = null;
        TftpExpectation? expectation = null;
        try
        {
            if (mode == UpgradeMode.StageOnly && profile is { CanStage: false })
            {
                e.Finish(SwitchStatus.Warning, CannotStage(profile));
                return;
            }

            var addresses = await ResolveAsync(e.Host, ct);

            // --- TFTP server address & tracking ---
            if (vars["tftp"].Length == 0 && IntegratedTftp)
            {
                vars["tftp"] = LocalAddressToward(addresses) ?? "";
                if (vars["tftp"].Length > 0) e.Info($"Using TFTP server address {vars["tftp"]} (this server, on the route to the switch)");
            }
            if ((settings.DoBackup || settings.DoUpgrade) && vars["tftp"].Length == 0)
                throw new StepFailed("No TFTP server address configured");
            if (IntegratedTftp && tftp!.Port != 69)
                e.Info($"Note: the built-in TFTP server listens on port {tftp.Port}; switches normally use port 69");

            if (IntegratedTftp)
            {
                expectation = tftp!.Expect(name, addresses);
                expectation.Progress += t => OnTransferProgress(e, t);
                expectation.Finished += t => OnTransferFinished(e, t);
            }

            // --- Starting + Fetching Switch Information: login, type (checked or detected), hostname ---
            (s, profile, var identifyOutput) = await ConnectAndIdentifyAsync(e, profile, vars, cmdTimeout, ct);

            if (LearnHostname(e, s, identifyOutput, profile, vars) is not null)
            {
                name = e.Name;
                if (expectation is not null) expectation.SwitchName = name;
            }
            vars["backupfile"] = Expand(profile.BackupFileName, vars);
            await ReadSwitchVariablesAsync(s, e, profile, vars, cmdTimeout, ct);
            e.FirmwareUsed = vars["firmware"];
            if (settings.DoBackup) e.BackupFile = vars["backupfile"];
            expectation?.AddFile(vars["firmware"]);
            expectation?.AddFile(vars["backupfile"]);

            if (mode == UpgradeMode.StageOnly && !profile.CanStage)
            {
                e.Finish(SwitchStatus.Warning, CannotStage(profile));
                return;
            }

            // --- version and upgrade decision ---
            var before = await ReadVersionAsync(s, profile, cmdTimeout, ct,
                profile.VersionCommand.Trim() == profile.IdentifyCommand.Trim() ? identifyOutput : null);
            e.VersionBefore = before;
            e.Info($"Current version: {(before.Length > 0 ? before : "(not found)")}");

            var firmware = vars["firmware"];
            // Target: the version set for this firmware file on the Firmware tab, else the type's target version.
            var fileVersion = firmwareVersions?.GetValueOrDefault(TftpExpectation.Normalize(firmware));
            var target = (fileVersion ?? profile.TargetVersion).Trim();
            if (target.Length > 0)
                e.Info($"Target version: {target} ({(fileVersion is not null ? $"set for {firmware} on the Firmware tab" : $"{profile.Name} target version")})");
            bool alreadyOnTarget = target.Length > 0 && before.Contains(target, StringComparison.OrdinalIgnoreCase);
            bool skipUpdate = settings.DoUpgrade && settings.SkipIfOnTargetVersion && alreadyOnTarget;
            bool isStaged = firmware.Length > 0 && string.Equals(e.StagedFirmware, firmware, StringComparison.OrdinalIgnoreCase);
            var action = !settings.DoUpgrade || skipUpdate ? FirmwareAction.None : mode switch
            {
                UpgradeMode.StageOnly => FirmwareAction.Stage,
                UpgradeMode.ActivateStaged when profile.CanStage && isStaged => FirmwareAction.Activate,
                _ => FirmwareAction.Full,
            };

            if (skipUpdate)
            {
                e.Info($"Already on {target}: skipping upgrade and pre/post-update commands");
                if (e.StagedFirmware.Length > 0) SetStaged(e, null); // nothing left to activate
            }
            if (action == FirmwareAction.Stage && isStaged)
            {
                e.Finish(SwitchStatus.Success, $"{firmware} is already staged (since {e.StagedAt:g}); activate it with an Activate run");
                return;
            }
            if (mode == UpgradeMode.ActivateStaged && action == FirmwareAction.Full)
                e.Info(!profile.CanStage ? $"{profile.Name} can't stage firmware: doing a full update"
                    : e.StagedFirmware.Length > 0 ? $"Staged firmware {e.StagedFirmware} differs from {firmware}: doing a full update"
                    : "Nothing staged: doing a full update");
            if (action is FirmwareAction.Full or FirmwareAction.Stage)
            {
                if (firmware.Length == 0) throw new StepFailed("No firmware file configured");
                if (IntegratedTftp && !tftp!.FileExists(firmware))
                    throw new StepFailed($"Firmware file '{firmware}' not found in the TFTP folder {tftp.RootFolder}");
            }

            // --- Backup ---
            if (settings.DoBackup)
            {
                e.EnterStage(Stage.BackingUpConfiguration);
                var bad = await RunListAsync(s, profile.BackupCommands, profile, vars, cmdTimeout, ct);
                if (bad is not null) throw new StepFailed($"Backup failed: {bad}");
                var (w, received) = await CheckBackupReceivedAsync(e, expectation, vars["backupfile"], ct);
                if (w is not null) warnings.Add(w);
                if (received?.SavedPath is { } saved) ArchiveConfig(e, profile, saved);
            }

            // --- LLDP neighbor, ARP and MAC tables ---
            if (settings.DoTables)
            {
                if (profile.CanCollectTables)
                {
                    e.EnterStage(Stage.CollectingTables);
                    if (await CollectTablesAsync(s, e, profile, cmdTimeout, ct) is { } w) warnings.Add(w);
                }
                else warnings.Add($"Tables not collected: {profile.Name} has no table commands (Switch types → Tables)");
            }

            // --- Pre-update commands (with staging: in the activate run, right before the reboot) ---
            if (settings.DoPreCommands && !skipUpdate && action != FirmwareAction.Stage && HasCommands(profile.PreUpdateCommands))
            {
                e.EnterStage(Stage.RunningPreCommands);
                var bad = await RunListAsync(s, profile.PreUpdateCommands, profile, vars, cmdTimeout, ct);
                if (bad is not null)
                {
                    if (settings.AbortOnPreCommandError) throw new StepFailed($"Pre-update command failed: {bad}");
                    warnings.Add($"Pre-update command error: {bad}");
                }
            }

            // --- Firmware ---
            string doneText = skipUpdate ? $"Already on {target}, update skipped" : "Completed";
            if (action == FirmwareAction.Stage)
            {
                await StageAsync(s, e, profile, vars, ct);
                SetStaged(e, firmware);
                doneText = $"Staged {firmware}; it becomes active at the next reboot (Activate run)";
            }
            else if (action is FirmwareAction.Full or FirmwareAction.Activate)
            {
                s = action == FirmwareAction.Full
                    ? await RebootIntoNewFirmwareAsync(s, e, profile, Commands(profile.UpgradeCommands, vars).ToList(), downloads: true, vars, cmdTimeout, ct)
                    : await RebootIntoNewFirmwareAsync(s, e, profile, Commands(profile.ActivateCommands, vars).ToList(), downloads: false, vars, cmdTimeout, ct);
                if (e.StagedFirmware.Length > 0) SetStaged(e, null);

                e.EnterStage(Stage.VerifyingVersion);
                var after = await ReadVersionAsync(s, profile, cmdTimeout, ct);
                e.VersionAfter = after;
                e.Info($"Version after update: {(after.Length > 0 ? after : "(not found)")}");
                doneText = $"Updated {before} → {after}" + (action == FirmwareAction.Activate ? " (staged image activated)" : "");

                if (target.Length > 0 && !after.Contains(target, StringComparison.OrdinalIgnoreCase))
                    throw new StepFailed($"Version after reboot is '{after}', expected '{target}'");
                if (target.Length == 0 && after == before)
                    warnings.Add("Version unchanged after update");
            }
            else if (skipUpdate)
            {
                e.VersionAfter = before;
            }

            // --- Post-update commands ---
            if (settings.DoPostCommands && !skipUpdate && action != FirmwareAction.Stage && HasCommands(profile.PostUpdateCommands))
            {
                e.EnterStage(Stage.RunningPostCommands);
                var bad = await RunListAsync(s, profile.PostUpdateCommands, profile, vars, cmdTimeout, ct);
                if (bad is not null) warnings.Add($"Post-update command error: {bad}");
            }

            if (warnings.Count > 0) e.Finish(SwitchStatus.Warning, string.Join("; ", warnings));
            else e.Finish(SwitchStatus.Success, doneText);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            e.Finish(SwitchStatus.Cancelled, $"Aborted by user during {e.Stage.Text()}");
        }
        catch (Exception ex)
        {
            e.Finish(SwitchStatus.Failed, ex is StepFailed or LoginFailedException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            s?.Dispose();
            expectation?.Dispose();
            e.FinishedAt = DateTime.Now;
            SaveLog(e, name);
        }
    }

    private static string CannotStage(TypeProfile p) =>
        $"Not updated: {p.Name} has no stage/activate commands, so it can't stage firmware. It gets a full update in the Activate run.";

    // ---------------- script ("Run script on selected") ----------------

    /// <summary>
    /// Starting → Fetching Switch Information (type check, hostname) → Running Script [→ Waiting for Reboot].
    /// The connection closing during the last command (e.g. "execute reboot") counts as success.
    /// Any command reporting an error stops the script for that switch.
    /// </summary>
    public async Task RunScriptAsync(SwitchEntry e, ScriptJob job, CancellationToken ct)
    {
        var profile = e.AutoDetect ? null : settings.Profile(e.Type);
        string name = e.Name;
        var vars = BaseVars(e);

        e.StartedAt = DateTime.Now;
        e.FinishedAt = null;
        e.Status = SwitchStatus.Running;
        e.EnterStage(Stage.Starting);

        var cmdTimeout = TimeSpan.FromSeconds(Math.Max(10, settings.CommandTimeoutSeconds));
        SshSession? s = null;
        try
        {
            if (vars["tftp"].Length == 0 && IntegratedTftp)
                vars["tftp"] = LocalAddressToward(await ResolveAsync(e.Host, ct)) ?? "";

            (s, profile, var identifyOutput) = await ConnectAndIdentifyAsync(e, profile, vars, cmdTimeout, ct);
            if (LearnHostname(e, s, identifyOutput, profile, vars) is not null)
                name = e.Name;
            vars["backupfile"] = Expand(profile.BackupFileName, vars);
            await ReadSwitchVariablesAsync(s, e, profile, vars, cmdTimeout, ct);

            e.EnterStage(Stage.RunningScript);
            var cmds = Commands(job.Commands, vars).ToList();
            DateTime? closedAt = null;
            for (int i = 0; i < cmds.Count; i++)
            {
                var cmd = cmds[i];
                int start = s.Send(cmd);
                var r = await s.WaitAsync(start, cmdTimeout, probeWhenSilent: true, ct);
                if (r == WaitResult.Timeout && !await SshSession.TcpProbeAsync(e.Host, e.Port, ct))
                    r = WaitResult.Disconnected; // went quiet and stopped answering: rebooting
                if (r == WaitResult.Timeout)
                    throw new StepFailed($"Timed out after {SshSession.FormatSpan(cmdTimeout)} waiting for '{cmd}' (Settings → Command timeout)");
                if (r == WaitResult.Disconnected)
                {
                    if (i < cmds.Count - 1)
                        throw new StepFailed($"Connection closed after '{cmd}'; {cmds.Count - 1 - i} command(s) not run");
                    e.Info($"Connection closed after '{cmd}' (switch is rebooting)");
                    closedAt = DateTime.Now;
                    break;
                }
                var err = FindError(s.TextFrom(start), profile);
                if (err is not null) throw new StepFailed($"'{cmd}': {err}");
            }

            string done = closedAt is null ? "Script completed" : "Script completed; switch is rebooting";
            if (closedAt is not null && job.WaitForReboot)
            {
                s.Dispose();
                s = null;
                e.EnterStage(Stage.WaitingForReboot);
                s = await WaitUntilBackAsync(e, profile, vars, cmdTimeout, ct);
                var down = DateTime.Now - closedAt.Value;
                done = $"Rebooted, back online after {down.ToString(down.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss")}";
            }
            else if (job.WaitForReboot)
            {
                done = "Script completed (the switch did not disconnect)";
            }
            e.Finish(SwitchStatus.Success, done);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            e.Finish(SwitchStatus.Cancelled, $"Aborted by user during {e.Stage.Text()}");
        }
        catch (Exception ex)
        {
            e.Finish(SwitchStatus.Failed, ex is StepFailed or LoginFailedException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            s?.Dispose();
            e.FinishedAt = DateTime.Now;
            SaveLog(e, name);
        }
    }

    /// <summary>Placeholders known before connecting; {type} and {firmware} are filled in once the type is known.</summary>
    private Dictionary<string, string> BaseVars(SwitchEntry e)
    {
        var now = DateTime.Now;
        return new Dictionary<string, string>
        {
            ["tftp"] = settings.TftpServer.Trim(),
            ["name"] = SafeFileName(e.Name),
            ["hostname"] = SafeFileName(e.Hostname.Length > 0 ? e.Hostname : e.Name),
            ["host"] = e.Host,
            ["date"] = now.ToString("yyyyMMdd"),
            ["time"] = now.ToString("HHmmss"),
            ["type"] = "",
            ["firmware"] = "",
            ["backupfile"] = "",
        };
    }

    /// <summary>Marks a switch placeholder that could not be read; a command using it fails instead of running.</summary>
    private const string Unread = "\u0000unread:";

    /// <summary>Runs the type's "placeholders read from the switch" (e.g. which image slot is inactive).</summary>
    private static async Task ReadSwitchVariablesAsync(SshSession s, SwitchEntry e, TypeProfile profile,
        Dictionary<string, string> vars, TimeSpan timeout, CancellationToken ct)
    {
        List<TypeProfile.SwitchVariable> list;
        try { list = profile.ParseSwitchVariables(); }
        catch (FormatException ex) { throw new StepFailed(ex.Message); }
        var outputs = new Dictionary<string, string>();
        foreach (var v in list)
        {
            var cmd = Expand(v.Command, vars);
            if (!outputs.TryGetValue(cmd, out var output)) outputs[cmd] = output = await s.RunAsync(cmd, timeout, ct);
            var m = Regex.Match(output, v.Pattern);
            if (m.Success)
            {
                vars[v.Name] = (m.Groups.Count > 1 ? m.Groups[1].Value : m.Value).Trim();
                e.Info($"{{{v.Name}}} = {vars[v.Name]}");
            }
            else
            {
                vars[v.Name] = Unread + v.Name;
                e.Info($"Could not read {{{v.Name}}}: '{cmd}' output did not match its regex");
            }
        }
    }

    private static void SetTypeVars(SwitchEntry e, TypeProfile profile, Dictionary<string, string> vars)
    {
        vars["type"] = profile.Key;
        vars["firmware"] = (e.Firmware ?? profile.FirmwareFile).Trim();
    }

    /// <summary>Remembers (or with null, forgets) firmware staged on the switch, in memory and in settings.db.</summary>
    private static void SetStaged(SwitchEntry e, string? firmware)
    {
        e.StagedFirmware = firmware ?? "";
        e.StagedAt = firmware is null ? null : DateTime.Now;
        try
        {
            new SettingsStore(AppSettings.DatabasePath).SetStaged(e.HostKey, firmware, DateTime.Now);
        }
        catch (Exception ex)
        {
            e.Info($"Could not save the staged-firmware record: {ex.Message}");
        }
    }

    // ---------------- TFTP tracking ----------------

    private static void OnTransferProgress(SwitchEntry e, TransferInfo t)
    {
        if (t.Direction != TransferDirection.Download) return;
        if (t.Bytes != e.TransferBytes) e.LastTransferActivityUtc = DateTime.UtcNow;
        e.TransferBytes = t.Bytes;
        e.TransferTotal = t.Total;
        e.Progress = t.Percent;
    }

    private static void OnTransferFinished(SwitchEntry e, TransferInfo t)
    {
        if (t.Direction == TransferDirection.Download)
        {
            OnTransferProgress(e, t);
            if (t.State == TransferState.Completed)
            {
                e.Info($"TFTP: firmware download complete ({t.Bytes:N0} bytes)");
                if (e.Stage == Stage.DownloadingFile) e.EnterStage(Stage.ValidatingFile);
            }
            else e.Info($"TFTP: firmware download failed: {t.Error}");
        }
        else
        {
            e.Info(t.State == TransferState.Completed
                ? $"TFTP: backup received, {t.Bytes:N0} bytes → {t.SavedPath}"
                : $"TFTP: backup upload failed: {t.Error}");
        }
    }

    /// <summary>With the built-in TFTP server, confirm the backup file actually arrived. Returns a warning or the transfer.</summary>
    private static async Task<(string? Warning, TransferInfo? Received)> CheckBackupReceivedAsync(SwitchEntry e, TftpExpectation? exp, string file, CancellationToken ct)
    {
        if (exp is null) return (null, null);
        for (int i = 0; i < 20; i++)
        {
            var t = exp.Completed.FirstOrDefault(t => t.Direction == TransferDirection.Upload &&
                                                      string.Equals(TftpExpectation.Normalize(t.File), file, StringComparison.OrdinalIgnoreCase));
            if (t is not null) return (null, t);
            await Task.Delay(250, ct);
        }
        return ("Backup command succeeded but the built-in TFTP server did not receive the file", null);
    }

    /// <summary>Stores the received backup in the config archive and compares it with the switch's previous one.</summary>
    private void ArchiveConfig(SwitchEntry e, TypeProfile profile, string path)
    {
        if (archive?.TryAddFile(e, profile.Key, profile.ConfigIgnorePattern, path) is not { } stored) return;
        var v = stored.Version;
        e.ConfigVersionId = v.Id;
        e.TemplateResult = templates?.TryCheck(e, profile, stored.Content) ?? "";
        if (stored.Previous is not { } prev)
        {
            e.ConfigChange = "first backup";
            e.Info("Config archive: first backup of this switch");
        }
        else if (v.Added + v.Removed == 0)
        {
            e.ConfigChange = "unchanged";
            e.Info($"Config archive: unchanged since {prev.ReceivedAt:g}");
        }
        else
        {
            e.ConfigChange = $"+{v.Added} −{v.Removed}";
            e.Info($"Config archive: {v.Added} line(s) added, {v.Removed} removed since {prev.ReceivedAt:g} (Configs tab)");
        }
    }

    private static async Task<IReadOnlyCollection<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip)) return [ip];
        try
        {
            return (await Dns.GetHostAddressesAsync(host, ct)).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();
        }
        catch (SocketException)
        {
            return [];
        }
    }

    /// <summary>This machine's IPv4 address on the route to the switch (no packets are sent).</summary>
    private static string? LocalAddressToward(IReadOnlyCollection<IPAddress> addresses)
    {
        var target = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        if (target is null) return null;
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(target, 69);
            return (s.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch (SocketException)
        {
            return null;
        }
    }

    // ---------------- steps ----------------

    private TimeSpan ConnectTimeout => TimeSpan.FromSeconds(Math.Clamp(settings.SshConnectTimeoutSeconds, 5, 600));

    private async Task<SshSession> ConnectWithRetryAsync(SwitchEntry e, TypeProfile profile, CancellationToken ct)
    {
        int attempts = Math.Clamp(settings.ConnectAttempts, 1, 20);
        for (int i = 1; ; i++)
        {
            try
            {
                return await SshSession.OpenAsync(e, profile, ConnectTimeout, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not LoginFailedException)
            {
                if (i >= attempts)
                    throw new StepFailed($"Could not connect after {attempts} attempt(s): {ex.Message}" +
                                         (ex is TimeoutException or Renci.SshNet.Common.SshOperationTimeoutException ? " (Settings → SSH connect timeout / Connect attempts)" : ""));
                e.Info($"Connect attempt {i} of {attempts} failed: {ex.Message}; retrying in 15s");
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
            }
        }
    }

    private static async Task RunInitAsync(SshSession s, TypeProfile profile, Dictionary<string, string> vars, TimeSpan timeout, CancellationToken ct)
    {
        foreach (var cmd in Commands(profile.SessionInitCommands, vars))
            await s.RunAsync(cmd, timeout, ct);
    }

    /// <summary>
    /// Logs in and establishes the type: checks the listed type, or for "auto" entries detects it.
    /// Returns the session (session init commands already run), the type and the identify command's output.
    /// </summary>
    private async Task<(SshSession Session, TypeProfile Profile, string? IdentifyOutput)> ConnectAndIdentifyAsync(
        SwitchEntry e, TypeProfile? profile, Dictionary<string, string> vars, TimeSpan timeout, CancellationToken ct)
    {
        if (profile is null && !e.AutoDetect)
            throw new StepFailed($"Switch type '{e.Type}' no longer exists (Switch types tab); apply the list again");
        if (profile is null)
        {
            var (ds, dp, dout) = await DetectAsync(e, vars, timeout, ct);
            try { await EnsureNewPasswordAsync(ds, e, dp, vars, timeout, ct); }
            catch { ds.Dispose(); throw; }
            return (ds, dp, dout);
        }

        SetTypeVars(e, profile, vars);
        var s = await ConnectWithRetryAsync(e, profile, ct);
        try
        {
            await RunInitAsync(s, profile, vars, timeout, ct);
            e.EnterStage(Stage.FetchingSwitchInformation);
            var output = await VerifyTypeAsync(s, e, profile, timeout, ct);
            await EnsureNewPasswordAsync(s, e, profile, vars, timeout, ct);
            return (s, profile, output);
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    /// <summary>
    /// With a new password set for the type, makes sure the switch ends up with it: if it asked for a new password at
    /// login, the after-change commands run (e.g. save the configuration); if it still accepted the old password, the
    /// change-password commands run, then a second login with the new password must succeed.
    /// </summary>
    private async Task EnsureNewPasswordAsync(SshSession s, SwitchEntry e, TypeProfile profile, Dictionary<string, string> vars,
        TimeSpan timeout, CancellationToken ct)
    {
        var newPw = profile.NewPassword;
        if (newPw.Length == 0 || newPw == profile.Password || (s.UsedNewPassword && !s.PasswordChanged)) return;

        var pv = new Dictionary<string, string>(vars) { ["username"] = profile.Username, ["newpassword"] = newPw };
        string Mask(string text) =>
            profile.Password.Length > 0 ? text.Replace(newPw, "********").Replace(profile.Password, "********") : text.Replace(newPw, "********");
        async Task RunHiddenAsync(string commands, string what)
        {
            using (s.HideInTranscript(newPw))
            {
                foreach (var cmd in Commands(commands, pv))
                {
                    var output = await s.RunAsync(cmd, timeout, ct);
                    if (FindError(output, profile) is { } err)
                        throw new StepFailed($"{what} failed at '{Mask(cmd)}': {Mask(err)}");
                }
            }
        }

        if (s.PasswordChanged)
        {
            if (HasCommands(profile.AfterPasswordChangeCommands))
            {
                e.Info("Running the after-password-change commands");
                await RunHiddenAsync(profile.AfterPasswordChangeCommands, "After the password change, a command");
            }
            return;
        }

        // Logged in with the old password: change it.
        if (!HasCommands(profile.ChangePasswordCommands))
            throw new StepFailed($"The switch still accepts the old password, and {profile.Name} has no password-change commands " +
                                 "(Switch types → Commands). Add them, or forget the new password.");
        e.Info($"The switch still has the old password; changing the password of '{profile.Username}' to the new password");
        await RunHiddenAsync(profile.ChangePasswordCommands, "Changing the password");
        if (HasCommands(profile.AfterPasswordChangeCommands))
            await RunHiddenAsync(profile.AfterPasswordChangeCommands, "After the password change, a command");

        // Check it with a second login (this session stays open, so nothing is lost if the change didn't work).
        e.Info("Checking the new password with a second login");
        try
        {
            using var check = await SshSession.OpenWithNewPasswordAsync(e, profile, ConnectTimeout, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepFailed($"After changing the password, logging in with the new password failed ({ex.Message}). " +
                                 "The switch probably still has the old password: check the password-change commands on one switch.");
        }
        e.Info("The new password works on this switch");
    }

    /// <summary>
    /// "auto" entries: logs in with each set of credentials in use and runs the types' identify commands
    /// (in the order of the Switch types tab) until one matches.
    /// </summary>
    private async Task<(SshSession, TypeProfile, string?)> DetectAsync(SwitchEntry e, Dictionary<string, string> vars,
        TimeSpan timeout, CancellationToken ct)
    {
        var candidates = settings.Types.Where(t => t.CanIdentify).ToList();
        var noPassword = candidates.Where(t => t.Password.Length == 0).Select(t => t.Name).ToList();
        candidates = candidates.Where(t => t.Password.Length > 0).ToList();
        if (candidates.Count == 0)
            throw new StepFailed("Can't detect the type: no switch type has both an identify command/regex and a password");

        var tried = new List<string>();
        var unreachablePorts = new HashSet<int>();
        StepFailed? connectError = null;
        bool reachedAny = false;
        foreach (var group in candidates.GroupBy(t => (t.Username, t.Password, Port: e.PortFromList ? e.Port : t.Port)))
        {
            var names = string.Join(", ", group.Select(t => t.Name));
            if (unreachablePorts.Contains(group.Key.Port)) continue;
            e.Port = group.Key.Port;
            e.Info($"Detecting type: trying {names}");
            SshSession s;
            try
            {
                s = await ConnectWithRetryAsync(e, group.First(), ct);
            }
            catch (PasswordChangeException ex)
            {
                throw new StepFailed($"{ex.Message} (while detecting the type with {names}'s login)");
            }
            catch (LoginFailedException ex)
            {
                reachedAny = true;
                e.Info($"{ex.Message}; not {names}");
                tried.Add($"{names} (login failed)");
                continue;
            }
            catch (StepFailed ex)
            {
                // Not reachable on this port: skip the other types that use it too.
                unreachablePorts.Add(group.Key.Port);
                connectError ??= ex;
                tried.Add($"{names} (port {group.Key.Port}: {ex.Message})");
                continue;
            }
            reachedAny = true;

            try
            {
                e.EnterStage(Stage.FetchingSwitchInformation);
                var outputs = new Dictionary<string, string>();
                foreach (var t in group)
                {
                    var cmd = t.IdentifyCommand.Trim();
                    if (!outputs.TryGetValue(cmd, out var output))
                        outputs[cmd] = output = await s.RunAsync(cmd, timeout, ct);
                    var m = Regex.Match(output, t.IdentifyPattern);
                    if (!m.Success) continue;

                    e.Type = t.Key;
                    e.Model = m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
                    e.Info($"Detected type: {t.Name} ({e.Model})");
                    s.UseProfile(t);
                    SetTypeVars(e, t, vars);
                    await RunInitAsync(s, t, vars, timeout, ct);
                    return (s, t, output);
                }
                tried.Add($"{names} (identify output did not match)");
                s.Dispose();
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }
        if (!reachedAny && connectError is not null && unreachablePorts.Count == 1) throw connectError;
        throw new StepFailed("Could not detect the switch type. Tried: " + string.Join("; ", tried) +
                             (noPassword.Count > 0 ? $". No password for: {string.Join(", ", noPassword)}" : ""));
    }

    /// <summary>Returns the identify command's output.</summary>
    private async Task<string?> VerifyTypeAsync(SshSession s, SwitchEntry e, TypeProfile profile, TimeSpan timeout, CancellationToken ct)
    {
        if (!profile.CanIdentify) return null;

        var output = await s.RunAsync(profile.IdentifyCommand, timeout, ct);
        var m = Regex.Match(output, profile.IdentifyPattern);
        if (m.Success)
        {
            e.Model = m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
            e.Info($"Type check OK ({e.Model})");
            return output;
        }

        // Tell the user what it looks like instead, if we can (runs the other types' identify commands).
        string? looksLike = null;
        var outputs = new Dictionary<string, string> { [profile.IdentifyCommand.Trim()] = output };
        foreach (var other in settings.Types.Where(t => t != profile && t.CanIdentify))
        {
            try
            {
                var cmd = other.IdentifyCommand.Trim();
                if (!outputs.TryGetValue(cmd, out var o)) outputs[cmd] = o = await s.RunAsync(cmd, timeout, ct);
                if (Regex.IsMatch(o, other.IdentifyPattern)) { looksLike = other.Name; break; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                break; // best effort only
            }
        }

        // Still record which device answered, so the wrong list entry is easy to identify.
        var promptHost = s.PromptHostname;
        if (promptHost.Length > 0)
        {
            e.Info($"Hostname (from prompt): {promptHost}");
            if (e.Hostname.Length == 0) e.Hostname = promptHost;
        }
        var who = promptHost.Length > 0 ? $" ({promptHost})" : "";
        throw new StepFailed(looksLike is not null
            ? $"Expected {profile.Name} but the switch{who} looks like a {looksLike} (or list it as 'auto')"
            : $"Expected {profile.Name} but '{profile.IdentifyCommand}' output did not match{who}");
    }

    /// <summary>Reads the hostname on every connection; updates the entry's name (unless the list gave one) and the vars.</summary>
    private static string? LearnHostname(SwitchEntry e, SshSession s, string? identifyOutput, TypeProfile profile, Dictionary<string, string> vars)
    {
        var hostname = ReadHostname(identifyOutput, profile, s);
        if (hostname.Length == 0)
        {
            e.Info("Could not determine the hostname");
            return null;
        }
        e.Info(e.Hostname.Length > 0 && e.Hostname != hostname ? $"Hostname: {hostname} (was {e.Hostname})" : $"Hostname: {hostname}");
        e.Hostname = hostname;
        if (!e.NameFromList) e.Name = hostname;
        vars["name"] = SafeFileName(e.Name);
        vars["hostname"] = SafeFileName(hostname);
        return hostname;
    }

    private static string ReadHostname(string? identifyOutput, TypeProfile profile, SshSession s)
    {
        if (identifyOutput is not null && !string.IsNullOrWhiteSpace(profile.HostnamePattern))
        {
            var m = Regex.Match(identifyOutput, profile.HostnamePattern);
            if (m.Success) return (m.Groups.Count > 1 ? m.Groups[1].Value : m.Value).Trim();
        }
        return s.PromptHostname;
    }

    private static async Task<string> ReadVersionAsync(SshSession s, TypeProfile profile, TimeSpan timeout,
        CancellationToken ct, string? cachedOutput = null)
    {
        if (string.IsNullOrWhiteSpace(profile.VersionCommand)) return "";
        var output = cachedOutput ?? await s.RunAsync(profile.VersionCommand, timeout, ct);
        if (string.IsNullOrWhiteSpace(profile.VersionPattern)) return "";
        var m = Regex.Match(output, profile.VersionPattern);
        if (!m.Success) return "";
        return (m.Groups.Count > 1 ? m.Groups[1].Value : m.Value).Trim();
    }

    /// <summary>
    /// Runs the type's table commands (ifIndex, LLDP, ARP, MAC), parses them into net-loom's records and stores them.
    /// A command or regex that fails only costs its table; returns a warning then (null when all went well).
    /// </summary>
    private async Task<string?> CollectTablesAsync(SshSession s, SwitchEntry e, TypeProfile p, TimeSpan timeout, CancellationToken ct)
    {
        var observed = DateTimeOffset.UtcNow;
        var raw = new List<NeighborTables.RawOutput>();
        var problems = new List<string>();

        // "a || b": run a; if the switch rejects it (error regex), run b instead (e.g. a command renamed between firmware versions).
        async Task<string?> RunAsync(string table, string command, string pattern)
        {
            if (command.Trim().Length == 0 || pattern.Trim().Length == 0) return null;
            var choices = command.Split("||", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < choices.Length; i++)
            {
                try
                {
                    var output = await s.RunAsync(choices[i], timeout, ct);
                    raw.Add(new NeighborTables.RawOutput(table, choices[i], output));
                    if (i < choices.Length - 1 && FindError(output, p) is { } err)
                    {
                        e.Info($"Tables: '{choices[i]}' was rejected ({err}); trying '{choices[i + 1]}'");
                        continue;
                    }
                    return output;
                }
                catch (TimeoutException ex)
                {
                    problems.Add($"{table}: {ex.Message}");
                    return null;
                }
            }
            return null;
        }
        List<T> Parse<T>(string table, string? output, Func<string, List<T>> parse)
        {
            if (output is null) return [];
            try
            {
                var rows = parse(output);
                // No rows: an error message from the switch (unknown command …), or just an empty table.
                if (rows.Count == 0 && FindError(output, p) is { } err) problems.Add($"{table}: {err}");
                return rows;
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
            {
                problems.Add($"{table} regex: {ex.Message}");
                return [];
            }
        }

        var ifOut = await RunAsync("ifindex", p.IfIndexCommand, p.IfIndexPattern);
        var ifIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (port, idx) in Parse("ifIndex", ifOut, o => TableParser.ParseIfIndexes(o, p.IfIndexPattern).ToList()))
            ifIndexes.TryAdd(port, idx);
        var lldp = Parse("LLDP", await RunAsync("lldp", p.LldpCommand, p.LldpPattern),
            o => TableParser.ParseLldp(o, p.LldpPattern, p.LldpSeparator, ifIndexes, observed));
        var arp = Parse("ARP", await RunAsync("arp", p.ArpCommand, p.ArpPattern), o => TableParser.ParseArp(o, p.ArpPattern, ifIndexes, observed));
        var mac = Parse("MAC table", await RunAsync("mac", p.MacTableCommand, p.MacTablePattern),
            o => TableParser.ParseMacTable(o, p.MacTablePattern, ifIndexes));

        e.Info($"Tables: {lldp.Count} LLDP neighbor(s), {arp.Count} ARP entr{(arp.Count == 1 ? "y" : "ies")}, {mac.Count} MAC table entr{(mac.Count == 1 ? "y" : "ies")}" +
               (ifOut is not null ? $", {ifIndexes.Count} port ifIndex(es)" : ""));
        foreach (var pr in problems) e.Info($"Tables: {pr}");
        try
        {
            tables?.Save(new NeighborTables.Snapshot(0, e.HostKey, e.Name, e.Hostname, e.HostText, p.Key, e.Model, DateTime.UtcNow,
                string.Join("; ", problems), [.. lldp, .. TableParser.MacConnections(mac, observed)], arp, mac, ifIndexes, raw));
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            problems.Add($"could not store them: {ex.Message}");
        }
        return problems.Count > 0 ? "Tables: " + string.Join("; ", problems) : null;
    }

    /// <summary>Runs each command; returns a description of the first error, or null if all were fine.</summary>
    private static async Task<string?> RunListAsync(SshSession s, string commands, TypeProfile profile,
        Dictionary<string, string> vars, TimeSpan timeout, CancellationToken ct)
    {
        foreach (var cmd in Commands(commands, vars))
        {
            var output = await s.RunAsync(cmd, timeout, ct);
            var err = FindError(output, profile);
            if (err is not null) return $"'{cmd}': {err}";
        }
        return null;
    }

    /// <summary>
    /// With the built-in TFTP server, time during which the download is moving data doesn't count against the
    /// timeout, so a slow site only fails if the transfer actually stalls. Call <see cref="IsBusy"/> as a wait's busy check.
    /// </summary>
    private sealed class TransferClock(SwitchEntry e)
    {
        private DateTime _lastCheck = DateTime.UtcNow;
        public TimeSpan Paused { get; private set; }

        public bool IsBusy()
        {
            var now = DateTime.UtcNow;
            bool active = e.TransferActive;
            if (active) Paused += now - _lastCheck;
            _lastCheck = now;
            return active;
        }

        public void Restart()
        {
            Paused = TimeSpan.Zero;
            _lastCheck = DateTime.UtcNow;
        }
    }

    private TimeSpan UpgradeTimeout => TimeSpan.FromMinutes(Math.Max(1, settings.UpgradeTimeoutMinutes));

    /// <summary>Staged deployment, step 1: runs the stage commands (download + install, no reboot).</summary>
    private async Task StageAsync(SshSession s, SwitchEntry e, TypeProfile profile, Dictionary<string, string> vars, CancellationToken ct)
    {
        var cmds = Commands(profile.StageCommands, vars).ToList();
        if (cmds.Count == 0) throw new StepFailed("No stage commands configured");

        e.EnterStage(Stage.DownloadingFile, vars["firmware"]);
        e.Progress = IntegratedTftp ? 0 : null;
        var clock = new TransferClock(e);
        foreach (var cmd in cmds)
        {
            var output = await s.RunAsync(cmd, UpgradeTimeout, ct, IntegratedTftp ? clock.IsBusy : null, UpgradeTimeoutSetting);
            var err = FindError(output, profile);
            if (err is not null) throw new StepFailed($"Staging failed at '{cmd}': {err}");
        }
        e.Progress = null;
        e.Info($"Firmware {vars["firmware"]} staged; the switch keeps running {e.VersionBefore} until it reboots");
    }

    /// <summary>
    /// Runs the upgrade commands (<paramref name="downloads"/>: they fetch the image) or the activate commands
    /// (the image is already staged). The last command must make the switch reboot. Returns the session after the reboot.
    /// </summary>
    private async Task<SshSession> RebootIntoNewFirmwareAsync(SshSession s, SwitchEntry e, TypeProfile profile, List<string> cmds,
        bool downloads, Dictionary<string, string> vars, TimeSpan cmdTimeout, CancellationToken ct)
    {
        if (cmds.Count == 0) throw new StepFailed(downloads ? "No upgrade commands configured" : "No activate commands configured");

        var upgradeTimeout = UpgradeTimeout;
        var clock = new TransferClock(e);
        Func<bool>? busy = downloads && IntegratedTftp ? clock.IsBusy : null;
        if (downloads)
        {
            e.EnterStage(Stage.DownloadingFile, vars["firmware"]);
            e.Progress = IntegratedTftp ? 0 : null;
        }
        else
        {
            e.EnterStage(Stage.RebootingForUpdate, $"Activating staged {vars["firmware"]}");
        }

        // All but the last command (e.g. CBS "boot system tftp://..." downloads and writes the image).
        foreach (var cmd in cmds.Take(cmds.Count - 1))
        {
            var output = downloads
                ? await s.RunAsync(cmd, upgradeTimeout, ct, busy, UpgradeTimeoutSetting)
                : await s.RunAsync(cmd, cmdTimeout, ct);
            var err = FindError(output, profile);
            if (err is not null) throw new StepFailed($"{(downloads ? "Upgrade" : "Activation")} failed at '{cmd}': {err}");
        }

        // The last command makes the switch reboot (FortiSwitch: the download itself; CBS: "reload").
        var last = cmds[^1];
        if (downloads && cmds.Count > 1)
        {
            if (e.Stage == Stage.DownloadingFile) e.EnterStage(Stage.ValidatingFile); // image is already written
            e.EnterStage(Stage.RebootingForUpdate);
        }
        var deadline = DateTime.UtcNow + upgradeTimeout;
        clock.Restart();
        var notRebooted = $"Switch did not reboot within {SshSession.FormatSpan(upgradeTimeout)} of '{last}'" +
                          (busy is not null ? " (not counting time the download was progressing)" : "") + $" (Settings → {UpgradeTimeoutSetting})";
        int start = s.Send(last);
        while (true)
        {
            var remaining = deadline + clock.Paused - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new StepFailed(notRebooted);
            var r = await s.WaitAsync(start, remaining, probeWhenSilent: true, ct, busy);
            if (r == WaitResult.Disconnected) break;
            if (r == WaitResult.Timeout) throw new StepFailed(notRebooted);

            // Prompt came back: either an error or the switch is about to reboot by itself.
            var err = FindError(s.TextFrom(start), profile);
            if (err is not null) throw new StepFailed($"{(downloads ? "Upgrade" : "Activation")} failed at '{last}': {err}");
            e.Info("Prompt returned without error; waiting for the switch to go down");
            start = s.Length;
        }

        s.Dispose();
        if (e.Stage != Stage.RebootingForUpdate) e.EnterStage(Stage.RebootingForUpdate);
        return await WaitUntilBackAsync(e, profile, vars, cmdTimeout, ct);
    }

    /// <summary>After a reboot: waits, then polls until SSH login works again. Returns the new session.</summary>
    private async Task<SshSession> WaitUntilBackAsync(SwitchEntry e, TypeProfile profile,
        Dictionary<string, string> vars, TimeSpan cmdTimeout, CancellationToken ct)
    {
        var initialWait = TimeSpan.FromSeconds(Math.Max(0, settings.RebootInitialWaitSeconds));
        e.Info($"Waiting {initialWait.TotalSeconds:0}s before polling");
        await Task.Delay(initialWait, ct);

        var rebootDeadline = DateTime.UtcNow + TimeSpan.FromMinutes(Math.Max(1, settings.RebootTimeoutMinutes));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await SshSession.TcpProbeAsync(e.Host, e.Port, ct))
            {
                try
                {
                    var ns = await SshSession.OpenAsync(e, profile, ConnectTimeout, ct);
                    e.Info("Switch is back online");
                    await RunInitAsync(ns, profile, vars, cmdTimeout, ct);
                    return ns;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    e.Info($"Not ready yet: {ex.Message}");
                }
            }
            if (DateTime.UtcNow >= rebootDeadline)
                throw new StepFailed($"Switch did not come back within {settings.RebootTimeoutMinutes} minutes (Settings → Reboot timeout)");
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
        }
    }

    // ---------------- helpers ----------------

    private static string? FindError(string output, TypeProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.ErrorPattern)) return null;
        var m = Regex.Match(output, profile.ErrorPattern);
        if (!m.Success) return null;
        int ls = output.LastIndexOf('\n', Math.Max(0, m.Index - 1)) + 1;
        int le = output.IndexOf('\n', m.Index);
        return output[ls..(le < 0 ? output.Length : le)].Trim();
    }

    private static bool HasCommands(string text) => Commands(text, new()).Any();

    public static IEnumerable<string> Commands(string text, Dictionary<string, string> vars) =>
        text.Replace("\r", "").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => Expand(l, vars))
            .Select(l => l.Contains(Unread)
                ? throw new StepFailed($"'{l[..l.IndexOf(Unread)]}…' needs {{{Regex.Match(l, Unread + @"(\w+)").Groups[1].Value}}}, which could not be read from the switch (see its log)")
                : l);

    public static string Expand(string template, Dictionary<string, string> vars) =>
        Regex.Replace(template, @"\{(\w+)\}", m => vars.TryGetValue(m.Groups[1].Value.ToLowerInvariant(), out var v) ? v : m.Value);

    /// <summary>Keeps only characters that are safe in file names and accepted by TFTP uploads.</summary>
    private static string SafeFileName(string s) =>
        new(s.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray());

    private void SaveLog(SwitchEntry e, string name)
    {
        try
        {
            Directory.CreateDirectory(runLogFolder);
            File.WriteAllText(Path.Combine(runLogFolder, SafeFileName(name) + ".log"), e.LogText);
        }
        catch (Exception ex)
        {
            e.Info($"Could not save log: {ex.Message}");
        }
    }
}
