using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using MemoryScanner.Core.Disassembly;
using Microsoft.Win32;

namespace MemoryScanner.App;

/// <summary>The Graph and Overview views and the report export.</summary>
public partial class DisassemblerWindow
{
    private static readonly Brush TakenBrush = Frozen("#7FD67F");
    private static readonly Brush NotTakenBrush = Frozen("#F08A7F");
    private static readonly Brush AlwaysBrush = Frozen("#7FB2F0");
    private static readonly Brush BlockBrush = Frozen("#13241E");
    private static readonly Brush BlockBorder = Frozen("#49685C");
    private static readonly Brush AddressBrush = Frozen("#8FB0A3");
    private static readonly Brush CommentBrush = Frozen("#E6C07B");
    private static readonly Brush SelectedBlockBrush = Frozen("#1D3A2F");
    // The layout sizes each box as text plus GraphMetrics.Padding on each side. WPF draws the border inside
    // that size, so the padding gives up the border's width; otherwise the last line gets clipped.
    private const double BlockBorderWidth = 2;
    private static readonly FontFamily Mono = new("Consolas");
    private const double MinZoom = 0.2, MaxZoom = 2.5;

    private PeOverview? _overview;
    private FunctionGraph? _graph;
    private GraphBlock? _graphSelected;
    private readonly Dictionary<ulong, Border> _graphBorders = [];
    private double _zoom = 1;
    private Point? _panFrom;
    private Point _panOrigin;

    private static Brush Frozen(string color)
    {
        var brush = (Brush)new BrushConverter().ConvertFrom(color)!;
        brush.Freeze();
        return brush;
    }

    private bool GraphShown => CenterTabs.SelectedItem == GraphTab;

    // ---------- Center tabs ----------

