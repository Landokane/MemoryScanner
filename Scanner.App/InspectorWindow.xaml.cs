using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MemoryScanner.Core;
using Microsoft.Win32;

namespace MemoryScanner.App;

public partial class InspectorWindow : Window
{
    private readonly SnapshotInspector _inspector;
    private readonly ObservableCollection<SnapshotBookmark> _bookmarks;
    private int _offset;
    private bool _updating;

    public InspectorWindow(SnapshotInspector inspector, int offset, bool littleEndian, ObservableCollection<SnapshotBookmark> bookmarks)
    {
        _inspector = inspector;
        _bookmarks = bookmarks;
        InitializeComponent();
        Marks.ItemsSource = _bookmarks;
        CaptureInfo.Text = $"{inspector.Name} · {inspector.Length:N0} bytes";
        PreviousColumn.Visibility = ChangedColumn.Visibility = inspector.HasPrevious ? Visibility.Visible : Visibility.Collapsed;
        ByteOrder.SelectedIndex = littleEndian ? 0 : 1;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.G || Keyboard.Modifiers != ModifierKeys.Control) return;
            PositionInput.Focus();
            PositionInput.SelectAll();
            e.Handled = true;
        };
        ShowPage(offset);
        InspectorHelp.Text = "Choose a byte in the grid or enter a position. The value panel reads numbers starting at that byte.";
    }

    private void ShowPage(int position)
    {
        _offset = position;
        _updating = true;
        try
        {
            ByteGrid.ItemsSource = _inspector.ReadPage(position);
            ByteGrid.SelectedIndex = position % SnapshotInspector.PageSize / 16;
            ByteGrid.ScrollIntoView(ByteGrid.SelectedItem);
        }
        finally { _updating = false; }
        RefreshCursor();
    }

    private void RefreshCursor()
    {
        ValueGrid.ItemsSource = _inspector.ReadValues(_offset, ByteOrder.SelectedIndex == 0);
        PositionInput.Text = PositionKind.SelectedIndex == 1 ? _inspector.Address(_offset) : $"0x{_offset:X}";
        ByteStatus.Text = $"Cursor at file offset 0x{_offset:X} · address {_inspector.Address(_offset)}";
        var page = _offset / SnapshotInspector.PageSize * SnapshotInspector.PageSize;
        PreviousBytes.IsEnabled = page > 0;
        NextBytes.IsEnabled = page + SnapshotInspector.PageSize < _inspector.Length;
    }

    private void RowChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || ByteGrid.SelectedItem is not ByteRow row) return;
        _offset = _inspector.Resolve(row.Offset, false);
        RefreshCursor();
    }

    private void ByteOrderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) RefreshCursor();
    }

    private void GoClick(object sender, RoutedEventArgs e) => Go();
    private void PositionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Go();
    }

    private void Go()
    {
        try { ShowPage(_inspector.Resolve(PositionInput.Text, PositionKind.SelectedIndex == 1)); }
        catch (ArgumentException error) { InspectorHelp.Text = error.Message; }
    }

    private void PreviousClick(object sender, RoutedEventArgs e) => Step(-1);
    private void NextClick(object sender, RoutedEventArgs e) => Step(1);
    private void Step(int direction)
    {
        var target = (_offset / SnapshotInspector.PageSize + direction) * SnapshotInspector.PageSize;
        if (target >= 0 && target < _inspector.Length) ShowPage(target);
    }

    private void MarkSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Marks.SelectedItem is not SnapshotBookmark mark) return;
        MarkName.Text = mark.Name;
        MarkNote.Text = mark.Note;
    }

    private void MarkDoubleClick(object sender, MouseButtonEventArgs e) => JumpMark();
    private void JumpMarkClick(object sender, RoutedEventArgs e) => JumpMark();
    private void JumpMark()
    {
        if (Marks.SelectedItem is SnapshotBookmark mark) ShowPage(mark.Offset);
    }

    private void SaveMarkClick(object sender, RoutedEventArgs e)
    {
        var mark = new SnapshotBookmark(_offset, MarkName.Text.Trim(), MarkNote.Text.Trim());
        try
        {
            _inspector.ValidateBookmark(mark);
            var existing = _bookmarks.FirstOrDefault(item => item.Offset == _offset);
            if (existing is not null) _bookmarks[_bookmarks.IndexOf(existing)] = mark;
            else if (_bookmarks.Count < SnapshotInspector.MaxBookmarks) _bookmarks.Add(mark);
            else throw new ArgumentException($"This capture already has {SnapshotInspector.MaxBookmarks} bookmarks.");
            Marks.SelectedItem = mark;
            InspectorHelp.Text = $"Saved {mark.Display} for this session. Use Save file to keep a reusable copy.";
        }
        catch (ArgumentException error) { InspectorHelp.Text = error.Message; }
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (Marks.SelectedItem is SnapshotBookmark mark && _bookmarks.Remove(mark))
        {
            MarkName.Clear();
            MarkNote.Clear();
            InspectorHelp.Text = "Removed the selected bookmark from this session.";
        }
    }

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Snapshot bookmarks|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await using var stream = File.OpenRead(dialog.FileName);
            if (stream.Length > 640 * 1024) throw new ArgumentException("The bookmark file exceeds 640 KiB.");
            using var reader = new StreamReader(stream);
            var added = _inspector.ReadBookmarks(await reader.ReadToEndAsync());
            var merged = _bookmarks.Concat(added).GroupBy(mark => mark.Offset).Select(group => group.Last()).ToArray();
            if (merged.Length > SnapshotInspector.MaxBookmarks) throw new ArgumentException("The merged set exceeds the bookmark limit.");
            _bookmarks.Clear();
            foreach (var bookmark in merged) _bookmarks.Add(bookmark);
            InspectorHelp.Text = $"Loaded {added.Count:N0} bookmarks. Imported labels replace labels at matching offsets.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { InspectorHelp.Text = error.Message; }
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "Snapshot bookmarks|*.json", FileName = "snapshot-bookmarks.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await File.WriteAllTextAsync(dialog.FileName, _inspector.SaveBookmarks(_bookmarks));
            InspectorHelp.Text = "Saved bookmark names, notes, and offsets.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { InspectorHelp.Text = error.Message; }
    }

    private void HelpClick(object sender, RoutedEventArgs e)
    {
        InspectorHelp.Text = HelpText((sender as Button)?.Tag as string);
        if (sender is Button button) HelpBubble.Show(button, button.ToolTip as string ?? "Help", InspectorHelp.Text);
        e.Handled = true;
    }

    private static string HelpText(string? tag) => tag switch
    {
        "Jump" => "File offset counts bytes from zero. Address adds the capture’s start address. For example, 0x40 is 64 bytes from the start of the file.",
        "Bytes" => "Hex shows each byte as two digits. ASCII shows readable characters and uses a dot for other bytes. When a previous capture exists, amber rows contain changed bytes.",
        "Values" => "The same bytes can mean different numbers. Int32 reads four bytes as a signed whole number. Float32 reads those bytes using a different format. Change byte order to match how the data was saved.",
        "Bookmarks" => "Choose a byte, give it a name and optional note, then select Save mark. Double-click a bookmark to revisit it. Save file keeps the notes for that snapshot.",
        _ => ""
    };
}
