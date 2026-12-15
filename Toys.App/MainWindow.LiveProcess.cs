using System.Globalization;
using System.Windows;
using Toys.Core;
using Toys.Core.Live;
using Toys.Sources;
using ScanType = Toys.Core.ValueType;

namespace Toys.App;

/// <summary>
/// Attaching to a running process: reading its memory as if it were a saved capture, taking a new
/// reading when the target changes, and writing a value back into it. Only the target process is
/// touched. Nothing is written to any file, and no code is injected into the target.
/// </summary>
public partial class MainWindow
{
    private ProcessSession? _liveSession;
    private LiveProcessSource? _liveSource;

    /// <summary>The process the app is attached to, or null when it is not attached to one.</summary>
    private ProcessSession? LiveSession => _liveSession;

    private async void AttachProcessClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        var picker = new ProcessPickerWindow { Owner = this };
        if (picker.ShowDialog() != true || picker.Selected is null) return;
        await AttachProcessAsync(picker.Selected, picker.AllowWrite);
    }

    /// <summary>Opens a process and takes the first reading of its memory.</summary>
    internal async Task AttachProcessAsync(ProcessInfo process, bool allowWrite) => await RunAsync(
        allowWrite ? $"Opening {process.Name} for reading and writing…" : $"Opening {process.Name} for reading…", async cancellation =>
        {
            var session = ProcessSession.Attach(process.Id, allowWrite);
            var source = new LiveProcessSource(session);
            var snapshot = await source.ReadAsync(cancellation);

            _liveSession?.Dispose();
            _liveSession = session;
            _liveSource = source;
            _debugProcess = null;
            _demoStep = 0;
            SetSnapshot(snapshot, true);

            var modules = session.Modules.Count;
            ShowStatus($"Attached to {session.Name} ({session.ProcessId}) with {modules:N0} module{(modules == 1 ? "" : "s")}. " +
                $"{(allowWrite ? "Writing is allowed." : "Reading only.")} Run First Scan, then Capture again before Next Scan.");
        });

    /// <summary>Takes a new reading of the attached process, so the next comparison sees what changed.</summary>
    private async void CaptureLiveClick(object sender, RoutedEventArgs e)
    {
        if (_liveSource is not LiveProcessSource source) return;
        await RunAsync("Reading the process memory again.", async cancellation =>
        {
            var snapshot = await source.ReadAsync(cancellation);
            SetSnapshot(snapshot, false);
            ShowStatus($"Read {snapshot.Bytes.Length:N0} bytes from {_liveSession?.Name} again. Run Next Scan to compare.");
        });
    }

    private void DetachLiveClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        DetachLive();
        ShowStatus("Detached. The last capture is still available, but it is no longer a live one.");
    }

    /// <summary>Closes the handle on the attached process.</summary>
    private void DetachLive()
    {
        _liveSession?.Dispose();
        _liveSession = null;
        _liveSource = null;
        UpdateButtons();
    }

    /// <summary>
    /// Writes a value into the attached process at an address in the open capture.
    /// The value is checked against the type first, so a number that does not fit is refused before anything is written.
    /// </summary>
    private void WriteLiveValue(ulong address, ScanType type, bool littleEndian, int length, string currentValue)
    {
        if (_liveSession is null)
        {
            ShowStatus("Attach to a process first, with writing allowed, before changing a value.", error: true);
            return;
        }
        if (!_liveSession.CanWrite)
        {
            ShowStatus("This process was opened for reading only. Detach and attach again with writing allowed.", error: true);
            return;
        }

        var typeText = ValueTypes.IsPattern(type) ? $"{ValueTypes.Label(type)} ({length} bytes)" : ValueTypes.Label(type);
        var dialog = new WriteValueWindow(address, typeText, currentValue, canLift: true) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        try
        {
            var bytes = ProcessWriter.Encode(type, littleEndian, dialog.Value);
            var written = dialog.LiftProtection
                ? _liveSession.WriteAtUnprotected(address, bytes)
                : _liveSession.WriteAt(address, bytes);
            ShowStatus($"Wrote {written} byte{(written == 1 ? "" : "s")} to 0x{address:X} in {_liveSession.Name}.");
        }
        catch (ProcessAccessException error)
        {
            ShowStatus($"The write to 0x{address:X} was refused. {error.ErrorText}".Trim(), error: true);
        }
        catch (ArgumentException error)
        {
            ShowStatus(error.Message, error: true);
        }
    }

    /// <summary>Writes to the address of a saved row, using the row's own type and byte order.</summary>
    private void WriteSavedRow(SavedRow row)
    {
        if (_snapshot is null) return;
        var entry = row.Entry;
        var address = _snapshot.AddressAt(entry.FileOffset);
        WriteLiveValue(address, entry.Type, entry.LittleEndian, entry.Length, row.Value);
    }

    /// <summary>Writes to the address of a selected result row.</summary>
    private void WriteMatchRow(ScanMatch match)
    {
        if (_snapshot is null) return;
        var type = _result?.Options.Type ?? ScanType.Int32;
        if (type == ScanType.All && !ValueTypes.TryParse(match.Type, out type)) type = ScanType.Int32;
        var address = NumericText.Address(match.Address);
        WriteLiveValue(address, type, _result?.Options.LittleEndian ?? true, _result?.PatternLength ?? 0, match.Current);
    }

    /// <summary>Writes a new value at the selected result row's address.</summary>
    private void WriteMatchClick(object sender, RoutedEventArgs e)
    {
        if (Matches.SelectedItem is not ScanMatch match) return;
        WriteMatchRow(match);
    }

    /// <summary>Writes a new value at the selected saved address.</summary>
    private void WriteSavedClick(object sender, RoutedEventArgs e)
    {
        if (SavedGrid.SelectedItem is not SavedRow row) return;
        WriteSavedRow(row);
    }

    /// <summary>The text shown for the attached process, or an empty string when nothing is attached.</summary>
    private string LiveProcessText => _liveSession is null ? "" : $"{_liveSession.Name} ({_liveSession.ProcessId})";
}