    private void CenterTabsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != CenterTabs || GraphTab is null || GraphCanvas is null) return;
        if (GraphShown && _analysis is not null) ShowGraph(_current);
        UpdateButtons();
    }

    /// <summary>Space switches between the listing and the graph at the same address, like IDA.</summary>
    private void ToggleGraph()
    {
        if (_analysis is null) return;
        if (GraphShown)
        {
            var address = _graphSelected?.Start ?? _current;
            CenterTabs.SelectedItem = ListingTab;
            Navigate(address, record: false);
            ListingGrid.Focus();
        }
        else
        {
            CenterTabs.SelectedItem = GraphTab;
            GraphScroll.Focus();
        }
    }

    // ---------- Graph ----------

    private void ShowGraph(ulong address)
    {
        if (_analysis is null) return;
        if (!_analysis.Image.IsCode(address))
        {
            ClearGraph("The graph shows code. Pick an instruction inside a function, or open one from the Functions tab.");
            return;
        }
        var function = _analysis.IsFunction(address) ? address : _analysis.FunctionContaining(address) ?? address;
        if (_graph?.Function != function)
        {
            try
            {
                _graph = _analysis.Graph(address);
            }
            catch (ArgumentException error)
            {
                ClearGraph(error.Message);
                return;
            }
            RenderGraph();
            Log($"Graph of {_graph.Name}: {_graph.Blocks.Count} blocks", _graph.Function);
        }
        SelectBlock(_graph.BlockContaining(address) ?? _graph.Blocks.FirstOrDefault(b => b.IsEntry), scroll: true);
        UpdateButtons();
    }

    private void ClearGraph(string message)
    {
        _graph = null;
        _graphSelected = null;
        _graphBorders.Clear();
        GraphCanvas.Children.Clear();
        GraphCanvas.Width = GraphCanvas.Height = 0;
        GraphTitle.Text = message;
        UpdateButtons();
    }

    private void RenderGraph()
    {
        var graph = _graph!;
        GraphCanvas.Children.Clear();
        _graphBorders.Clear();
        _graphSelected = null;
        GraphCanvas.Width = graph.Width;
        GraphCanvas.Height = graph.Height;
        GraphTitle.Text = graph.Summary;

        foreach (var edge in graph.Edges)
        {
            var brush = edge.Kind switch { EdgeKind.Taken => TakenBrush, EdgeKind.NotTaken => NotTakenBrush, _ => AlwaysBrush };
            var line = new Polyline
            {
                Stroke = brush,
                StrokeThickness = 1.7,
                Points = new PointCollection(edge.Points.Select(p => new Point(p.X, p.Y))),
                ToolTip = edge.Meaning,
                StrokeLineJoin = PenLineJoin.Round,
            };
            if (edge.IsLoop) line.StrokeDashArray = [4, 3];
            GraphCanvas.Children.Add(line);
            var tip = edge.Points[^1];
            GraphCanvas.Children.Add(new Polygon
            {
                Fill = brush,
                Points = [new Point(tip.X - 5, tip.Y - 8), new Point(tip.X + 5, tip.Y - 8), new Point(tip.X, tip.Y)],
                ToolTip = edge.Meaning,
            });
        }

        foreach (var block in graph.Blocks)
        {
            var text = new TextBlock
            {
                FontFamily = Mono,
                FontSize = 12,
                LineHeight = 16,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (Brush)FindResource("Ink"),
            };
            text.Inlines.Add(new Run(block.IsEntry ? $"{block.Title} proc" : $"{block.Title}:") { Foreground = (Brush)FindResource("Accent"), FontWeight = FontWeights.Bold });
            foreach (var line in block.Lines)
            {
                text.Inlines.Add(new LineBreak());
                text.Inlines.Add(new Run(line.AddressText) { Foreground = AddressBrush });
                text.Inlines.Add(new Run("  " + line.Text));
                if (line.Comment.Length > 0) text.Inlines.Add(new Run("  ; " + line.Comment) { Foreground = CommentBrush });
            }
            var border = new Border
            {
                Width = block.Width,
                Height = block.Height,
                Background = BlockBrush,
                BorderBrush = block.IsEntry ? (Brush)FindResource("Accent") : BlockBorder,
                BorderThickness = new Thickness(BlockBorderWidth),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(new GraphMetrics().Padding - BlockBorderWidth),
                Child = text,
                Tag = block,
                Cursor = Cursors.Hand,
                ToolTip = $"{block.Title} · {block.Lines.Count} instruction{(block.Lines.Count == 1 ? "" : "s")} · {block.Exit}.\nClick to select. Double-click to open it in the listing.",
                ContextMenu = BlockMenu(),
            };
            AutomationPropertiesHelper(border, $"Block {block.StartText}");
            border.MouseLeftButtonDown += BlockMouseDown;
            border.MouseRightButtonDown += (_, _) => SelectBlock(block, scroll: false);
            Canvas.SetLeft(border, block.X);
            Canvas.SetTop(border, block.Y);
            GraphCanvas.Children.Add(border);
            _graphBorders[block.Start] = border;
        }
    }

    private static void AutomationPropertiesHelper(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);

    private ContextMenu BlockMenu()
    {
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open in listing", InputGestureText = "Space" };
        open.Click += (_, _) => GraphToListingClick(this, new RoutedEventArgs());
        var explain = new MenuItem { Header = "Explain this function with AI", Tag = "Function" };
        explain.Click += AiMenuClick;
        var brief = new MenuItem { Header = "Copy AI brief for this function", Tag = "Brief" };
        brief.Click += AiMenuClick;
        var copy = new MenuItem { Header = "Copy this block's text" };
        copy.Click += (_, _) =>
        {
            if (_graphSelected is not GraphBlock block) return;
            var lines = block.Lines.Select(CodeAnalysis.LineText).Prepend(block.IsEntry ? $"{block.Title} proc" : $"{block.Title}:");
            try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); ShowStatus("Block copied."); }
            catch (System.Runtime.InteropServices.ExternalException) { ShowStatus("The clipboard is busy. Try again.", true); }
        };
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(explain);
        menu.Items.Add(brief);
        menu.Items.Add(new Separator());
        menu.Items.Add(copy);
        return menu;
    }

    private void BlockMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: GraphBlock block }) return;
        e.Handled = true; // don't start panning
        if (e.ClickCount >= 2)
        {
            SelectBlock(block, scroll: false);
            GraphToListingClick(sender, e);
            return;
        }
        SelectBlock(block, scroll: false);
    }

    private void SelectBlock(GraphBlock? block, bool scroll)
    {
        if (_graphSelected is GraphBlock previous && _graphBorders.TryGetValue(previous.Start, out var old))
        {
            old.BorderBrush = previous.IsEntry ? (Brush)FindResource("Accent") : BlockBorder;
            old.Background = BlockBrush;
        }
        _graphSelected = block;
        if (block is null || !_graphBorders.TryGetValue(block.Start, out var border)) return;
        border.BorderBrush = (Brush)FindResource("Accent");
        border.Background = SelectedBlockBrush;
        _current = block.Start;
        ExplainTitle.Text = $"{block.StartText}  {(block.IsEntry ? $"{block.Title} (function start)" : block.Title)}";
        ExplainText.Text = $"A basic block of {block.Lines.Count} instruction{(block.Lines.Count == 1 ? "" : "s")}. They always run together, top to bottom. " +
            $"Then it {block.Exit}.\n\n" + BlockExits(block) +
            "\n\nDouble-click the box or press Space to open it in the listing.";
        XrefToGrid.ItemsSource = _analysis?.XrefsTo(block.Start);
        XrefFromGrid.ItemsSource = _analysis?.XrefsFrom(block.Lines[^1].Address);
        LocationText.Text = _analysis?.Describe(block.Start) ?? "";
        AiActions.Visibility = Visibility.Collapsed;
        if (scroll) Dispatcher.BeginInvoke(() => ScrollToBlock(block), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private string BlockExits(GraphBlock block)
    {
        var exits = _graph?.Edges.Where(edge => edge.From == block.Start).ToList() ?? [];
        var entries = _graph?.Edges.Where(edge => edge.To == block.Start).ToList() ?? [];
        string Name(ulong address) => _graph!.Blocks.FirstOrDefault(b => b.Start == address)?.Title ?? $"0x{address:X}";
        var parts = new List<string>();
        foreach (var edge in exits) parts.Add($"→ {Name(edge.To)}: {edge.Meaning.ToLowerInvariant()}.");
        if (entries.Count > 0) parts.Add($"Reached from {string.Join(", ", entries.Select(edge => Name(edge.From)))}.");
        else if (block.IsEntry) parts.Add("This is where the function starts.");
        return string.Join("\n", parts);
    }

    private void ScrollToBlock(GraphBlock block)
    {
        var centerX = (block.X + block.Width / 2) * _zoom;
        var top = block.Y * _zoom;
        if (centerX < GraphScroll.HorizontalOffset || centerX > GraphScroll.HorizontalOffset + GraphScroll.ViewportWidth)
            GraphScroll.ScrollToHorizontalOffset(Math.Max(0, centerX - GraphScroll.ViewportWidth / 2));
        if (top < GraphScroll.VerticalOffset || top + 40 > GraphScroll.VerticalOffset + GraphScroll.ViewportHeight)
            GraphScroll.ScrollToVerticalOffset(Math.Max(0, top - 30));
    }

    private void GraphToListingClick(object sender, RoutedEventArgs e)
    {
        if (_analysis is null) return;
        var address = _graphSelected?.Start ?? _current;
        CenterTabs.SelectedItem = ListingTab;
        Navigate(address);
        ListingGrid.Focus();
    }

    private void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        GraphScale.ScaleX = GraphScale.ScaleY = _zoom;
        ZoomText.Text = $"{_zoom:P0}";
    }

    private void ZoomInClick(object sender, RoutedEventArgs e) => SetZoom(_zoom + 0.15);
    private void ZoomOutClick(object sender, RoutedEventArgs e) => SetZoom(_zoom - 0.15);

    private void FitClick(object sender, RoutedEventArgs e)
    {
        if (_graph is null || GraphScroll.ViewportWidth <= 0) return;
        SetZoom(Math.Min(1, Math.Min(GraphScroll.ViewportWidth / _graph.Width, GraphScroll.ViewportHeight / _graph.Height)));
        GraphScroll.ScrollToHome();
    }

    private void GraphMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        SetZoom(_zoom + (e.Delta > 0 ? 0.1 : -0.1));
        e.Handled = true;
    }

    private void GraphPanStart(object sender, MouseButtonEventArgs e)
    {
        _panFrom = e.GetPosition(GraphScroll);
        _panOrigin = new Point(GraphScroll.HorizontalOffset, GraphScroll.VerticalOffset);
        GraphCanvas.CaptureMouse();
        GraphCanvas.Cursor = Cursors.SizeAll;
    }

    private void GraphPanMove(object sender, MouseEventArgs e)
    {
        if (_panFrom is not Point from || e.LeftButton != MouseButtonState.Pressed) return;
        var now = e.GetPosition(GraphScroll);
        GraphScroll.ScrollToHorizontalOffset(_panOrigin.X - (now.X - from.X));
        GraphScroll.ScrollToVerticalOffset(_panOrigin.Y - (now.Y - from.Y));
    }

    private void GraphPanEnd(object sender, MouseButtonEventArgs e)
    {
        _panFrom = null;
        GraphCanvas.ReleaseMouseCapture();
        GraphCanvas.Cursor = null;
    }

    // ---------- Overview ----------

    private void ShowOverview()
    {
        if (_overview is not PeOverview overview) return;
        OverviewTitle.Text = $"{overview.Name}";
        HighlightList.ItemsSource = overview.Highlights;
        FactGrid.ItemsSource = overview.Facts;
        SecurityGrid.ItemsSource = overview.Security;
        HashGrid.ItemsSource = overview.Hashes.Rows;
        SectionReportGrid.ItemsSource = overview.Sections;
        var hints = overview.ImportHints.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HintHeader.Visibility = HintGrid.Visibility = hints;
        HintGrid.ItemsSource = overview.ImportHints;
        DirectoryGrid.ItemsSource = overview.Directories;
    }

    private void ClearOverview()
    {
        _overview = null;
        OverviewTitle.Text = "Open a file or load the demo to see its overview.";
        HighlightList.ItemsSource = null;
        FactGrid.ItemsSource = SecurityGrid.ItemsSource = HashGrid.ItemsSource = SectionReportGrid.ItemsSource =
            HintGrid.ItemsSource = DirectoryGrid.ItemsSource = null;
    }

    /// <summary>Lets the mouse wheel scroll the whole overview even when the pointer is over one of its tables.</summary>
    private void OverviewGridWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        OverviewScroll.ScrollToVerticalOffset(OverviewScroll.VerticalOffset - e.Delta / 3.0);
    }

    private void CopyHashClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string value || value.Length == 0)
        {
            ShowStatus("There's nothing to copy: this file has no imports, so it has no imphash.", true);
            return;
        }
        try
        {
            Clipboard.SetText(value);
            ShowStatus($"Copied {value[..Math.Min(16, value.Length)]}… to the clipboard.");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowStatus("The clipboard is busy. Try again.", true);
        }
    }

    private void SectionReportDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SectionReportGrid.SelectedItem is not SectionReport section || _analysis is null) return;
        CenterTabs.SelectedItem = ListingTab;
        Navigate(section.Address);
    }

    // ---------- Report ----------

    private async void ExportReportClick(object sender, RoutedEventArgs e) => await ExportReportAsync();

    private async Task ExportReportAsync()
    {
        if (_analysis is not CodeAnalysis analysis || _overview is not PeOverview overview || _busy) return;
        var baseName = System.IO.Path.GetFileNameWithoutExtension(analysis.Image.Name.Split(' ')[0]);
        var dialog = new SaveFileDialog
        {
            Filter = "Markdown report (*.md)|*.md|Web page report (*.html)|*.html",
            FileName = $"{baseName}-report",
            DefaultExt = ".md",
            AddExtension = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        var format = dialog.FilterIndex == 2 || dialog.FileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            || dialog.FileName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) ? ReportFormat.Html : ReportFormat.Markdown;
        _busy = true;
        UpdateButtons();
        try
        {
            ShowStatus("Writing the report…");
            var text = await Task.Run(() => AnalysisReport.Create(analysis, overview, format));
            await File.WriteAllTextAsync(dialog.FileName, text);
            Log($"Exported a {(format == ReportFormat.Html ? "web page" : "Markdown")} report to {System.IO.Path.GetFileName(dialog.FileName)}");
            ShowStatus($"Report saved to {System.IO.Path.GetFileName(dialog.FileName)} ({text.Length / 1024.0:N0} KB).");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Couldn't save the report: {error.Message}", true);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }
}
