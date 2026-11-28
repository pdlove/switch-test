using System.Text.RegularExpressions;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// Runs the full workflow for one switch:
/// connect → verify type → read version → backup → pre-commands → upgrade → wait for reboot → verify version → post-commands.
/// </summary>
public sealed class SwitchWorker(AppSettings settings, string runLogFolder)
{
    private sealed class StepFailed(string message) : Exception(message);

    public async Task RunAsync(SwitchEntry e, CancellationToken ct)
    {
        // Name/Hostname are UI-bound; keep worker-side copies.
        string name = e.Name;
        string hostname = e.Hostname;
        var profile = settings.Profile(e.Type);
        var warnings = new List<string>();
        var now = DateTime.Now;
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

        SwitchEntry.Ui(() =>
        {
            e.StartedAt = DateTime.Now;
            e.FinishedAt = null;
            e.BackupFile = settings.DoBackup ? vars["backupfile"] : "";
            e.FirmwareUsed = vars["firmware"];
        });
        e.SetState(SwitchStatus.Running, "Starting");

        var cmdTimeout = TimeSpan.FromSeconds(Math.Max(10, settings.CommandTimeoutSeconds));
        SshSession? s = null;
        try
        {
            if ((settings.DoBackup || settings.DoUpgrade) && vars["tftp"].Length == 0)
                throw new StepFailed("No TFTP server configured");

            s = await ConnectWithRetryAsync(e, profile, attempts: 3, ct);
            await RunInitAsync(s, profile, vars, cmdTimeout, ct);

            // --- verify type ---
            e.SetStep("Checking switch type");
            var identifyOutput = await VerifyTypeAsync(s, e, profile, cmdTimeout, ct);

            // --- version before (reuse the identify output when it's the same command) ---
            var before = await ReadVersionAsync(s, profile, cmdTimeout, ct,
                profile.VersionCommand.Trim() == profile.IdentifyCommand.Trim() ? identifyOutput : null);

            // --- hostname (first connection only) ---
            if (hostname.Length == 0)
            {
                hostname = ReadHostname(identifyOutput, profile, s);
                if (hostname.Length > 0)
                {
                    e.Info($"Hostname: {hostname}");
                    if (!e.NameFromList) name = hostname;
                    vars["name"] = SafeFileName(name);
                    vars["hostname"] = SafeFileName(hostname);
                    vars["backupfile"] = Expand(profile.BackupFileName, vars);
                    string n = name, h = hostname, bf = vars["backupfile"];
                    SwitchEntry.Ui(() =>
                    {
                        e.Hostname = h;
                        e.Name = n;
                        if (settings.DoBackup) e.BackupFile = bf;
                    });
                }
                else e.Info("Could not determine the hostname");
            }
            SwitchEntry.Ui(() => e.VersionBefore = before);
            e.Info($"Current version: {(before.Length > 0 ? before : "(not found)")}");

            // --- backup ---
            if (settings.DoBackup)
            {
                e.SetStep("Backing up configuration");
                var bad = await RunListAsync(s, profile.BackupCommands, profile, vars, cmdTimeout, ct);
                if (bad is not null) throw new StepFailed($"Backup failed: {bad}");
            }

            // --- pre-update commands ---
            if (settings.DoPreCommands && HasCommands(profile.PreUpdateCommands))
            {
                e.SetStep("Running pre-update commands");
                var bad = await RunListAsync(s, profile.PreUpdateCommands, profile, vars, cmdTimeout, ct);
                if (bad is not null)
                {
                    if (settings.AbortOnPreCommandError) throw new StepFailed($"Pre-update command failed: {bad}");
                    warnings.Add($"Pre-update command error: {bad}");
                }
            }

            // --- upgrade ---
            var target = profile.TargetVersion.Trim();
            string doneText = "Done";
            if (settings.DoUpgrade)
            {
                if (settings.SkipIfOnTargetVersion && target.Length > 0 && before.Contains(target, StringComparison.OrdinalIgnoreCase))
                {
                    e.SetStep($"Already on {target}, skipping upgrade");
                    doneText = $"Done (already on {target}, upgrade skipped)";
                    SwitchEntry.Ui(() => e.VersionAfter = before);
                }
                else
                {
                    if (vars["firmware"].Length == 0) throw new StepFailed("No firmware file configured");
                    s = await UpgradeAndRebootAsync(s, e, profile, vars, cmdTimeout, ct);

                    var after = await ReadVersionAsync(s, profile, cmdTimeout, ct);
                    SwitchEntry.Ui(() => e.VersionAfter = after);
                    e.Info($"Version after update: {(after.Length > 0 ? after : "(not found)")}");

                    if (target.Length > 0 && !after.Contains(target, StringComparison.OrdinalIgnoreCase))
                        throw new StepFailed($"Version after reboot is '{after}', expected '{target}'");
                    if (target.Length == 0 && after == before)
                        warnings.Add("Version unchanged after update");
                }
            }

            // --- post-update commands ---
            if (settings.DoPostCommands && HasCommands(profile.PostUpdateCommands))
            {
                e.SetStep("Running post-update commands");
                var bad = await RunListAsync(s, profile.PostUpdateCommands, profile, vars, cmdTimeout, ct);
                if (bad is not null) warnings.Add($"Post-update command error: {bad}");
            }

            if (warnings.Count > 0) e.SetState(SwitchStatus.Warning, string.Join("; ", warnings));
            else e.SetState(SwitchStatus.Success, doneText);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            e.SetState(SwitchStatus.Cancelled, "Aborted by user");
        }
        catch (Exception ex)
        {
            e.SetState(SwitchStatus.Failed, ex is StepFailed ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            s?.Dispose();
            SwitchEntry.Ui(() =>
            {
                e.FinishedAt = DateTime.Now;
                e.RefreshElapsed();
            });
            SaveLog(e, name);
        }
    }

    // ---------------- steps ----------------

    private async Task<SshSession> ConnectWithRetryAsync(SwitchEntry e, TypeProfile profile, int attempts, CancellationToken ct)
    {
        for (int i = 1; ; i++)
        {
            try
            {
                return await SshSession.OpenAsync(e, profile, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not LoginFailedException && i < attempts)
            {
                e.Info($"Connect attempt {i} failed: {ex.Message}; retrying in 10s");
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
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
            var model = m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
            SwitchEntry.Ui(() => e.Model = model);
            e.Info($"Type check OK ({model})");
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
            SwitchEntry.Ui(() => { if (e.Hostname.Length == 0) e.Hostname = promptHost; });
        }
        var who = promptHost.Length > 0 ? $" ({promptHost})" : "";
        throw new StepFailed(looksLikeOther
            ? $"Expected {e.TypeText} but the switch{who} looks like a {otherName}"
            : $"Expected {e.TypeText} but '{profile.IdentifyCommand}' output did not match{who}");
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

        var upgradeTimeout = TimeSpan.FromMinutes(Math.Max(1, settings.UpgradeTimeoutMinutes));
        e.SetStep($"Upgrading firmware ({vars["firmware"]})");

        // All but the last command: normal commands (e.g. download image), with the long timeout.
        foreach (var cmd in cmds.Take(cmds.Count - 1))
        {
            var output = await s.RunAsync(cmd, upgradeTimeout, ct);
            var err = FindError(output, profile);
            if (err is not null) throw new StepFailed($"Upgrade failed at '{cmd}': {err}");
        }

        // The last command should make the switch reboot.
        var last = cmds[^1];
        var deadline = DateTime.UtcNow + upgradeTimeout;
        int start = s.Send(last);
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new StepFailed("Switch did not reboot after the upgrade command");
            var r = await s.WaitAsync(start, remaining, probeWhenSilent: true, ct);
            if (r == WaitResult.Disconnected) break;
            if (r == WaitResult.Timeout) throw new StepFailed("Switch did not reboot after the upgrade command");

            // Prompt came back: either an error or the switch is about to reboot by itself.
            var err = FindError(s.TextFrom(start), profile);
            if (err is not null) throw new StepFailed($"Upgrade failed at '{last}': {err}");
            e.Info("Prompt returned without error; waiting for the switch to go down");
            start = s.Length;
        }

        s.Dispose();
        e.SetState(SwitchStatus.Rebooting, "Rebooting");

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
                    var ns = await SshSession.OpenAsync(e, profile, ct);
                    e.SetState(SwitchStatus.Running, "Back online, verifying");
                    await RunInitAsync(ns, profile, vars, cmdTimeout, ct);
                    return ns;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    e.Info($"Not ready yet: {ex.Message}");
                }
            }
            if (DateTime.UtcNow >= rebootDeadline)
                throw new StepFailed($"Switch did not come back within {settings.RebootTimeoutMinutes} minutes");
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
        }
    }

    // ---------------- helpers ----------------

    private static string? FindError(string output, TypeProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.ErrorPattern)) return null;
        var m = Regex.Match(output, profile.ErrorPattern);
        if (!m.Success) return null;
        // Return the whole line containing the match.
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

    private static string SafeFileName(string s)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat([' ', '/', '\\', ':']).ToHashSet();
        return new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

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
