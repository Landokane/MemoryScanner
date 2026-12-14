using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MemoryScanner.Core;
using Microsoft.Win32;

namespace MemoryScanner.App;

public partial class SystemInspectionWindow : Window
{
    public sealed record DriverRow(string? Name, string? DisplayName, string? State, string? StartMode, string? PathName)
    {
        public bool IsRunning => string.Equals(State, "Running", StringComparison.OrdinalIgnoreCase);
    }

    private readonly Func<string, Task> _inspectFile;
    private string? _dumpPath;
    private bool _dumpBusy;
    private bool _driverStatesAvailable;

    public SystemInspectionWindow(Func<string, Task> inspectFile)
    {
        _inspectFile = inspectFile;
        InitializeComponent();
        InitializeTelemetry([new WindowsKernelTelemetry()]);
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (!RefreshDrivers.IsEnabled) return;
        RefreshDrivers.IsEnabled = false;
        DriverStatus.Text = "Reading Windows driver services...";
        try
        {
            DriverRow[] rows;
            try
            {
                rows = await ReadDriversAsync();
                _driverStatesAvailable = true;
            }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or JsonException or OperationCanceledException)
            {
                rows = await Task.Run(ReadConfiguredDrivers);
                _driverStatesAvailable = false;
                RunningOnly.IsChecked = false;
            }
            RunningOnly.IsEnabled = _driverStatesAvailable;
            Drivers.ItemsSource = rows.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            ApplyFilter();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception or JsonException or OperationCanceledException)
        {
            DriverStatus.Text = error is OperationCanceledException ? "Windows did not return the inventory in time." : error.Message;
        }
        finally
        {
            RefreshDrivers.IsEnabled = true;
        }
    }


    private static DriverRow[] ReadConfiguredDrivers()
    {
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services")
            ?? throw new IOException("Windows driver service configuration is unavailable.");
        var rows = new List<DriverRow>();
        foreach (var name in services.GetSubKeyNames())
        {
            try
            {
                using var service = services.OpenSubKey(name);
                if (service?.GetValue("Type") is not int type || (type & 3) == 0) continue;
                var start = service.GetValue("Start") switch
                {
                    0 => "Boot", 1 => "System", 2 => "Auto", 3 => "Manual", 4 => "Disabled", _ => "Unknown"
                };
                rows.Add(new(name, service.GetValue("DisplayName") as string ?? name, "Unknown", start,
                    service.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string));
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Other accessible drivers can still be listed.
            }
        }
        return rows.ToArray();
    }

    private static async Task<DriverRow[]> ReadDriversAsync()
    {
        var script = "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
            "$rows=@(Get-CimInstance -ClassName Win32_SystemDriver | Select-Object Name,DisplayName,State,StartMode,PathName); " +
            "ConvertTo-Json -InputObject $rows -Compress";
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Windows PowerShell could not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(output, errors);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw;
        }
        if (process.ExitCode != 0) throw new IOException($"Driver inventory query failed. {(await errors).Trim()}");
        return JsonSerializer.Deserialize<DriverRow[]>(await output) ?? [];
    }

    private void FilterChanged(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (Drivers?.ItemsSource is not DriverRow[] rows) return;
        var filter = DriverFilter.Text.Trim();
        var onlyRunning = RunningOnly.IsChecked == true;
        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(rows);
        view.Filter = item => item is DriverRow row && (!onlyRunning || row.IsRunning) &&
            (filter.Length == 0 || Contains(row.Name, filter) || Contains(row.DisplayName, filter) ||
             Contains(row.State, filter) || Contains(row.PathName, filter));
        DriverStatus.Text = $"{view.Count:N0} of {rows.Length:N0} driver services shown." +
            (_driverStatesAvailable ? "" : " Showing configured drivers. Running state is unavailable.");
    }

    private static bool Contains(string? value, string filter) =>
        value?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;

    private void DriverSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        InspectDriver.IsEnabled = Drivers.SelectedItem is DriverRow row && !string.IsNullOrWhiteSpace(row.PathName);

    private async void InspectClick(object sender, RoutedEventArgs e)
    {
        if (Drivers.SelectedItem is not DriverRow row) return;
        var path = ResolveDriverPath(row.PathName ?? "", Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (path is null || !File.Exists(path))
        {
            DriverStatus.Text = "The configured path could not be resolved to a local .sys file.";
            return;
        }
        await _inspectFile(path);
    }

    public static string? ResolveDriverPath(string configured, string windowsDirectory)
    {
        var value = Environment.ExpandEnvironmentVariables(configured.Trim());
        const string systemRoot = @"\SystemRoot\";
        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            if (end < 0) return null;
            value = value[1..end];
        }
        else
        {
            var ending = System.Text.RegularExpressions.Regex.Match(value, @"\.sys(?=\s|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (!ending.Success) return null;
            value = value[..(ending.Index + ending.Length)];
        }

        if (value.StartsWith(@"\??\", StringComparison.Ordinal)) value = value[4..];
        if (value.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase))
            value = Path.Combine(windowsDirectory, value[systemRoot.Length..]);
        else if (value.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
            value = Path.Combine(windowsDirectory, value);

        return value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\' &&
            value.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) ? value : null;
    }

    private async void OpenDumpClick(object sender, RoutedEventArgs e)
    {
        if (_dumpBusy) return;
        var dialog = new OpenFileDialog { Filter = "Windows dumps|*.dmp;*.mdmp|All files|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        SetDumpBusy(true);
        _dumpPath = null;
        DumpInfo.Clear();
        DumpBytes.Clear();
        try
        {
            var summary = await OfflineDump.ReadSummaryAsync(dialog.FileName);
            var properties = new List<string>
            {
                $"File           {Path.GetFileName(dialog.FileName)}", $"Format         {summary.Format}",
                $"File size      {summary.FileSize:N0} bytes", $"Header         {summary.HeaderVersion}" +
                    (summary.HeaderRevision is uint revision ? $".{revision}" : "")
            };
            if (summary.BugCheck is uint code)
            {
                properties.Add($"Architecture   {summary.Architecture}");
                properties.Add($"Processors     {summary.Processors}");
                properties.Add($"Bug check      0x{code:X8}");
                for (var index = 0; index < summary.Parameters.Length; index++)
                    properties.Add($"Parameter {index + 1}    0x{summary.Parameters[index]:X}");
            }
            if (summary.Streams is uint streams) properties.Add($"Streams        {streams:N0}");
            DumpInfo.Text = string.Join(Environment.NewLine, properties);
            _dumpPath = dialog.FileName;
            DumpOffset.Text = "0x0";
            await ShowBytesAsync();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            DumpStatus.Text = error.Message;
        }
        finally { SetDumpBusy(false); }
    }

    private async void ViewBytesClick(object sender, RoutedEventArgs e)
    {
        if (_dumpBusy) return;
        SetDumpBusy(true);
        try { await ShowBytesAsync(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            DumpStatus.Text = error.Message;
        }
        finally { SetDumpBusy(false); }
    }

    private async Task ShowBytesAsync()
    {
        if (_dumpPath is not string path) return;
        var offset = NumericText.Address(DumpOffset.Text);
        DumpBytes.Text = await OfflineDump.ReadPreviewAsync(path, offset);
        DumpStatus.Text = $"Raw file bytes from offset 0x{offset:X}.";
    }

    private void SetDumpBusy(bool busy)
    {
        _dumpBusy = busy;
        OpenDump.IsEnabled = !busy;
        ViewBytes.IsEnabled = !busy && _dumpPath is not null;
    }
}
