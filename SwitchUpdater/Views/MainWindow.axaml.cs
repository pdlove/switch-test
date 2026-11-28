using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SwitchUpdater.Models;
using SwitchUpdater.ViewModels;

namespace SwitchUpdater.Views;

public partial class MainWindow : Window
{
    private bool _closeRequestedDuringRun;
    private SwitchEntry? _watched;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not MainViewModel vm) return;
            vm.PasswordPrompt = PromptForPasswordsAsync;
            vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(MainViewModel.SelectedSwitch)) Watch(vm.SelectedSwitch);
                };
        };
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private async Task<bool> PromptForPasswordsAsync(IReadOnlyList<SwitchType> types)
    {
        if (Vm is null) return false;
        var requests = types.Select(t => new CredentialRequest(
            t == SwitchType.FortiSwitch ? "FortiSwitch" : "Cisco CBS", Vm.Settings.Profile(t))).ToList();
        return await new PasswordDialog(requests).ShowDialog<bool>(this);
    }

    /// <summary>Keeps the SSH log scrolled to the end while "Follow output" is ticked.</summary>
    private void Watch(SwitchEntry? entry)
    {
        if (_watched is not null) _watched.PropertyChanged -= OnEntryChanged;
        _watched = entry;
        if (entry is not null)
        {
            entry.PropertyChanged += OnEntryChanged;
            ScrollLogToEnd();
        }
    }

    private void OnEntryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SwitchEntry.LogText)) ScrollLogToEnd();
    }

    private void ScrollLogToEnd()
    {
        if (FollowCheck.IsChecked != true) return;
        Dispatcher.UIThread.Post(() =>
        {
            LogBox.CaretIndex = LogBox.Text?.Length ?? 0;
        }, DispatcherPriority.Background);
    }

    private async void LoadFile_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load switch list",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Switch lists") { Patterns = ["*.csv", "*.txt"] },
                new FilePickerFileType("All files") { Patterns = ["*"] },
            ],
        });
        if (files.Count == 0 || Vm is null) return;
        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        Vm.LoadListText(await reader.ReadToEndAsync());
    }

    private async void OpenLogs_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var folder = !string.IsNullOrEmpty(Vm.LastRunFolder) && Directory.Exists(Vm.LastRunFolder)
            ? Vm.LastRunFolder
            : Vm.Settings.LogFolder;
        Directory.CreateDirectory(folder);
        await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder));
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (Vm is { IsRunning: true } vm)
        {
            if (!_closeRequestedDuringRun)
            {
                _closeRequestedDuringRun = true;
                e.Cancel = true;
                vm.StatusText = "A run is in progress. Close the window again to abort all switches and exit.";
                return;
            }
            vm.AbortAll();
        }
        Vm?.SaveSettings();
        base.OnClosing(e);
    }
}
