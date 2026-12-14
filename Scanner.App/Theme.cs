using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace MemoryScanner.App;

/// <summary>Uppercases bound text (button and chip labels) for the PixelKeys look, keeping access-key underscores.</summary>
public sealed class UpperConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString()?.ToUpperInvariant() ?? string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Swaps the active colour palette (Themes/Dark.xaml or Themes/Light.xaml) at runtime.
/// Controls reference palette keys with DynamicResource, so a swap recolours the UI live.
/// </summary>
public static class Theme
{
    public static bool IsLight { get; private set; }

    public static void Apply(bool light)
    {
        IsLight = light;
        var app = Application.Current;
        if (app is null) return;

        var palette = light ? "Light" : "Dark";
        var target = new Uri($"pack://application:,,,/MemoryScanner;component/Themes/{palette}.xaml");
        var next = new ResourceDictionary { Source = target };
        var dicts = app.Resources.MergedDictionaries;

        for (var i = 0; i < dicts.Count; i++)
        {
            var source = dicts[i].Source?.OriginalString ?? string.Empty;
            if (source.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
                source.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase))
            {
                dicts[i] = next;
                return;
            }
        }
        dicts.Insert(0, next);
    }
}
