using System.Windows;
using System.Windows.Controls;
using MemoryScanner.Core;
using ScanType = MemoryScanner.Core.ValueType;

namespace MemoryScanner.App;

public partial class AddAddressWindow : Window
{
    private sealed record TypeChoice(ScanType Type)
    {
        public override string ToString() => ValueTypes.Label(Type);
    }

    private readonly ulong _start;
    private readonly bool _littleEndian;

    public AddAddressWindow(ulong startAddress, ScanType type, bool littleEndian, string? position = null)
    {
        InitializeComponent();
        _start = startAddress;
        _littleEndian = littleEndian;
        var choices = Enum.GetValues<ScanType>().Where(t => t != ScanType.All).Select(t => new TypeChoice(t)).ToArray();
        TypeBox.ItemsSource = choices;
        TypeBox.SelectedItem = choices.FirstOrDefault(c => c.Type == type) ?? choices.First(c => c.Type == ScanType.Int32);
        PositionBox.Text = position ?? "";
        Loaded += (_, _) => (PositionBox.Text.Length == 0 ? PositionBox : DescriptionBox).Focus();
    }

    public SavedAddress? Result { get; private set; }

    private ScanType SelectedType => (TypeBox.SelectedItem as TypeChoice)?.Type ?? ScanType.Int32;

    private void TypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LengthBox is null) return;
        var pattern = ValueTypes.IsPattern(SelectedType);
        LengthBox.IsEnabled = LengthLabel.IsEnabled = pattern;
        TypeBox.ToolTip = ValueTypes.Explain(SelectedType);
    }

    private void AddClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var position = NumericText.Address(PositionBox.Text);
            if (IsAddressBox.IsChecked == true)
            {
                if (position < _start) throw new ArgumentException($"That address is before the capture's start address 0x{_start:X}.");
                position -= _start;
            }
            var length = 0;
            if (ValueTypes.IsPattern(SelectedType) && !int.TryParse(LengthBox.Text.Trim(), out length))
                throw new ArgumentException("Enter the length as a number of bytes, such as 16.");
            Result = SavedAddresses.Create(DescriptionBox.Text, position, SelectedType, _littleEndian, length, GroupBox.Text);
            DialogResult = true;
        }
        catch (ArgumentException error)
        {
            Problem.Text = error.Message;
        }
    }
}
