using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using MemoryScanner.Core;
using MemoryScanner.Sources;
using Microsoft.Win32;
using ScanType = MemoryScanner.Core.ValueType;

namespace MemoryScanner.App;

/// <summary>Analysis tools and raw-copy editing for saved captures.</summary>
public partial class CaptureToolsWindow : Window
{
    /// <summary>One editable field in the structure table.</summary>
    public sealed class StructRow(StructField field) : INotifyPropertyChanged
    {
        private string _value = "";
        private string _note = "";
        private string _fileOffset = "";
        public StructField Field { get; private set; } = field;
        public string OffsetText => $"+0x{Field.Offset:X}";
        public string FileOffset { get => _fileOffset; private set { _fileOffset = value; Changed(nameof(FileOffset)); } }
        public string Name { get => Field.Name; set { Field = StructureView.Validate(Field with { Name = value ?? "" }); Changed(nameof(Name)); } }
        public ScanType Type
        {
            get => Field.Type;
            set { Field = StructureView.Validate(Field with { Type = value }); Changed(nameof(Type)); Changed(nameof(Length)); }
        }
        public int Length { get => Field.Length; set { Field = StructureView.Validate(Field with { Length = value }); Changed(nameof(Length)); } }
        public bool Hex { get => Field.Hex; set { Field = Field with { Hex = value }; Changed(nameof(Hex)); } }
        public string Value { get => _value; private set { _value = value; Changed(nameof(Value)); } }
        public string Note { get => _note; private set { _note = value; Changed(nameof(Note)); } }

        public void Refresh(Snapshot snapshot, int baseOffset, bool littleEndian)
        {
            FileOffset = $"0x{(long)baseOffset + Field.Offset:X}";
            Value = StructureView.Read(snapshot, baseOffset, Field, littleEndian);
            Note = StructureView.Note(snapshot, baseOffset, Field, littleEndian);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly Snapshot _snapshot;
    private readonly Snapshot? _previous;
    private readonly IReadOnlyList<SavedAddress> _saved;
    private readonly Action<SavedAddress> _addSaved;
    private readonly HexDocument _hex;
    private readonly ObservableCollection<Snapshot> _captures = [];
    private const long MaxTimelineBytes = 4L * 1024 * 1024 * 1024;
    private readonly ObservableCollection<StructRow> _fields = [];
    private ChangeMap? _map;
    private IReadOnlyList<TimelineRow>? _timeline;
    private int _structBase;

    public CaptureToolsWindow(Snapshot snapshot, Snapshot? previous, IReadOnlyList<SavedAddress> saved, bool littleEndian,
        int startOffset, Action<SavedAddress> addSaved, string tab = "Hex")
    {
        InitializeComponent();
        _snapshot = snapshot;
        _previous = previous;
        _saved = saved;
        _addSaved = addSaved;
        _hex = new HexDocument(snapshot, previous, saved);
        CaptureInfo.Text = $"{snapshot.Name} · {snapshot.Bytes.Length:N0} bytes · starts at 0x{snapshot.Start:X}" +
            (previous is null ? "" : $" · previous capture: {previous.Name}");
        HexList.ItemsSource = _hex;
        UsePreviousButton.IsEnabled = previous is not null;
        if (previous is null) UsePreviousButton.ToolTip = "Run a Next Scan first, or compare with a capture file.";

        if (previous is not null) _captures.Add(previous);
        _captures.Add(snapshot);
        CaptureList.ItemsSource = _captures;

        FieldTypeColumn.ItemsSource = Enum.GetValues<ScanType>().Where(type => type != ScanType.All).ToArray();
        FieldGrid.ItemsSource = _fields;
        StructBigEndian.IsChecked = !littleEndian;
        StructOffset.Text = $"0x{startOffset:X}";

        PreviewKeyDown += WindowKeyDown;
        Loaded += (_, _) =>
        {
            GoTo(startOffset);
            if (previous is not null) ShowMap(previous);
            PtrTarget.Text = $"0x{snapshot.Start + (ulong)startOffset:X}";
            Tabs.SelectedItem = tab switch { "Heat" => HeatTab, "Timeline" => TimelineTab, "Struct" => StructTab, "Pointer" => PointerTab, _ => HexTab };
        };
        Status.Text = "Tools work on saved captures. Edit copy exports a new file.";
    }

    private bool LittleEndian => StructBigEndian.IsChecked != true;

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.G && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Tabs.SelectedItem = HexTab;
            GoBox.Focus();
            GoBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F3 && FindBox.Text.Length > 0)
        {
            Find(Keyboard.Modifiers != ModifierKeys.Shift);
            e.Handled = true;
        }
    }


