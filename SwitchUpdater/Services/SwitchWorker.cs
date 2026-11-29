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
/// </summary>
public sealed class SwitchWorker(AppSettings settings, string runLogFolder, TftpServer? tftp)
{
    private sealed class StepFailed(string message) : Exception(message);

    private bool IntegratedTftp => tftp is { Enabled: true, IsListening: true };

    public async Task RunAsync(SwitchEntry e, CancellationToken ct)
    {
        var profile = settings.Profile(e.Type);
        var warnings = new List<string>();
        var now = DateTime.Now;
        string name = e.Name;
        string hostname = e.Hostname;
        var vars = new Dictionary<string, string>
        {
            ["tftp"] = settings.TftpServer.Trim(),
            ["name"] = SafeFileName(name),
            ["hostname"] = SafeFileName(hostname.Length > 0 ? hostname : name),
            ["host"] = e.Host,
            ["date"] = now.ToString("yyyyMMdd"),
            ["time"] = now.ToString("HHmmss"),
            ["type"] = e.Type == SwitchType.FortiSwitch ? "fortiswitch" : "cbs",
            ["firmware"] = (e.Firmware ?? profile.FirmwareFile).Trim(),
        };
        vars["backupfile"] = Expand(profile.BackupFileName, vars);

        e.StartedAt = DateTime.Now;
        e.FinishedAt = null;
        e.Status = SwitchStatus.Running;
        e.Progress = null;
        e.TransferBytes = 0;
        e.TransferTotal = null;
        e.FirmwareUsed = vars["firmware"];
        e.BackupFile = settings.DoBackup ? vars["backupfile"] : "";
        e.EnterStage(Stage.Starting);

        var cmdTimeout = TimeSpan.FromSeconds(Math.Max(10, settings.CommandTimeoutSeconds));
        SshSession? s = null;
        TftpExpectation? expectation = null;
        try
        {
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
                expectation.AddFile(vars["firmware"]);
                expectation.AddFile(vars["backupfile"]);
                expectation.Progress += t => OnTransferProgress(e, t);
                expectation.Finished += t => OnTransferFinished(e, t);
            }

            s = await ConnectWithRetryAsync(e, profile, ct);
            await RunInitAsync(s, profile, vars, cmdTimeout, ct);

            // --- Fetching Switch Information: type, hostname, version, upgrade decision ---
            e.EnterStage(Stage.FetchingSwitchInformation);
            var identifyOutput = await VerifyTypeAsync(s, e, profile, cmdTimeout, ct);

            if (hostname.Length == 0 && LearnHostname(e, s, identifyOutput, profile, vars) is { } learned)
            {
                hostname = learned;
                name = e.Name;
                if (expectation is not null) expectation.SwitchName = name;
                vars["backupfile"] = Expand(profile.BackupFileName, vars);
                expectation?.AddFile(vars["backupfile"]);
                if (settings.DoBackup) e.BackupFile = vars["backupfile"];
            }

            var before = await ReadVersionAsync(s, profile, cmdTimeout, ct,
                profile.VersionCommand.Trim() == profile.IdentifyCommand.Trim() ? identifyOutput : null);
            e.VersionBefore = before;
            e.Info($"Current version: {(before.Length > 0 ? before : "(not found)")}");

            var target = profile.TargetVersion.Trim();
            bool alreadyOnTarget = target.Length > 0 && before.Contains(target, StringComparison.OrdinalIgnoreCase);
            bool skipUpdate = settings.DoUpgrade && settings.SkipIfOnTargetVersion && alreadyOnTarget;
            bool upgrade = settings.DoUpgrade && !skipUpdate;
            if (skipUpdate) e.Info($"Already on {target}: skipping upgrade and pre/post-update commands");
            if (upgrade)
            {
                if (vars["firmware"].Length == 0) throw new StepFailed("No firmware file configured");
                if (IntegratedTftp && !tftp!.FileExists(vars["firmware"]))
                    throw new StepFailed($"Firmware file '{vars["firmware"]}' not found in the TFTP folder {tftp.RootFolder}");
            }

            // --- Backup ---
            if (settings.DoBackup)
            {
                e.EnterStage(Stage.BackingUpConfiguration);
                var bad = await RunListAsync(s, profile.BackupCommands, profile, vars, cmdTimeout, ct);
                if (bad is not null) throw new StepFailed($"Backup failed: {bad}");
                var w = await CheckBackupReceivedAsync(e, expectation, vars["backupfile"], ct);
                if (w is not null) warnings.Add(w);
            }

            // --- Pre-update commands ---
            if (settings.DoPreCommands && !skipUpdate && HasCommands(profile.PreUpdateCommands))
            {
                e.EnterStage(Stage.RunningPreCommands);
                var bad = await RunListAsync(s, profile.PreUpdateCommands, profile, vars, cmdTimeout, ct);
                if (bad is not null)
                {
                    if (settings.AbortOnPreCommandError) throw new StepFailed($"Pre-update command failed: {bad}");
                    warnings.Add($"Pre-update command error: {bad}");
                }
            }

            // --- Upgrade ---
            string doneText = skipUpdate ? $"Already on {target}, update skipped" : "Completed";
            if (upgrade)
            {
                s = await UpgradeAndRebootAsync(s, e, profile, vars, cmdTimeout, ct);

                e.EnterStage(Stage.VerifyingVersion);
                var after = await ReadVersionAsync(s, profile, cmdTimeout, ct);
                e.VersionAfter = after;
                e.Info($"Version after update: {(after.Length > 0 ? after : "(not found)")}");
                doneText = $"Updated {before} → {after}";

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
            if (settings.DoPostCommands && !skipUpdate && HasCommands(profile.PostUpdateCommands))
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
            e.Finish(SwitchStatus.Failed, ex is StepFailed ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            s?.Dispose();
            expectation?.Dispose();
            e.FinishedAt = DateTime.Now;
            SaveLog(e, name);
        }
    }

    // ---------------- script ("Run script on selected") ----------------

    /// <summary>
    /// Starting → Fetching Switch Information (type check, hostname) → Running Script [→ Waiting for Reboot].
    /// The connection closing during the last command (e.g. "execute reboot") counts as success.
    /// Any command reporting an error stops the script for that switch.
    /// </summary>
    public async Task RunScriptAsync(SwitchEntry e, ScriptJob job, CancellationToken ct)
    {
        var profile = settings.Profile(e.Type);
        string name = e.Name;
        var now = DateTime.Now;
        var vars = new Dictionary<string, string>
        {
            ["tftp"] = settings.TftpServer.Trim(),
            ["name"] = SafeFileName(name),
            ["hostname"] = SafeFileName(e.Hostname.Length > 0 ? e.Hostname : name),
            ["host"] = e.Host,
            ["date"] = now.ToString("yyyyMMdd"),
            ["time"] = now.ToString("HHmmss"),
            ["type"] = e.Type == SwitchType.FortiSwitch ? "fortiswitch" : "cbs",
            ["firmware"] = (e.Firmware ?? profile.FirmwareFile).Trim(),
        };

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

            s = await ConnectWithRetryAsync(e, profile, ct);
            await RunInitAsync(s, profile, vars, cmdTimeout, ct);

            e.EnterStage(Stage.FetchingSwitchInformation);
            var identifyOutput = await VerifyTypeAsync(s, e, profile, cmdTimeout, ct);
            if (e.Hostname.Length == 0 && LearnHostname(e, s, identifyOutput, profile, vars) is not null)
                name = e.Name;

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
            e.Finish(SwitchStatus.Failed, ex is StepFailed ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            s?.Dispose();
            e.FinishedAt = DateTime.Now;
            SaveLog(e, name);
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

    /// <summary>With the built-in TFTP server, confirm the backup file actually arrived.</summary>
    private static async Task<string?> CheckBackupReceivedAsync(SwitchEntry e, TftpExpectation? exp, string file, CancellationToken ct)
    {
        if (exp is null) return null;
        for (int i = 0; i < 20; i++)
        {
            if (exp.Completed.Any(t => t.Direction == TransferDirection.Upload &&
                                       string.Equals(TftpExpectation.Normalize(t.File), file, StringComparison.OrdinalIgnoreCase)))
                return null;
            await Task.Delay(250, ct);
        }
        return "Backup command succeeded but the built-in TFTP server did not receive the file";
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

    /// <summary>Returns the identify command's output.</summary>
    private async Task<string?> VerifyTypeAsync(SshSession s, SwitchEntry e, TypeProfile profile, TimeSpan timeout, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(profile.IdentifyCommand) || string.IsNullOrWhiteSpace(profile.IdentifyPattern))
            return null;

        var output = await s.RunAsync(profile.IdentifyCommand, timeout, ct);
        var m = Regex.Match(output, profile.IdentifyPattern);
        if (m.Success)
        {
            e.Model = m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
            e.Info($"Type check OK ({e.Model})");
            return output;
        }

        // Tell the user what it looks like instead, if we can (runs the other vendor's identify command).
        var other = settings.Profile(e.Type == SwitchType.FortiSwitch ? SwitchType.CiscoCbs : SwitchType.FortiSwitch);
        var otherName = e.Type == SwitchType.FortiSwitch ? "Cisco CBS" : "FortiSwitch";
        bool looksLikeOther = false;
        if (!string.IsNullOrWhiteSpace(other.IdentifyCommand) && !string.IsNullOrWhiteSpace(other.IdentifyPattern))
        {
            try
            {
                looksLikeOther = Regex.IsMatch(await s.RunAsync(other.IdentifyCommand, timeout, ct), other.IdentifyPattern);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // best effort only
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
        throw new StepFailed(looksLikeOther
            ? $"Expected {e.Type.Text()} but the switch{who} looks like a {otherName}"
            : $"Expected {e.Type.Text()} but '{profile.IdentifyCommand}' output did not match{who}");
    }

    /// <summary>Reads the hostname on first connection; updates the entry's name (unless the list gave one) and the vars.</summary>
    private static string? LearnHostname(SwitchEntry e, SshSession s, string? identifyOutput, TypeProfile profile, Dictionary<string, string> vars)
    {
        var hostname = ReadHostname(identifyOutput, profile, s);
        if (hostname.Length == 0)
        {
            e.Info("Could not determine the hostname");
            return null;
        }
        e.Info($"Hostname: {hostname}");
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

    private async Task<SshSession> UpgradeAndRebootAsync(SshSession s, SwitchEntry e, TypeProfile profile,
        Dictionary<string, string> vars, TimeSpan cmdTimeout, CancellationToken ct)
    {
        var cmds = Commands(profile.UpgradeCommands, vars).ToList();
        if (cmds.Count == 0) throw new StepFailed("No upgrade commands configured");

        const string setting = "Firmware download/upgrade timeout";
        var upgradeTimeout = TimeSpan.FromMinutes(Math.Max(1, settings.UpgradeTimeoutMinutes));
        e.EnterStage(Stage.DownloadingFile, vars["firmware"]);
        e.Progress = IntegratedTftp ? 0 : null;

        // With the built-in TFTP server, time spent while the download is moving data doesn't count
        // against the timeout, so a slow site only fails if the transfer actually stalls.
        var paused = TimeSpan.Zero;
        var lastCheck = DateTime.UtcNow;
        Func<bool>? busy = IntegratedTftp ? () =>
        {
            var now = DateTime.UtcNow;
            bool active = e.TransferActive;
            if (active) paused += now - lastCheck;
            lastCheck = now;
            return active;
        } : null;

        // All but the last command (e.g. CBS "boot system tftp://..." downloads and writes the image).
        foreach (var cmd in cmds.Take(cmds.Count - 1))
        {
            var output = await s.RunAsync(cmd, upgradeTimeout, ct, busy, setting);
            var err = FindError(output, profile);
            if (err is not null) throw new StepFailed($"Upgrade failed at '{cmd}': {err}");
        }

        // The last command makes the switch reboot (FortiSwitch: the download itself; CBS: "reload").
        var last = cmds[^1];
        if (cmds.Count > 1)
        {
            if (e.Stage == Stage.DownloadingFile) e.EnterStage(Stage.ValidatingFile); // image is already written
            e.EnterStage(Stage.RebootingForUpdate);
        }
        var deadline = DateTime.UtcNow + upgradeTimeout;
        paused = TimeSpan.Zero;
        lastCheck = DateTime.UtcNow;
        var notRebooted = $"Switch did not reboot within {SshSession.FormatSpan(upgradeTimeout)} of the upgrade command" +
                          (IntegratedTftp ? " (not counting time the download was progressing)" : "") + $" (Settings → {setting})";
        int start = s.Send(last);
        while (true)
        {
            var remaining = deadline + paused - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new StepFailed(notRebooted);
            var r = await s.WaitAsync(start, remaining, probeWhenSilent: true, ct, busy);
            if (r == WaitResult.Disconnected) break;
            if (r == WaitResult.Timeout) throw new StepFailed(notRebooted);

            // Prompt came back: either an error or the switch is about to reboot by itself.
            var err = FindError(s.TextFrom(start), profile);
            if (err is not null) throw new StepFailed($"Upgrade failed at '{last}': {err}");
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
            .Select(l => Expand(l, vars));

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
