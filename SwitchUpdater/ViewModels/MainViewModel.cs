using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SwitchUpdater.Models;
using SwitchUpdater.Services;

namespace SwitchUpdater.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public AppSettings Settings { get; }
    public ObservableCollection<SwitchEntry> Switches { get; } = [];

    [ObservableProperty] private SwitchEntry? _selectedSwitch;
    [ObservableProperty] private string _listErrors = "";
    [ObservableProperty] private string _statusText = "Load a switch list to begin.";
    [ObservableProperty] private string _lastRunFolder = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopAfterCurrentCommand), nameof(AbortCommand),
        nameof(ResetAllCommand), nameof(RetryFailedCommand), nameof(ApplyListCommand))]
    private bool _isRunning;

    public bool IsIdle => !IsRunning;

    private CancellationTokenSource? _abortCts;
    private CancellationTokenSource? _stopNewCts;
    private readonly DispatcherTimer _timer;

    public MainViewModel()
    {
        Settings = AppSettings.Load();
        ApplyList();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Tick());
        _timer.Start();
    }

    private void Tick()
    {
        foreach (var s in Switches)
            if (s.StartedAt is not null && s.FinishedAt is null) s.RefreshElapsed();
        SelectedSwitch?.RefreshLogIfChanged();
        if (IsRunning) UpdateStatusText();
    }

    private void UpdateStatusText()
    {
        int Count(params SwitchStatus[] st) => Switches.Count(s => st.Contains(s.Status));
        StatusText =
            $"{Switches.Count} switches  |  running {Count(SwitchStatus.Running, SwitchStatus.Rebooting)}  |  queued {Count(SwitchStatus.Queued)}  |  " +
            $"ok {Count(SwitchStatus.Success)}  |  warning {Count(SwitchStatus.Warning)}  |  failed {Count(SwitchStatus.Failed)}  |  " +
            $"cancelled {Count(SwitchStatus.Cancelled)}  |  pending {Count(SwitchStatus.Pending)}" +
            (_stopNewCts?.IsCancellationRequested == true && IsRunning ? "  |  stopping after running switches…" : "");
    }

    // ---------------- list ----------------

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void ApplyList()
    {
        var (entries, errors) = SwitchListParser.Parse(Settings.SwitchListText, Settings.SubnetPrefixLength, Settings);
        Switches.Clear();
        foreach (var e in entries) Switches.Add(e);
        SelectedSwitch = Switches.FirstOrDefault();
        ListErrors = errors.Count == 0
            ? $"{entries.Count} switches in {entries.Select(e => e.Subnet).Distinct().Count()} subnets."
            : string.Join('\n', errors);
        UpdateStatusText();
    }

    public void LoadListText(string text)
    {
        Settings.SwitchListText = text;
        ApplyList();
    }

    // ---------------- run control ----------------

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task StartAsync()
    {
        if (!Switches.Any(s => s.Status == SwitchStatus.Pending))
        {
            StatusText = "Nothing pending. Use 'Reset all' or 'Retry failed' first.";
            return;
        }
        if (!await EnsurePasswordsAsync()) return;

        try { Settings.Save(); } catch { /* not fatal */ }

        _abortCts = new CancellationTokenSource();
        _stopNewCts = new CancellationTokenSource();
        IsRunning = true;
        var runner = new UpdateRunner(Settings);
        LastRunFolder = runner.RunLogFolder;
        UpdateStatusText();
        try
        {
            await runner.RunAsync(Switches.ToList(), _abortCts.Token, _stopNewCts.Token);
        }
        finally
        {
            IsRunning = false;
            // Background priority: runs after the workers' last queued status updates.
            var list = Switches.ToList();
            Dispatcher.UIThread.Post(() =>
            {
                runner.WriteSummary(list);
                UpdateStatusText();
                StatusText += $"  |  logs: {runner.RunLogFolder}";
            }, DispatcherPriority.Background);
            _abortCts.Dispose();
            _stopNewCts.Dispose();
            _abortCts = _stopNewCts = null;
        }
    }

    /// <summary>Set by the window: asks the user for the passwords of the given switch types. Returns false if cancelled.</summary>
    public Func<IReadOnlyList<SwitchType>, Task<bool>>? PasswordPrompt { get; set; }

    private List<SwitchType> MissingPasswords() =>
        Switches.Where(s => s.Status == SwitchStatus.Pending).Select(s => s.Type).Distinct()
            .Where(t => string.IsNullOrEmpty(Settings.Profile(t).Password)).ToList();

    private async Task<bool> EnsurePasswordsAsync()
    {
        var missing = MissingPasswords();
        if (missing.Count == 0) return true;
        if (PasswordPrompt is not null && await PasswordPrompt(missing) && MissingPasswords().Count == 0)
            return true;
        StatusText = "Start cancelled: a password is needed for " + string.Join(", ",
            missing.Select(t => t == SwitchType.FortiSwitch ? "FortiSwitch" : "Cisco CBS")) + ".";
        return false;
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void StopAfterCurrent()
    {
        _stopNewCts?.Cancel();
        UpdateStatusText();
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Abort()
    {
        _stopNewCts?.Cancel();
        _abortCts?.Cancel();
    }

    /// <summary>Used when the window is closed during a run.</summary>
    public void AbortAll() => Abort();

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void ResetAll()
    {
        foreach (var s in Switches) s.Reset();
        UpdateStatusText();
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void RetryFailed()
    {
        foreach (var s in Switches.Where(s => s.Status is SwitchStatus.Failed or SwitchStatus.Cancelled))
            s.Reset();
        UpdateStatusText();
    }

    public void SaveSettings()
    {
        try { Settings.Save(); } catch { /* ignore */ }
    }

    [RelayCommand]
    private void RestoreFortiDefaults() => CopyProfile(TypeProfile.DefaultFortiSwitch(), Settings.FortiSwitch);

    [RelayCommand]
    private void RestoreCbsDefaults() => CopyProfile(TypeProfile.DefaultCiscoCbs(), Settings.CiscoCbs);

    /// <summary>Restores the command templates/patterns (keeps credentials, firmware and target version).</summary>
    private void CopyProfile(TypeProfile from, TypeProfile to)
    {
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
    }
}