    private void EditUseHexClick(object sender, RoutedEventArgs e) =>
        EditFillOffset.Text = $"0x{SelectedHexOffset:X}";

    private async void EditSaveClick(object sender, RoutedEventArgs e)
    {
        SnapshotCopyEdit edit;
        try
        {
            edit = new SnapshotCopyEdit(_snapshot, NumericText.Address(EditFillOffset.Text),
                NumericText.Address(EditFillLength.Text), EditFillPattern.Text, NumericText.Address(EditAppendKiB.Text));
        }
        catch (ArgumentException error)
        {
            Status.Text = error.Message;
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = "Raw snapshot|*.bin",
            DefaultExt = ".bin",
            FileName = "snapshot-edited.bin",
            OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true) return;

        EditSaveButton.IsEnabled = false;
        Status.Text = $"Saving {edit.OutputLength:N0} bytes to a new file.";
        try
        {
            await edit.SaveNewAsync(dialog.FileName);
            Status.Text = $"Saved {edit.OutputLength:N0} bytes to {dialog.FileName}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status.Text = $"Could not save a new copy. {error.Message}";
        }
        finally
        {
            EditSaveButton.IsEnabled = true;
        }
    }

    // ---------- Hex view ----------

    private int SelectedHexOffset => HexList.SelectedItem is HexLine line ? line.Offset : 0;

    private void GoTo(int offset)
    {
        var line = _hex[_hex.LineOf(offset)];
        Tabs.SelectedItem = HexTab;
        HexList.SelectedItem = line;
        HexList.UpdateLayout();
        HexList.ScrollIntoView(line);
        if (HexList.ItemContainerGenerator.ContainerFromItem(line) is ListBoxItem item) item.Focus();
    }

    private void GoClick(object sender, RoutedEventArgs e) => Go();

