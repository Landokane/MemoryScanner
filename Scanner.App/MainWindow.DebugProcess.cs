using System.Windows;
using MemoryScanner.Sources;
using Microsoft.Win32;

namespace MemoryScanner.App;

public partial class MainWindow
{
    private DebugProcessSource? _debugProcess;

    private async void AttachDebugClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        var dialog = new OpenFileDialog { Title = "Attach to a debug snapshot feed", Filter = "MemoryScanner debug feed|*.msnap" };
        if (dialog.ShowDialog(this) == true) await AttachDebugProcessAsync(dialog.FileName);
    }

    internal Task AttachDebugProcessAsync(string path) => RunAsync("Reading the debug feed.", async cancellation =>
    {
        var source = new DebugProcessSource(path);
        var snapshot = await source.ReadAsync(cancellation);
        _debugProcess = source;
        _demoStep = 0;
        SetSnapshot(snapshot, true);
        ShowStatus($"Attached to debug feed for PID {source.ProcessId}. Run First Scan, then capture again before Next Scan.");
    });

    private async void CaptureDebugClick(object sender, RoutedEventArgs e)
    {
        if (_debugProcess is not DebugProcessSource source) return;
        await RunAsync("Reading the latest debug snapshot.", async cancellation =>
        {
            var snapshot = await source.ReadAsync(cancellation);
            SetSnapshot(snapshot, false);
        });
    }

    private void DetachDebugClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        _debugProcess = null;
        UpdateButtons();
        ShowStatus("Detached. The last debug capture is still available.");
    }
}
