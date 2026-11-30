using System.Text.RegularExpressions;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// "Test on a switch" for the Switch types tab: logs in with a (possibly unsaved) type and shows what its
/// identify, hostname and version commands and regexes find, and which other types would also match.
/// Read-only: only the session init, identify, version and switch-placeholder commands are sent.
/// </summary>
public static class TypeTester
{
    public sealed record Check(string Label, string Command, string Pattern, bool Matched, string Value, string? Error = null);

    public sealed record Result(bool LoggedIn, string? Error, string Prompt, List<Check> Checks, List<string> OtherTypesMatching, string Transcript);

    public static async Task<Result> RunAsync(AppSettings settings, TypeProfile p, string hostText, CancellationToken ct)
    {
        var (host, port, fromList) = SwitchListParser.SplitHostPort(hostText.Trim(), p.Port);
        var e = new SwitchEntry
        {
            Id = 0, Host = host, Port = port, PortFromList = fromList, ListedType = p.Key, Type = p.Key, Subnet = "", Name = host,
        };
        var checks = new List<Check>();
        var others = new List<string>();
        var connectTimeout = TimeSpan.FromSeconds(Math.Clamp(settings.SshConnectTimeoutSeconds, 5, 600));
        var timeout = TimeSpan.FromSeconds(Math.Max(10, settings.CommandTimeoutSeconds));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(3));

        SshSession? s = null;
        try
        {
            s = await SshSession.OpenAsync(e, p, connectTimeout, cts.Token);
            var vars = new Dictionary<string, string> { ["host"] = host, ["name"] = host, ["hostname"] = host, ["type"] = p.Key };
            foreach (var cmd in SwitchWorker.Commands(p.SessionInitCommands, vars))
                await s.RunAsync(cmd, timeout, cts.Token);

            var outputs = new Dictionary<string, string>();
            async Task<string> Output(string cmd)
            {
                cmd = cmd.Trim();
                if (!outputs.TryGetValue(cmd, out var o)) outputs[cmd] = o = await s.RunAsync(cmd, timeout, cts.Token);
                return o;
            }

            string? identify = null;
            if (p.IdentifyCommand.Trim().Length > 0)
            {
                identify = await Output(p.IdentifyCommand);
                checks.Add(Match("Identify (type and model)", p.IdentifyCommand, p.IdentifyPattern, identify));
            }
            else checks.Add(new Check("Identify (type and model)", "", p.IdentifyPattern, false, "", "No identify command: the type can't be checked or detected"));

            var hostname = identify is null ? null : Match("Hostname", p.IdentifyCommand, p.HostnamePattern, identify);
            checks.Add(hostname is { Matched: true } ? hostname
                : new Check("Hostname", p.IdentifyCommand, p.HostnamePattern, s.PromptHostname.Length > 0, s.PromptHostname,
                    s.PromptHostname.Length > 0 ? "Regex did not match; the CLI prompt is used instead" : "Not found"));

            if (p.VersionCommand.Trim().Length > 0)
                checks.Add(Match("Version", p.VersionCommand, p.VersionPattern, await Output(p.VersionCommand)));
            else checks.Add(new Check("Version", "", p.VersionPattern, false, "", "No version command"));

            List<TypeProfile.SwitchVariable> variables;
            try { variables = p.ParseSwitchVariables(); }
            catch (FormatException ex) { checks.Add(new Check("Switch placeholders", "", "", false, "", ex.Message)); variables = []; }
            foreach (var v in variables)
            {
                var cmd = SwitchWorker.Expand(v.Command, vars);
                checks.Add(Match($"{{{v.Name}}}", cmd, v.Pattern, await Output(cmd)));
            }

            foreach (var other in settings.Types.Where(t => t.Key != p.Key && t.CanIdentify))
            {
                try
                {
                    if (Regex.IsMatch(await Output(other.IdentifyCommand), other.IdentifyPattern)) others.Add(other.Name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* best effort */ }
            }
            return new Result(true, null, s.PromptHostname, checks, others, e.LogText);
        }
        catch (Exception ex)
        {
            var msg = ex is OperationCanceledException && !ct.IsCancellationRequested ? "Test took longer than 3 minutes" : ex.Message;
            return new Result(s is not null, msg, s?.PromptHostname ?? "", checks, others, e.LogText);
        }
        finally
        {
            s?.Dispose();
        }
    }

    private static Check Match(string label, string command, string pattern, string output)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return new Check(label, command, pattern, false, "", "No regex");
        try
        {
            var m = Regex.Match(output, pattern);
            return new Check(label, command, pattern, m.Success,
                !m.Success ? "" : (m.Groups.Count > 1 ? m.Groups[1].Value : m.Value).Trim(),
                m.Success ? null : "Regex did not match the output");
        }
        catch (ArgumentException ex)
        {
            return new Check(label, command, pattern, false, "", $"Invalid regex: {ex.Message}");
        }
    }
}
