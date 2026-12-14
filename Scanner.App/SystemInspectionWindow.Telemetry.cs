using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MemoryScanner.Core;
using Microsoft.Win32;

namespace MemoryScanner.App;

public partial class SystemInspectionWindow
{
    private TelemetrySample? _telemetry;
    private TelemetrySample? _baseline;
    private bool _capturingTelemetry;
    private bool _exportingTelemetry;

    private void InitializeTelemetry(IEnumerable<ISystemTelemetryProvider> providers)
    {
        TelemetrySource.ItemsSource = providers;
        TelemetrySource.SelectedIndex = 0;
    }

    private void TelemetrySourceChanged(object sender, SelectionChangedEventArgs e)
    {
        _telemetry = null;
        _baseline = null;
        if (TelemetryGrid is not null) ShowTelemetry();
    }

    private async void CaptureTelemetryClick(object sender, RoutedEventArgs e)
    {
        if (_capturingTelemetry || TelemetrySource.SelectedItem is not ISystemTelemetryProvider provider) return;
        _capturingTelemetry = true;
        UpdateTelemetryControls();
        try
        {
            _telemetry = await provider.CaptureAsync();
            ShowTelemetry();
        }
        catch (Exception error) when (error is Win32Exception or IOException or OverflowException)
        {
            TelemetryStatus.Text = $"Could not capture a sample. {error.Message}";
        }
        finally
        {
            _capturingTelemetry = false;
            UpdateTelemetryControls();
        }
    }

    private void SetTelemetryBaselineClick(object sender, RoutedEventArgs e)
    {
        _baseline = _telemetry;
        ShowTelemetry();
    }

    private void ClearTelemetryBaselineClick(object sender, RoutedEventArgs e)
    {
        _baseline = null;
        ShowTelemetry();
    }

    private void ShowTelemetry()
    {
        TelemetryGrid.ItemsSource = _telemetry is null ? null : TelemetryComparison.Compare(_telemetry, _baseline);
        TelemetryStatus.Text = _telemetry is null
            ? "Capture a system-wide sample. Set a baseline to compare another sample later."
            : $"Sample captured at {_telemetry.CapturedAt.ToLocalTime():HH:mm:ss}." +
              (_baseline is null ? "" : $" Baseline captured at {_baseline.CapturedAt.ToLocalTime():HH:mm:ss}.");
        UpdateTelemetryControls();
    }

    private void UpdateTelemetryControls()
    {
        TelemetrySource.IsEnabled = !_capturingTelemetry;
        CaptureTelemetry.IsEnabled = !_capturingTelemetry && TelemetrySource.SelectedItem is ISystemTelemetryProvider;
        SetTelemetryBaseline.IsEnabled = !_capturingTelemetry && _telemetry is not null;
        ClearTelemetryBaseline.IsEnabled = !_capturingTelemetry && _baseline is not null;
        ExportTelemetry.IsEnabled = !_capturingTelemetry && !_exportingTelemetry && _telemetry is not null;
    }

    private async void ExportTelemetryClick(object sender, RoutedEventArgs e)
    {
        if (_exportingTelemetry || _telemetry is not TelemetrySample sample) return;
        var dialog = new SaveFileDialog { Filter = "Telemetry report|*.json", FileName = "system-telemetry.json" };
        if (dialog.ShowDialog(this) != true) return;
        var report = new { SchemaVersion = 1, Sample = sample, Baseline = _baseline };
        _exportingTelemetry = true;
        UpdateTelemetryControls();
        try
        {
            await File.WriteAllTextAsync(dialog.FileName, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            TelemetryStatus.Text = $"Exported {dialog.FileName}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TelemetryStatus.Text = $"Could not export telemetry. {error.Message}";
        }
        finally
        {
            _exportingTelemetry = false;
            UpdateTelemetryControls();
        }
    }
}
