using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace KookRecorder.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class CountToEmptyVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int count && count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class SpeakingBorderBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush SpeakingBrush = new(Color.FromRgb(0x79, 0xC2, 0x57));
    private static readonly SolidColorBrush IdleBrush = new(Color.FromRgb(0x3F, 0x41, 0x47));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool speaking && speaking ? SpeakingBrush : IdleBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class RecordingButtonBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush RecordingBrush = new(Color.FromRgb(0xDA, 0x37, 0x3C));
    private static readonly SolidColorBrush ReadyBrush = new(Color.FromRgb(0x79, 0xC2, 0x57));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool recording && recording ? RecordingBrush : ReadyBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : false;
}
