using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using MemoryScanner.Core;
using ScanType = MemoryScanner.Core.ValueType;

namespace MemoryScanner.App;

/// <summary>
/// Choices from the Settings window, kept in this user's local app data folder. Only the app's own preferences and
/// (when auto-save is on) its saved-address list are written there.
/// </summary>
public sealed class AppSettings
{
    public ScanType DefaultType { get; set; } = ScanType.Int32;
    public CompareMode DefaultMode { get; set; } = CompareMode.Exact;
    public bool LittleEndian { get; set; } = true;
    public bool Aligned { get; set; } = true;
    public bool HexInput { get; set; }
    public bool CaseSensitive { get; set; } = true;
    public int AllTypes { get; set; } = ValueTypes.AllDefault;
    public bool StartAdvanced { get; set; }
    public bool LightTheme { get; set; }
    public bool AutoSaveList { get; set; } = true;
    public string FirstKey { get; set; } = "F5";
    public string NextKey { get; set; } = "F6";
    public string UndoKey { get; set; } = "F7";
    public string AddSavedKey { get; set; } = "F8";

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MemoryScanner");
    public static string FilePath => Path.Combine(Folder, "settings.json");
    public static string SavedListPath => Path.Combine(Folder, "saved-addresses.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new();
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
            if (!Enum.IsDefined(settings.DefaultType)) settings.DefaultType = ScanType.Int32;
            if (!Enum.IsDefined(settings.DefaultMode) || !CompareModes.CanStart(settings.DefaultMode)) settings.DefaultMode = CompareMode.Exact;
            if (ValueTypes.InMask(settings.AllTypes).Count == 0) settings.AllTypes = ValueTypes.AllDefault;
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    public AppSettings Copy() => (AppSettings)MemberwiseClone();

    /// <summary>Reads a hotkey such as "F5" or "Ctrl+Shift+N". Blank or "None" means no hotkey.</summary>
    public static KeyGesture? Gesture(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Equals("None", StringComparison.OrdinalIgnoreCase)) return null;
        try { return new KeyGestureConverter().ConvertFromInvariantString(text) as KeyGesture; }
        catch (Exception error) when (error is NotSupportedException or ArgumentException) { return null; }
    }

    /// <summary>Describes a key press as a hotkey, or null if that key can't be one (a letter with no Ctrl or Alt would block typing).</summary>
    public static string? Describe(Key key, ModifierKeys modifiers)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System)
            return null;
        var function = key is >= Key.F1 and <= Key.F24;
        if (!function && (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0) return null;
        try
        {
            var gesture = new KeyGesture(key, modifiers);
            return gesture.GetDisplayStringForCulture(CultureInfo.InvariantCulture);
        }
        catch (NotSupportedException) { return null; }
    }
}

/// <summary>Shows "(no group)" for saved addresses without a group.</summary>
public sealed class GroupNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string { Length: > 0 } name ? name : "(no group)";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => DependencyProperty.UnsetValue;
}