    private void GoKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Go();
    }

    private void Go()
    {
        try
        {
            var offset = _hex.Resolve(GoBox.Text, GoKind.SelectedIndex == 1);
            GoTo(offset);
            Status.Text = $"File offset 0x{offset:X} is on the selected line.";
        }
        catch (ArgumentException error) { Status.Text = error.Message; }
    }

    private void HexSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HexList.SelectedItem is HexLine line && line.HasMarks) Status.Text = $"Saved here: {line.Marks}";
    }

    private ScanType FindType => FindKind.SelectedIndex switch { 1 => ScanType.Utf16Text, 2 => ScanType.ByteArray, _ => ScanType.Text };
    private int _lastFind = -1;

    private void FindNextClick(object sender, RoutedEventArgs e) => Find(true);
    private void FindPreviousClick(object sender, RoutedEventArgs e) => Find(false);

    private void FindKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Find(Keyboard.Modifiers != ModifierKeys.Shift);
    }

    private void Find(bool forward)
    {
        try
        {
            var from = _lastFind >= 0 && _hex.LineOf(_lastFind) == _hex.LineOf(SelectedHexOffset) ? _lastFind
                : forward ? SelectedHexOffset - 1 : SelectedHexOffset;
            var found = _hex.Find(FindType, FindBox.Text, FindCase.IsChecked == true, from, forward);
            if (found is not int offset) { Status.Text = "Not found anywhere in this capture."; return; }
            _lastFind = offset;
            GoTo(offset);
            FindBox.Focus();
            Status.Text = $"Found at file offset 0x{offset:X} (address 0x{_snapshot.Start + (ulong)offset:X}).";
        }
        catch (ArgumentException error) { Status.Text = error.Message; }
    }

    // ---------- Change heatmap ----------

    private async void CompareFileClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Raw snapshots|*.bin;*.raw;*.mem|All files|*.*", Title = "Pick a capture to compare with" };
        if (dialog.ShowDialog(this) != true) return;
        try { ShowMap(await new RawFileSource(dialog.FileName).ReadAsync()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        { Status.Text = error.Message; }
    }

    private void UsePreviousClick(object sender, RoutedEventArgs e)
    {
        if (_previous is not null) ShowMap(_previous);
    }

    private void ShowMap(Snapshot other)
    {
        _map = ChangeMap.Build(other, _snapshot, buckets: 1024);
        HeatSummary.Text = $"{other.Name} → {_snapshot.Name}: {_map.Summary}";
        HeatEnd.Text = $"0x{_map.Length:X}";
        RegionGrid.ItemsSource = _map.Regions;

        var width = _map.Buckets.Length;
        var pixels = new byte[width * 4];
        var peak = Math.Max(1, _map.Buckets.Max());
        for (var i = 0; i < width; i++)
        {
            var count = _map.Buckets[i];
            // Log scale so a single changed byte still shows; unchanged areas stay dark green.
            var heat = count == 0 ? 0 : 0.25 + 0.75 * Math.Log(1 + count) / Math.Log(1 + peak);
            var (r, g, b) = count == 0 ? (24, 42, 35) : ((int)(90 + 165 * heat), (int)(70 + 120 * heat * heat), 30);
            pixels[i * 4] = (byte)b; pixels[i * 4 + 1] = (byte)g; pixels[i * 4 + 2] = (byte)r; pixels[i * 4 + 3] = 255;
        }
        var bitmap = new WriteableBitmap(width, 1, 96, 96, PixelFormats.Bgra32, null);
        bitmap.WritePixels(new Int32Rect(0, 0, width, 1), pixels, width * 4, 0);
        HeatImage.Source = bitmap;
        Status.Text = _map.ChangedBytes == 0 ? "No differences." : "Click the strip or double-click a region to jump there in the hex view.";
    }

    private int? HeatOffset(MouseEventArgs e)
    {
        if (_map is null || HeatImage.ActualWidth <= 0) return null;
        var fraction = Math.Clamp(e.GetPosition(HeatImage).X / HeatImage.ActualWidth, 0, 0.999999);
        var bucket = (int)(fraction * _map.Buckets.Length);
        return Math.Min(bucket * _map.BucketSize, _map.Length - 1);
    }

    private void HeatMouseMove(object sender, MouseEventArgs e)
    {
        if (_map is null || HeatOffset(e) is not int offset) return;
        var bucket = offset / _map.BucketSize;
        HeatImage.ToolTip = $"0x{offset:X} – 0x{Math.Min(_map.Length, offset + _map.BucketSize) - 1:X}: {_map.Buckets[bucket]:N0} changed bytes";
    }

    private void HeatClick(object sender, MouseButtonEventArgs e)
    {
        if (_map is null || HeatOffset(e) is not int offset) return;
        // Jump to the first change in that segment when there is one.
        var region = _map.Regions.FirstOrDefault(r => r.Offset + r.Length > offset && r.Offset < offset + _map.BucketSize);
        GoTo(region?.Offset ?? offset);
    }

    private void RegionDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RegionGrid.SelectedItem is ChangedRegion region) GoTo(region.Offset);
    }

    // ---------- Pointer paths ----------

    private System.Threading.CancellationTokenSource? _ptrCts;

    private void PtrUseHexClick(object sender, RoutedEventArgs e) =>
        PtrTarget.Text = $"0x{_snapshot.Start + (ulong)SelectedHexOffset:X}";

    private void PtrTargetKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { PtrFindClick(sender, e); e.Handled = true; }
    }

    private ulong ParsePointerTarget()
    {
        if (string.IsNullOrWhiteSpace(PtrTarget.Text))
            throw new ArgumentException("Enter the target address to find pointers to.");
        var number = NumericText.Address(PtrTarget.Text);
        // Accept a bare file offset as a convenience, the way the hex view's Go box does.
        if (number < _snapshot.Start && number < (ulong)_snapshot.Bytes.Length) number += _snapshot.Start;
        return number;
    }

    private async void PtrFindClick(object sender, RoutedEventArgs e)
    {
        if (_ptrCts is not null) return;
        PointerScanOptions options;
        ulong target;
        try
        {
            target = ParsePointerTarget();
            var size = PtrSize.SelectedIndex == 1 ? 4 : 8;
            var align = PtrAlign.SelectedIndex switch { 0 => 1, 2 => 8, _ => 4 };
            var maxOffset = NumericText.Address(string.IsNullOrWhiteSpace(PtrMaxOffset.Text) ? "0x800" : PtrMaxOffset.Text);
            if (maxOffset > PointerScanOptions.OffsetLimit) throw new ArgumentException($"The largest offset is 0 to 0x{PointerScanOptions.OffsetLimit:X}.");
            if (!int.TryParse(PtrDepth.Text.Trim(), out var depth)) throw new ArgumentException("Depth is a whole number of levels.");
            ulong? from = string.IsNullOrWhiteSpace(PtrStaticFrom.Text) ? null : NumericText.Address(PtrStaticFrom.Text);
            ulong? to = string.IsNullOrWhiteSpace(PtrStaticTo.Text) ? null : NumericText.Address(PtrStaticTo.Text);
            options = new PointerScanOptions(size, (int)maxOffset, depth, align, from, to);
        }
        catch (ArgumentException error) { Status.Text = error.Message; PtrSummary.Text = error.Message; return; }

        _ptrCts = new System.Threading.CancellationTokenSource();
        var token = _ptrCts.Token;
        var snapshot = _snapshot;
        PtrFindButton.IsEnabled = false;
        PtrCancelButton.IsEnabled = true;
        PtrGrid.ItemsSource = null;
        PtrSummary.Text = "Scanning the capture for pointer chains…";
        try
        {
            var paths = await Task.Run(() => PointerScan.Find(snapshot, target, options, token), token);
            PtrGrid.ItemsSource = paths;
            PtrSummary.Text = paths.Count == 0
                ? $"No pointer chains reach 0x{target:X} within those limits. Try a larger max offset or more depth."
                : $"{paths.Count:N0} path{(paths.Count == 1 ? "" : "s")} to 0x{target:X}" +
                  (paths.Count >= options.MaxResults ? $" (first {options.MaxResults:N0})" : "") +
                  ". Double-click a row to jump to its base; right-click to copy the expression.";
            Status.Text = "The pointer scan only reads the saved capture.";
        }
        catch (OperationCanceledException) { PtrSummary.Text = "Stopped."; }
        catch (ArgumentException error) { PtrSummary.Text = error.Message; }
        finally
        {
            _ptrCts.Dispose();
            _ptrCts = null;
            PtrFindButton.IsEnabled = true;
            PtrCancelButton.IsEnabled = false;
        }
    }

    private void PtrCancelClick(object sender, RoutedEventArgs e) => _ptrCts?.Cancel();

    private void PtrDoubleClick(object sender, MouseButtonEventArgs e) => PtrGoBase();
    private void PtrGoBaseClick(object sender, RoutedEventArgs e) => PtrGoBase();

    private void PtrGoBase()
    {
        if (PtrGrid.SelectedItem is not PointerPath path) return;
        if (path.Base < _snapshot.Start || path.Base - _snapshot.Start >= (ulong)_snapshot.Bytes.Length)
        {
            Status.Text = "That base is outside this capture.";
            return;
        }
        GoTo((int)(path.Base - _snapshot.Start));
    }

    private void PtrCopyClick(object sender, RoutedEventArgs e)
    {
        if (PtrGrid.SelectedItem is not PointerPath path) return;
        try { Clipboard.SetText(path.Expression); Status.Text = "Copied: " + path.Expression; }
        catch (System.Runtime.InteropServices.ExternalException) { Status.Text = "The clipboard is busy. Try again."; }
    }

    // ---------- Value timeline ----------

    private async void AddCapturesClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Raw snapshots|*.bin;*.raw;*.mem|All files|*.*", Multiselect = true, Title = "Add captures (oldest first)" };
        if (dialog.ShowDialog(this) != true) return;
        var added = 0;
        foreach (var file in dialog.FileNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            if (_captures.Count >= ValueTimeline.MaxCaptures) { Status.Text = $"The timeline holds at most {ValueTimeline.MaxCaptures} captures."; break; }
            var loaded = _captures.Sum(capture => (long)capture.Bytes.Length);
            if (loaded + new FileInfo(file).Length > MaxTimelineBytes)
            {
                Status.Text = $"Stopped at {System.IO.Path.GetFileName(file)}: the timeline keeps at most 4 GB of captures in memory.";
                break;
            }
            try
            {
                _captures.Add(await new RawFileSource(file).ReadAsync());
                added++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
            {
                Status.Text = $"{System.IO.Path.GetFileName(file)}: {error.Message}";
            }
        }
        if (added > 0) Status.Text = $"Added {added} capture{(added == 1 ? "" : "s")}, sorted by file name. Use ▲ ▼ to reorder, then Build timeline.";
    }

    private void RemoveCaptureClick(object sender, RoutedEventArgs e)
    {
        if (CaptureList.SelectedItem is Snapshot capture) _captures.Remove(capture);
    }

    private void CaptureUpClick(object sender, RoutedEventArgs e) => MoveCapture(-1);
    private void CaptureDownClick(object sender, RoutedEventArgs e) => MoveCapture(1);

    private void MoveCapture(int direction)
    {
        var index = CaptureList.SelectedIndex;
        var target = index + direction;
        if (index < 0 || target < 0 || target >= _captures.Count) return;
        _captures.Move(index, target);
        CaptureList.SelectedIndex = target;
    }

    private void BuildTimelineClick(object sender, RoutedEventArgs e)
    {
        try
        {
            // Captures loaded from files keep their own start address; offsets are what the saved list follows.
            _timeline = ValueTimeline.Build(_captures, _saved);
            TimelineGrid.Columns.Clear();
            TimelineGrid.Columns.Add(new DataGridTextColumn { Header = "Description", Binding = new System.Windows.Data.Binding("Description"), Width = 170 });
            for (var i = 0; i < _captures.Count; i++)
                TimelineGrid.Columns.Add(new DataGridTextColumn
                {
                    Header = $"{i + 1}. {_captures[i].Name}",
                    Binding = new System.Windows.Data.Binding($"Values[{i}]"),
                    MinWidth = 70,
                });
            TimelineGrid.Columns.Add(new DataGridTextColumn { Header = "Changes", Binding = new System.Windows.Data.Binding("Changes"), Width = 70 });
            TimelineGrid.ItemsSource = _timeline;
            ExportTimelineButton.IsEnabled = true;
            if (_timeline.Count > 0) TimelineGrid.SelectedIndex = 0;
            Status.Text = $"{_timeline.Count} saved address{(_timeline.Count == 1 ? "" : "es")} across {_captures.Count} captures. Select a row to chart it.";
        }
        catch (ArgumentException error) { Status.Text = error.Message; }
    }

    private void ExportTimelineClick(object sender, RoutedEventArgs e)
    {
        if (_timeline is null) return;
        var dialog = new SaveFileDialog { Filter = "CSV file|*.csv", FileName = "value-timeline.csv" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, ValueTimeline.ToCsv(_captures.Select(c => c.Name).ToArray(), _timeline));
            Status.Text = $"Saved {System.IO.Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status.Text = error.Message; }
    }

    private void TimelineSelectionChanged(object sender, SelectionChangedEventArgs e) => DrawChart();
    private void ChartSizeChanged(object sender, SizeChangedEventArgs e) => DrawChart();

    private void DrawChart()
    {
        Chart.Children.Clear();
        if (TimelineGrid.SelectedItem is not TimelineRow row) { ChartHint.Visibility = Visibility.Visible; return; }
        var points = row.Numbers.Select((value, index) => (value, index)).Where(p => p.value is not null).ToArray();
        if (points.Length == 0)
        {
            ChartHint.Text = $"\"{row.Description}\" isn't a number in these captures, so there's nothing to chart.";
            ChartHint.Visibility = Visibility.Visible;
            return;
        }
        ChartHint.Visibility = Visibility.Collapsed;
        double width = Chart.ActualWidth, height = Chart.ActualHeight;
        if (width < 40 || height < 40) return;
        const double left = 64, right = 16, top = 22, bottom = 26;
        var min = points.Min(p => p.value!.Value);
        var max = points.Max(p => p.value!.Value);
        if (max == min) { max += 1; min -= 1; }
        var count = Math.Max(1, row.Numbers.Count - 1);
        Point At(int index, double value) => new(
            left + (width - left - right) * (row.Numbers.Count == 1 ? 0.5 : (double)index / count),
            top + (height - top - bottom) * (1 - (value - min) / (max - min)));

        var muted = (Brush)FindResource("Muted");
        var accent = (Brush)FindResource("Accent");
        Chart.Children.Add(new Line { X1 = left, X2 = width - right, Y1 = height - bottom, Y2 = height - bottom, Stroke = muted, StrokeThickness = 0.5 });
        AddLabel(Format(max), 4, top - 8, muted);
        AddLabel(Format(min), 4, height - bottom - 8, muted);
        AddLabel(row.Description, left, 2, accent);
        var line = new Polyline { Stroke = accent, StrokeThickness = 2 };
        foreach (var (value, index) in points) line.Points.Add(At(index, value!.Value));
        Chart.Children.Add(line);
        foreach (var (value, index) in points)
        {
            var at = At(index, value!.Value);
            var dot = new Ellipse { Width = 8, Height = 8, Fill = accent, ToolTip = $"{index + 1}. {_captures.ElementAtOrDefault(index)?.Name}: {Format(value.Value)}" };
            Canvas.SetLeft(dot, at.X - 4);
            Canvas.SetTop(dot, at.Y - 4);
            Chart.Children.Add(dot);
            if (row.Numbers.Count <= 20) AddLabel((index + 1).ToString(CultureInfo.InvariantCulture), at.X - 4, height - bottom + 4, muted);
        }

        void AddLabel(string text, double x, double y, Brush brush)
        {
            var label = new TextBlock { Text = text, Foreground = brush, FontSize = 11 };
            Canvas.SetLeft(label, x);
            Canvas.SetTop(label, y);
            Chart.Children.Add(label);
        }
    }

    private static string Format(double value) => value.ToString("G6", CultureInfo.InvariantCulture);

    // ---------- Structure view ----------

    private bool ReadStructOffset(out int offset)
    {
        try
        {
            offset = _hex.Resolve(StructOffset.Text, false);
            return true;
        }
        catch (ArgumentException error)
        {
            Status.Text = error.Message;
            offset = 0;
            return false;
        }
    }

    private void GuessClick(object sender, RoutedEventArgs e)
    {
        if (!ReadStructOffset(out var offset)) return;
        if (!int.TryParse(StructSize.Text.Trim(), out var size)) { Status.Text = "Enter the size as a number of bytes, such as 64."; return; }
        try
        {
            _structBase = offset;
            _fields.Clear();
            foreach (var field in StructureView.Guess(_snapshot, offset, size)) _fields.Add(new StructRow(field));
            RefreshFields();
            Status.Text = $"Guessed {_fields.Count} fields at 0x{offset:X}. These are guesses: rename and retype them as you learn what they are.";
        }
        catch (ArgumentException error) { Status.Text = error.Message; }
    }

    private void ApplyOffsetClick(object sender, RoutedEventArgs e)
    {
        if (!ReadStructOffset(out var offset)) return;
        _structBase = offset;
        RefreshFields();
        Status.Text = _fields.Count == 0 ? "Guess fields or load a layout first." : $"Reading the same fields at 0x{offset:X}.";
    }

    private void StructOffsetKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (_fields.Count == 0) GuessClick(sender, e); else ApplyOffsetClick(sender, e);
    }

    private void UseHexLineClick(object sender, RoutedEventArgs e)
    {
        StructOffset.Text = $"0x{SelectedHexOffset:X}";
        ApplyOrGuess();
    }

    private void ApplyOrGuess()
    {
        if (_fields.Count == 0) GuessClick(this, new RoutedEventArgs()); else ApplyOffsetClick(this, new RoutedEventArgs());
    }

    private void StructOrderClick(object sender, RoutedEventArgs e) => RefreshFields();

    private void RefreshFields()
    {
        foreach (var row in _fields) row.Refresh(_snapshot, _structBase, LittleEndian);
    }

    private void FieldEdited(object sender, DataGridCellEditEndingEventArgs e) =>
        Dispatcher.BeginInvoke(RefreshFields, System.Windows.Threading.DispatcherPriority.Background);

    private void AddFieldClick(object sender, RoutedEventArgs e)
    {
        if (_fields.Count >= StructureView.MaxFields) { Status.Text = $"A layout has at most {StructureView.MaxFields} fields."; return; }
        var next = _fields.Count == 0 ? 0 : _fields.Max(row => row.Field.Offset + row.Field.Width);
        if (next >= StructureView.MaxSize) { Status.Text = "The layout is already at its largest size."; return; }
        var row = new StructRow(StructureView.Validate(new StructField(next, "", ScanType.Int32)));
        _fields.Add(row);
        row.Refresh(_snapshot, _structBase, LittleEndian);
        FieldGrid.SelectedItem = row;
        FieldGrid.ScrollIntoView(row);
    }

    private void RemoveFieldClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in FieldGrid.SelectedItems.OfType<StructRow>().ToList()) _fields.Remove(row);
    }

    private void SaveLayoutClick(object sender, RoutedEventArgs e)
    {
        if (_fields.Count == 0) { Status.Text = "Guess fields or add some first."; return; }
        var dialog = new SaveFileDialog { Filter = "Structure layout|*.layout.json|JSON|*.json", FileName = "structure.layout.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(dialog.FileName).Replace(".layout", "", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(dialog.FileName, StructureView.Save(new StructLayout(name, _fields.Select(row => row.Field).ToArray())));
            Status.Text = $"Saved {_fields.Count} fields to {System.IO.Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { Status.Text = error.Message; }
    }

    private void LoadLayoutClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Structure layout|*.layout.json;*.json|All files|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (new FileInfo(dialog.FileName).Length > 512 * 1024) throw new ArgumentException("That file is too large to be a structure layout.");
            var layout = StructureView.Load(File.ReadAllText(dialog.FileName));
            if (!ReadStructOffset(out var offset)) return;
            _structBase = offset;
            _fields.Clear();
            foreach (var field in layout.Fields) _fields.Add(new StructRow(field));
            RefreshFields();
            Status.Text = $"Loaded \"{layout.Name}\" ({layout.Fields.Count} fields) at 0x{offset:X}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { Status.Text = error.Message; }
    }

    private void FieldToSavedClick(object sender, RoutedEventArgs e)
    {
        var rows = FieldGrid.SelectedItems.OfType<StructRow>().ToList();
        if (rows.Count == 0) { Status.Text = "Select one or more fields first."; return; }
        var added = 0;
        foreach (var row in rows)
        {
            var at = (long)_structBase + row.Field.Offset;
            if (at < 0 || at >= _snapshot.Bytes.Length) continue;
            try
            {
                var entry = SavedAddresses.Create(row.Field.Name, (ulong)at, row.Field.Type, LittleEndian, row.Field.Length) with
                {
                    Display = row.Field.Hex && ValueTypes.IsInteger(row.Field.Type) ? ValueDisplay.Hex : ValueDisplay.Auto
                };
                _addSaved(entry);
                added++;
            }
            catch (ArgumentException error) { Status.Text = error.Message; }
        }
        if (added > 0) Status.Text = $"Added {added} field{(added == 1 ? "" : "s")} to your saved addresses.";
    }
}
