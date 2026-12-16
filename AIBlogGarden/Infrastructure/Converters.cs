using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AIBlogGarden.Models;

namespace AIBlogGarden.Infrastructure;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility v && v == Visibility.Visible;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value is string str ? !string.IsNullOrWhiteSpace(str) : value is not null;
        if (parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            hasValue = !hasValue;
        }
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : false;
}

/// <summary>
/// Loads local image files with BitmapCacheOption.OnLoad so WPF never locks image files on disk.
/// </summary>
public sealed class FilePathToImageConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            if (parameter is string decodeWidthStr && int.TryParse(decodeWidthStr, out var decodeWidth) && decodeWidth > 0)
            {
                bmp.DecodePixelWidth = decodeWidth;
            }
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IllustrationStatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ProposedBrush = new(Color.FromRgb(217, 119, 6));
    private static readonly SolidColorBrush ApprovedBrush = new(Color.FromRgb(37, 99, 235));
    private static readonly SolidColorBrush GeneratingBrush = new(Color.FromRgb(124, 58, 237));
    private static readonly SolidColorBrush GeneratedBrush = new(Color.FromRgb(46, 125, 91));
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromRgb(220, 38, 38));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is IllustrationStatus st
            ? st switch
            {
                IllustrationStatus.Approved => ApprovedBrush,
                IllustrationStatus.Generating => GeneratingBrush,
                IllustrationStatus.Generated => GeneratedBrush,
                IllustrationStatus.Error => ErrorBrush,
                _ => ProposedBrush
            }
            : ProposedBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class EnumEqualityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null)
        {
            return false;
        }
        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool isChecked && isChecked && parameter is string paramStr && targetType.IsEnum)
        {
            return Enum.Parse(targetType, paramStr, ignoreCase: true);
        }
        return Binding.DoNothing;
    }
}
