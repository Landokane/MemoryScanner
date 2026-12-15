using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Toys.Core.Live;

namespace Toys.App;

/// <summary>
/// Lists the processes that can be opened, so one can be picked to read or change. The list is only a
/// list: nothing is opened until Attach is pressed.
/// </summary>
public partial class ProcessPickerWindow : Window
{
    private IReadOnlyList<ProcessInfo> _all = Array.Empty<ProcessInfo>();

    public ProcessPickerWindow()
    {
        InitializeComponent();
        Refresh();
    }

    /// <summary>The process the user picked, once the window closes.</summary>
    public ProcessInfo? Selected { get; private set; }

    /// <summary>True when the app may write to the process memory.</summary>
    public bool AllowWrite => WriteBox.IsChecked == true;

    private void RefreshClick(object sender, RoutedEventArgs e) => Refresh();

    private void SearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ProcessDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ProcessList.SelectedItem is ProcessInfo) AttachClick(sender, e);
    }

    private void AttachClick(object sender, RoutedEventArgs e)
    {
        if (ProcessList.SelectedItem is not ProcessInfo process) return;
        Selected = process;
        DialogResult = true;
    }

    private void Refresh()
    {
        try
        {
            _all = ProcessSession.ListProcesses();
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            _all = Array.Empty<ProcessInfo>();
            CountText.Text = "The list of processes could not be read on this PC.";
        }
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var text = SearchBox.Text.Trim();
        var matches = string.IsNullOrEmpty(text)
            ? _all
            : _all.Where(process =>
                process.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                process.Id.ToString(CultureInfo.InvariantCulture).Contains(text, StringComparison.Ordinal)).ToArray();
        ProcessList.ItemsSource = matches;
        if (matches.Count > 0) ProcessList.SelectedIndex = 0;
        CountText.Text = matches.Count == 0
            ? "No process matches that text."
            : $"{matches.Count:N0} process{(matches.Count == 1 ? "" : "es")}.";
    }
}
