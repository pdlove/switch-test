using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using SwitchUpdater.Models;

namespace SwitchUpdater.Views;

public sealed class StatusBrushConverter : IValueConverter
{
    public static readonly StatusBrushConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        SwitchStatus.Pending => new SolidColorBrush(Color.Parse("#8A8F98")),
        SwitchStatus.Queued => new SolidColorBrush(Color.Parse("#6B7FA8")),
        SwitchStatus.Running => new SolidColorBrush(Color.Parse("#2F6FD6")),
        SwitchStatus.Rebooting => new SolidColorBrush(Color.Parse("#8C4FD1")),
        SwitchStatus.Success => new SolidColorBrush(Color.Parse("#2E8B57")),
        SwitchStatus.Warning => new SolidColorBrush(Color.Parse("#C98A12")),
        SwitchStatus.Failed => new SolidColorBrush(Color.Parse("#C8382F")),
        SwitchStatus.Cancelled => new SolidColorBrush(Color.Parse("#6E6E6E")),
        _ => Brushes.Gray,
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ConnectedTextConverter : IValueConverter
{
    public static readonly ConnectedTextConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "Connected" : "Not connected";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
