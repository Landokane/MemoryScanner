using System.Globalization;
using System.Windows;
using Toys.Core;

namespace Toys.App;

/// <summary>
/// Asks for the value to put at an address in a running process. The window only collects the value;
/// the write itself is done by the caller, so a failure can be reported with the process still open.
/// </summary>
public partial class WriteValueWindow : Window
{
    public WriteValueWindow(ulong address, string typeText, string currentValue, bool canLift)
    {
        InitializeComponent();
        AddressText.Text = $"0x{address:X}";
        TypeText.Text = typeText;
        TargetText.Text = $"The value at this address is now {currentValue}. Enter the value to put there instead.";
        LiftBox.IsEnabled = canLift;
        ValueBox.Text = currentValue;
        ValueBox.SelectAll();
    }

    /// <summary>The text the user typed, once the window closes.</summary>
    public string Value { get; private set; } = "";

    /// <summary>True when the page protection should be lifted if the write is refused.</summary>
    public bool LiftProtection => LiftBox.IsChecked == true;

    private void WriteClick(object sender, RoutedEventArgs e)
    {
        var text = ValueBox.Text.Trim();
        if (text.Length == 0)
        {
            MessageBox.Show(this, "Type the value to write.", "Write value", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Value = text;
        DialogResult = true;
    }
}
