using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MemoryScanner.Core;
using ScanType = MemoryScanner.Core.ValueType;

namespace MemoryScanner.App;

public partial class SettingsWindow : Window
{
    private sealed record Choice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly Dictionary<ScanType, CheckBox> _allBoxes = [];

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        Result = settings.Copy();
        TypeBox.ItemsSource = Enum.GetValues<ScanType>().Select(type => new Choice<ScanType>(type, ValueTypes.Label(type))).ToArray();
        ModeBox.ItemsSource = Enum.GetValues<CompareMode>().Where(CompareModes.CanStart)
            .Select(mode => new Choice<CompareMode>(mode, CompareModes.Label(mode))).ToArray();
        foreach (var type in ValueTypes.AllChoices)
        {
            var box = new CheckBox
            {
                Content = type switch
                {
                    ScanType.UInt8 => "Byte", ScanType.Int16 => "2 bytes", ScanType.Int32 => "4 bytes", ScanType.Int64 => "8 bytes",
                    ScanType.Float32 => "Float", _ => "Double"
                },
                ToolTip = ValueTypes.Explain(type),
            };
            _allBoxes[type] = box;
            AllTypesPanel.Children.Add(box);
        }
        AutoSavePath.Text = $"Kept in {AppSettings.SavedListPath}";
        Show(Result);
    }

    /// <summary>The edited settings, valid after the window closes with Save.</summary>
    public AppSettings Result { get; private set; }

    private void Show(AppSettings settings)
    {
        TypeBox.SelectedItem = TypeBox.Items.OfType<Choice<ScanType>>().First(c => c.Value == settings.DefaultType);
        ModeBox.SelectedItem = ModeBox.Items.OfType<Choice<CompareMode>>().FirstOrDefault(c => c.Value == settings.DefaultMode)
            ?? ModeBox.Items[0];
        OrderBox.SelectedIndex = settings.LittleEndian ? 0 : 1;
        AlignedBox.IsChecked = settings.Aligned;
        HexBox.IsChecked = settings.HexInput;
        CaseBox.IsChecked = settings.CaseSensitive;
        AdvancedBox.IsChecked = settings.StartAdvanced;
        AutoSaveBox.IsChecked = settings.AutoSaveList;
        var included = ValueTypes.InMask(settings.AllTypes);
        foreach (var (type, box) in _allBoxes) box.IsChecked = included.Contains(type);
        FirstKeyBox.Text = KeyText(settings.FirstKey);
        NextKeyBox.Text = KeyText(settings.NextKey);
        UndoKeyBox.Text = KeyText(settings.UndoKey);
        AddKeyBox.Text = KeyText(settings.AddSavedKey);
        Problem.Text = "";
    }

    private static string KeyText(string? key) => string.IsNullOrWhiteSpace(key) ? "None" : key;

    private void HotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Tab) return; // keep keyboard navigation working
        e.Handled = true;
        if (key is Key.Back or Key.Delete or Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            box.Text = "None";
            return;
        }
        if (AppSettings.Describe(key, Keyboard.Modifiers) is string text)
        {
            box.Text = text;
            Problem.Text = "";
        }
        else if (key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt))
            Problem.Text = "Use a function key (F1–F12) or add Ctrl or Alt, so the hotkey doesn't block typing.";
    }

    private void DefaultsClick(object sender, RoutedEventArgs e) => Show(new AppSettings());

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        var keys = new[] { FirstKeyBox.Text, NextKeyBox.Text, UndoKeyBox.Text, AddKeyBox.Text }.Where(k => k != "None").ToList();
        if (keys.Count != keys.Distinct(StringComparer.OrdinalIgnoreCase).Count())
        {
            Problem.Text = "Two actions share the same hotkey. Give each one its own, or clear one with Backspace.";
            return;
        }
        var mask = ValueTypes.MaskOf(_allBoxes.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key));
        if (mask == 0)
        {
            Problem.Text = "Pick at least one type for All to search.";
            return;
        }
        Result = new AppSettings
        {
            DefaultType = (TypeBox.SelectedItem as Choice<ScanType>)?.Value ?? ScanType.Int32,
            DefaultMode = (ModeBox.SelectedItem as Choice<CompareMode>)?.Value ?? CompareMode.Exact,
            LittleEndian = OrderBox.SelectedIndex != 1,
            Aligned = AlignedBox.IsChecked == true,
            HexInput = HexBox.IsChecked == true,
            CaseSensitive = CaseBox.IsChecked == true,
            StartAdvanced = AdvancedBox.IsChecked == true,
            AutoSaveList = AutoSaveBox.IsChecked == true,
            AllTypes = mask,
            FirstKey = FirstKeyBox.Text, NextKey = NextKeyBox.Text, UndoKey = UndoKeyBox.Text, AddSavedKey = AddKeyBox.Text,
        };
        DialogResult = true;
    }
}
