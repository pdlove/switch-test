using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using SwitchUpdater.Models;

namespace SwitchUpdater.Views;

/// <summary>One vendor's credentials; copied into the profile only when the dialog is confirmed.</summary>
public sealed partial class CredentialRequest(string title, TypeProfile profile) : ObservableObject
{
    public string Title { get; } = title;
    public TypeProfile Profile { get; } = profile;
    [ObservableProperty] private string _username = profile.Username;
    [ObservableProperty] private string _password = profile.Password;
}

public partial class PasswordDialog : Window
{
    public IReadOnlyList<CredentialRequest> Requests { get; }

    // Needed by the XAML loader.
    public PasswordDialog() : this([]) { }

    public PasswordDialog(IReadOnlyList<CredentialRequest> requests)
    {
        Requests = requests;
        DataContext = this;
        InitializeComponent();
        Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            // Focus the first empty password box.
            var boxes = this.GetVisualDescendants().OfType<TextBox>().Where(t => t.Classes.Contains("pw")).ToList();
            (boxes.FirstOrDefault(b => string.IsNullOrEmpty(b.Text)) ?? boxes.FirstOrDefault())?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void Ok_Click(object? sender, RoutedEventArgs e)
    {
        if (Requests.Any(r => string.IsNullOrEmpty(r.Password)))
        {
            ErrorText.IsVisible = true;
            return;
        }
        foreach (var r in Requests)
        {
            r.Profile.Username = r.Username.Trim();
            r.Profile.Password = r.Password;
        }
        Close(true);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
}
