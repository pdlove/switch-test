using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SwitchUpdater.Models;

/// <summary>
/// One switch in the run list. Observable properties must only be set on the UI thread;
/// workers use <see cref="Ui"/> / <see cref="SetState"/>. The SSH transcript is thread-safe.
/// </summary>
public sealed partial class SwitchEntry : ObservableObject
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required SwitchType Type { get; init; }
    /// <summary>True when the list gave a name; otherwise the switch's hostname replaces it on first connection.</summary>
    public bool NameFromList { get; init; }
    public required string Subnet { get; init; }
    /// <summary>Per-switch firmware file, overrides the type default when set.</summary>
    public string? Firmware { get; init; }

    public string TypeText => Type == SwitchType.FortiSwitch ? "FortiSwitch" : "Cisco CBS";
    public string HostText => Port == 22 ? Host : $"{Host}:{Port}";

    [ObservableProperty] private string _name = "";
    /// <summary>Hostname reported by the switch, read on first connection (kept across resets).</summary>
    [ObservableProperty] private string _hostname = "";
    [ObservableProperty] private SwitchStatus _status = SwitchStatus.Pending;
    [ObservableProperty] private string _step = "";
    [ObservableProperty] private string _versionBefore = "";
    [ObservableProperty] private string _versionAfter = "";
    [ObservableProperty] private string _model = "";
    [ObservableProperty] private string _elapsed = "";

    // SSH connection details shown in the detail pane
    [ObservableProperty] private string _sshUser = "";
    [ObservableProperty] private string _sshServerVersion = "";
    [ObservableProperty] private string _sshHostKey = "";
    [ObservableProperty] private bool _sshConnected;
    [ObservableProperty] private string _backupFile = "";
    [ObservableProperty] private string _firmwareUsed = "";

    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    // ---------------- transcript ----------------

    private readonly StringBuilder _log = new();
    private readonly object _logLock = new();
    private int _logVersion;
    private int _shownLogVersion = -1;

    public string LogText
    {
        get { lock (_logLock) return _log.ToString(); }
    }

    /// <summary>Appends already-cleaned terminal text. A '\b' removes the previous character.</summary>
    public void AppendTerminal(string text)
    {
        lock (_logLock)
        {
            foreach (var c in text)
            {
                if (c == '\b')
                {
                    if (_log.Length > 0 && _log[^1] != '\n') _log.Length--;
                }
                else _log.Append(c);
            }
            _logVersion++;
        }
    }

    /// <summary>Adds a tool message on its own line.</summary>
    public void Info(string message)
    {
        lock (_logLock)
        {
            if (_log.Length > 0 && _log[^1] != '\n') _log.Append('\n');
            _log.Append($"=== [{DateTime.Now:HH:mm:ss}] {message}\n");
            _logVersion++;
        }
    }

    /// <summary>Called by the UI timer; raises LogText change only if something was appended.</summary>
    public void RefreshLogIfChanged()
    {
        int v;
        lock (_logLock) v = _logVersion;
        if (v == _shownLogVersion) return;
        _shownLogVersion = v;
        OnPropertyChanged(nameof(LogText));
    }

    public void ClearLog()
    {
        lock (_logLock) { _log.Clear(); _logVersion++; }
    }

    public void RefreshElapsed()
    {
        if (StartedAt is null) { Elapsed = ""; return; }
        var span = (FinishedAt ?? DateTime.Now) - StartedAt.Value;
        Elapsed = span.ToString(span.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");
    }

    public void Reset()
    {
        Status = SwitchStatus.Pending;
        Step = "";
        VersionBefore = VersionAfter = Model = Elapsed = "";
        SshServerVersion = SshHostKey = BackupFile = FirmwareUsed = "";
        SshConnected = false;
        StartedAt = FinishedAt = null;
        ClearLog();
    }

    // ---------------- thread helpers ----------------

    public static void Ui(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    public void SetState(SwitchStatus status, string step)
    {
        Info(step);
        Ui(() => { Status = status; Step = step; });
    }

    public void SetStep(string step)
    {
        Info(step);
        Ui(() => Step = step);
    }
}
