using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MemoryScanner.Core;
using MemoryScanner.Sources;
using Microsoft.Win32;
using ScanType = MemoryScanner.Core.ValueType;

namespace MemoryScanner.App;

public partial class GuidedWindow : Window
{
    private readonly ObservableCollection<CaptureRow> _captures = [];
    private readonly ObservableCollection<string> _timeline = [];
    private CancellationTokenSource? _running;

    public GuidedRun? Completed { get; private set; }

    public GuidedWindow(ScanOptions options)
    {
        InitializeComponent();
        Captures.ItemsSource = _captures;
        Timeline.ItemsSource = _timeline;
        TypeBox.ItemsSource = Enum.GetValues<ScanType>().Where(ValueTypes.IsNumeric).ToArray();
        TypeBox.SelectedItem = ValueTypes.IsNumeric(options.Type) ? options.Type : ScanType.Int32;
        OrderBox.SelectedIndex = options.LittleEndian ? 0 : 1;
        AlignedBox.IsChecked = options.Aligned;
        RunStatus.Text = "Choose captures, or try the three-capture demo.";
        Refresh();
        Closing += (_, args) =>
        {
            if (_running is null) return;
            args.Cancel = true;
            _running.Cancel();
        };
    }

    private void ChooseClick(object sender, RoutedEventArgs e)
    {
        var files = new OpenFileDialog
        {
            Filter = "Raw snapshots|*.bin;*.raw;*.mem|All files|*.*",
            Multiselect = true
        };
        if (files.ShowDialog(this) != true) return;
        if (files.FileNames.Length + _captures.Count > GuidedScan.MaxCaptures)
        {
            RunStatus.Text = $"Choose up to {GuidedScan.MaxCaptures} captures per run.";
            return;
        }
        foreach (var path in files.FileNames.Order(StringComparer.OrdinalIgnoreCase))
            _captures.Add(new CaptureRow(Path.GetFileName(path), new RawFileSource(path),
                _captures.Count == 0 ? "Unknown" : "Changed"));
        RunStatus.Text = "Edit the expected values or comparisons before running.";
        Refresh();
    }

    private async void DemoClick(object sender, RoutedEventArgs e)
    {
        _captures.Clear();
        string[] expectations = ["100", "Decreased", "62"];
        for (var index = 0; index < expectations.Length; index++)
            _captures.Add(new CaptureRow($"Smart Scan demo {index + 1}", new GuidedDemoSource(index + 1), expectations[index]));
        TypeBox.SelectedItem = ScanType.Int32;
        OrderBox.SelectedIndex = 0;
        AlignedBox.IsChecked = true;
        await RunAsync();
    }

    private void UpClick(object sender, RoutedEventArgs e) => Move(-1);
    private void DownClick(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int direction)
    {
        var index = Captures.SelectedIndex;
        var target = index + direction;
        if (index < 0 || target < 0 || target >= _captures.Count) return;
        _captures.Move(index, target);
        Captures.SelectedIndex = target;
        Refresh();
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (Captures.SelectedItem is CaptureRow row) _captures.Remove(row);
        Refresh();
    }

    private async void RunClick(object sender, RoutedEventArgs e) => await RunAsync();

    private async Task RunAsync()
    {
        Captures.CommitEdit(DataGridEditingUnit.Cell, true);
        Captures.CommitEdit(DataGridEditingUnit.Row, true);
        if (_running is not null || TypeBox.SelectedItem is not ScanType type) return;
        var captures = _captures.Select(row => new GuidedStep(row.Source, row.Expectation)).ToArray();
        var options = new ScanOptions(type, OrderBox.SelectedIndex == 0, AlignedBox.IsChecked == true);
        using var run = new CancellationTokenSource();
        _running = run;
        Completed = null;
        _timeline.Clear();
        RunStatus.Text = "Comparing saved captures…";
        Refresh();

        try
        {
            var progress = new Progress<GuidedProgress>(step =>
            {
                _timeline.Add($"{step.Capture}. {step.Mode} · {step.Remaining:N0} of {step.Examined:N0} offsets remain");
                Timeline.ScrollIntoView(_timeline[^1]);
            });
            Completed = await Task.Run(() => GuidedScan.RunAsync(captures, options, progress, run.Token), run.Token);
            RunStatus.Text = Completed.Result.Count == 1
                ? "1 candidate remains. Compare another capture to confirm it."
                : $"{Completed.Result.Count:N0} candidates remain.";
        }
        catch (OperationCanceledException) { RunStatus.Text = "Smart Scan canceled."; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            RunStatus.Text = error.Message;
        }
        finally
        {
            _running = null;
            Refresh();
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => _running?.Cancel();

    private void ShowClick(object sender, RoutedEventArgs e)
    {
        if (Completed is not null) DialogResult = true;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (ShowButton is null) return;
        var idle = _running is null;
        var selected = Captures.SelectedIndex;
        ChooseButton.IsEnabled = DemoRun.IsEnabled = TypeBox.IsEnabled = OrderBox.IsEnabled =
            AlignedBox.IsEnabled = Captures.IsEnabled = idle;
        UpButton.IsEnabled = idle && selected > 0;
        DownButton.IsEnabled = idle && selected >= 0 && selected < _captures.Count - 1;
        RemoveButton.IsEnabled = idle && selected >= 0;
        RunButton.IsEnabled = idle && _captures.Count >= 2;
        CancelRun.IsEnabled = !idle;
        ShowButton.IsEnabled = idle && Completed is not null;
    }

    public sealed class CaptureRow(string name, ISnapshotSource source, string expectation)
    {
        public string Name { get; } = name;
        public ISnapshotSource Source { get; } = source;
        public string Expectation { get; set; } = expectation;
    }
}
