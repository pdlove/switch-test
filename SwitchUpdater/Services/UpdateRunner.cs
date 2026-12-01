using System.Text;
using SwitchUpdater.Models;
using SwitchUpdater.Services.Tftp;

namespace SwitchUpdater.Services;

/// <summary>Commands sent to the selected switches instead of the update workflow.</summary>
public sealed record ScriptJob(string Commands, bool WaitForReboot);

/// <summary>
/// Schedules switches so that at most N subnets are worked on at once and
/// never more than one switch per subnet at the same time.
/// </summary>
public sealed class UpdateRunner(AppSettings settings, TftpServer? tftp, ScriptJob? script = null,
    IReadOnlyDictionary<string, string>? firmwareVersions = null, ConfigArchive? archive = null,
    Action<SwitchEntry, string>? finished = null, ConfigTemplates? templates = null, NeighborTables? tables = null)
{
    public string RunLogFolder { get; } = Path.Combine(settings.LogFolder,
        DateTime.Now.ToString("yyyy-MM-dd_HHmmss") + (script is null ? "" : "_script"));

    /// <param name="abort">Cancels running switches immediately.</param>
    /// <param name="stopNew">Lets running switches finish but starts no new ones.</param>
    public async Task RunAsync(IReadOnlyList<SwitchEntry> entries, CancellationToken abort, CancellationToken stopNew)
    {
        var worker = new SwitchWorker(settings, RunLogFolder, tftp, firmwareVersions, archive, templates, tables);
        var groups = entries
            .Where(e => e.Status == SwitchStatus.Pending)
            .GroupBy(e => e.Subnet, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var e in groups.SelectMany(g => g))
        {
            e.Status = SwitchStatus.Queued;
            e.Message = "Waiting for a free subnet slot";
        }

        using var slots = new SemaphoreSlim(Math.Max(1, settings.MaxConcurrentSubnets));
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(abort, stopNew);

        var tasks = groups.Select(async group =>
        {
            try
            {
                await slots.WaitAsync(waitCts.Token);
            }
            catch (OperationCanceledException)
            {
                foreach (var e in group) Unqueue(e);
                return;
            }

            try
            {
                foreach (var e in group)
                {
                    if (abort.IsCancellationRequested || stopNew.IsCancellationRequested) { Unqueue(e); continue; }
                    try
                    {
                        await Task.Run(() => script is null ? worker.RunAsync(e, abort) : worker.RunScriptAsync(e, script, abort));
                    }
                    finally
                    {
                        finished?.Invoke(e, Action);
                    }
                }
            }
            finally
            {
                slots.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks);
        WriteSummary(entries);
    }

    /// <summary>What this run does to each switch, as remembered in its "last activity".</summary>
    private string Action => script is not null ? "Script"
        : !settings.DoUpgrade ? (settings.DoBackup ? "Backup" : settings.DoTables ? "Tables" : "Run")
        : settings.UpgradeMode switch { UpgradeMode.StageOnly => "Stage", UpgradeMode.ActivateStaged => "Activate", _ => "Update" };

    private static void Unqueue(SwitchEntry e)
    {
        if (e.Status != SwitchStatus.Queued) return;
        e.Status = SwitchStatus.Pending;
        e.Message = "Not started";
    }

    private void WriteSummary(IReadOnlyList<SwitchEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(RunLogFolder);
            var sb = new StringBuilder("Name,Hostname,Host,Type,Subnet,Status,Stage,Model,VersionBefore,VersionAfter,BackupFile,StagedFirmware,Elapsed,Message\n");
            foreach (var e in entries)
                sb.AppendLine(string.Join(',', new[]
                {
                    e.Name, e.Hostname, e.HostText, settings.TypeText(e), e.Subnet, e.Status.ToString(), e.Stage.Text(), e.Model,
                    e.VersionBefore, e.VersionAfter, e.BackupFile, e.StagedFirmware, e.Elapsed, e.Message,
                }.Select(Csv)));
            File.WriteAllText(Path.Combine(RunLogFolder, "summary.csv"), sb.ToString());
        }
        catch
        {
            // summary is best effort
        }
    }

    private static string Csv(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}
