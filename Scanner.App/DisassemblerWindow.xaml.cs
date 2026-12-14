using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MemoryScanner.Core;
using MemoryScanner.Core.Disassembly;
using Microsoft.Win32;

namespace MemoryScanner.App;

public partial class DisassemblerWindow : Window
{
    private const int ListingRows = 600;
    private readonly Dictionary<string, ObservableCollection<SnapshotBookmark>> _bookmarks;
    private readonly Stack<ulong> _back = new();
    private readonly Stack<ulong> _forward = new();
    private CodeAnalysis? _analysis;
    private ulong _current;
    private ulong _listingStart;
    private int _tutorialStep = -1;
    private bool _busy;

    private readonly AiConnection _ai;
    private CancellationTokenSource? _aiRequest;
    private string _lastAnswer = "";
    private ulong _answerFunction;
    private readonly DumpSlot[] _dumps = new DumpSlot[5];
    private readonly ObservableCollection<LogEntry> _log = [];
    private readonly List<string> _history = [];
    private int _historyIndex;
    private bool _loadingNotes;
    private readonly NotesDatabase _database = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MemoryScanner", "Databases"));
    private readonly System.Windows.Threading.DispatcherTimer _autoSave = new() { Interval = TimeSpan.FromSeconds(2) };
    private int _savedRevision;
    private bool _databaseFailed;

    private sealed class DumpSlot
    {
        public required DataGrid Grid;
        public ulong Address;
        public bool Follow;
        public bool HasData;
    }

    public sealed record LogEntry(string Text, ulong? Address)
    {
        public string Display => $"{DateTime.Now:HH:mm:ss}  {Text}";
    }

    public DisassemblerWindow(Dictionary<string, ObservableCollection<SnapshotBookmark>> bookmarks, AiConnection ai)
    {
        _bookmarks = bookmarks;
        _ai = ai;
        InitializeComponent();
        AiQuestion.ItemsSource = Enum.GetValues<DisassemblyQuestion>().Select(DisassemblyAdvice.Label).ToArray();
        PreviewKeyDown += WindowKeyDown;
        ListingGrid.PreviewMouseRightButtonDown += SelectRowUnderMouse;
        FunctionGrid.PreviewMouseRightButtonDown += SelectRowUnderMouse;
        _ai.Changed += AiChanged;
        Closed += (_, _) => { _ai.Changed -= AiChanged; _aiRequest?.Cancel(); _autoSave.Stop(); SaveDatabase(quiet: true); };
        _autoSave.Tick += (_, _) => SaveDatabase(quiet: true);
        _autoSave.Start();
        Loaded += (_, _) => UpdateButtons();
        LogList.ItemsSource = _log;
        LogList.DisplayMemberPath = nameof(LogEntry.Display);
        BuildDumps();
        ShowHelp("Overview");
        ShowAiStatus();
        UpdateButtons();
    }

    // ---------- Dumps ----------

    private void BuildDumps()
    {
        for (var index = 0; index < _dumps.Length; index++)
        {
            var grid = new DataGrid { SelectionMode = DataGridSelectionMode.Single };
            grid.Columns.Add(new DataGridTextColumn { Header = "Address", Binding = new System.Windows.Data.Binding("Offset"), Width = new DataGridLength(150) });
            grid.Columns.Add(new DataGridTextColumn { Header = "Hex bytes", Binding = new System.Windows.Data.Binding("Hex"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            grid.Columns.Add(new DataGridTextColumn { Header = "ASCII", Binding = new System.Windows.Data.Binding("Text"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _dumps[index] = new DumpSlot { Grid = grid };
            DumpTabs.Items.Add(new TabItem { Header = $"Dump {index + 1}", Content = grid });
        }
        DumpTabs.SelectedIndex = 0;
    }

    private DumpSlot ActiveDump => _dumps[Math.Max(0, DumpTabs.SelectedIndex)];

    private void DumpTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != DumpTabs || _analysis is null) return;
        DumpAddress.Text = ActiveDump.HasData ? $"0x{ActiveDump.Address:X}" : "";
        DumpFollow.IsChecked = ActiveDump.Follow;
    }

    private void DumpAddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        DumpGoClick(sender, e);
    }

    private void DumpGoClick(object sender, RoutedEventArgs e)
    {
        if (_analysis is null) return;
        try { PointDump(ActiveDump, _analysis.Resolve(DumpAddress.Text)); }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    private void DumpFollowClick(object sender, RoutedEventArgs e)
    {
        ActiveDump.Follow = DumpFollow.IsChecked == true;
        if (ActiveDump.Follow && _analysis is not null) PointDump(ActiveDump, _current);
    }

    private void PointDump(DumpSlot slot, ulong address)
    {
        if (_analysis is null) return;
        if (_analysis.Image.SectionAt(address) is null) { ShowStatus($"0x{address:X} is not inside any section.", true); return; }
        slot.Address = address;
        slot.HasData = true;
        slot.Grid.ItemsSource = _analysis.HexDump(address, 24);
        if (slot == ActiveDump) DumpAddress.Text = $"0x{address:X}";
        DumpHint.Text = $"Dump {Array.IndexOf(_dumps, slot) + 1} at {_analysis.Describe(address)}";
    }

    private void UpdateFollowingDumps()
    {
        foreach (var slot in _dumps.Where(d => d.Follow)) PointDump(slot, _current);
    }

    // ---------- Search ----------

    private SearchKind SelectedSearchKind => SearchKindBox.SelectedIndex switch
    {
        1 => SearchKind.Ascii, 2 => SearchKind.Utf16, 3 => SearchKind.Integer, _ => SearchKind.Bytes
    };

    private void SearchKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SearchHint is null) return;
        SearchHint.Text = SelectedSearchKind switch
        {
            SearchKind.Bytes => "Hex bytes, ?? for any byte. Example: 48 8B ?? ??",
            SearchKind.Ascii => "Plain text, one byte per character.",
            SearchKind.Utf16 => "Plain text stored as two bytes per character.",
            _ => "A number (decimal or 0x). Matches 8- to 64-bit little-endian values."
        };
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SearchClick(sender, e);
    }

    private void SearchClick(object sender, RoutedEventArgs e) => RunSearch(SelectedSearchKind, SearchBox.Text);

    private void RunSearch(SearchKind kind, string query)
    {
        if (_analysis is null) return;
        SearchKindBox.SelectedIndex = kind switch { SearchKind.Ascii => 1, SearchKind.Utf16 => 2, SearchKind.Integer => 3, _ => 0 };
        SearchBox.Text = query;
        BottomTabs.SelectedItem = SearchTab;
        try
        {
            var hits = ByteSearch.Find(_analysis, query, kind);
            SearchGrid.ItemsSource = hits;
            var capped = hits.Count >= ByteSearch.MaxHits ? $" (first {ByteSearch.MaxHits:N0})" : "";
            SearchHint.Text = hits.Count == 0 ? "No matches." : $"{hits.Count:N0} match{(hits.Count == 1 ? "" : "es")}{capped}. Double-click to go there.";
            ShowStatus(SearchHint.Text);
            Log($"Search {kind} “{query}”: {hits.Count:N0} hit(s)", hits.Count > 0 ? hits[0].Address : null);
        }
        catch (ArgumentException error) { SearchHint.Text = error.Message; ShowStatus(error.Message, true); }
    }

    // ---------- Symbols ----------

    private void SymbolFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (_analysis is not null) SymbolGrid.ItemsSource = _analysis.Symbols(SymbolFilter.Text);
    }

    // ---------- Log ----------

    private void Log(string message, ulong? address = null)
    {
        _log.Insert(0, new LogEntry(message, address));
        while (_log.Count > 500) _log.RemoveAt(_log.Count - 1);
    }

    private void ClearLogClick(object sender, RoutedEventArgs e) => _log.Clear();

    private void LogDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LogList.SelectedItem is LogEntry { Address: ulong address }) Navigate(address);
    }

    // ---------- File notes ----------

    private void FileNotesChanged(object sender, TextChangedEventArgs e)
    {
        if (_analysis is not null && !_loadingNotes) _analysis.FreeNotes = FileNotesBox.Text;
    }

    // ---------- Command bar ----------

    private void CommandRunClick(object sender, RoutedEventArgs e) => RunCommand();

    private void CommandKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: e.Handled = true; RunCommand(); break;
            case Key.Up: e.Handled = true; RecallHistory(-1); break;
            case Key.Down: e.Handled = true; RecallHistory(1); break;
            case Key.Tab: e.Handled = true; CompleteCommand(); break;
        }
    }

    private void RecallHistory(int direction)
    {
        if (_history.Count == 0) return;
        _historyIndex = Math.Clamp(_historyIndex + direction, 0, _history.Count);
        CommandBox.Text = _historyIndex < _history.Count ? _history[_historyIndex] : "";
        CommandBox.CaretIndex = CommandBox.Text.Length;
    }

    private void CompleteCommand()
    {
        if (_analysis is null) return;
        var text = CommandBox.Text;
        var start = text.LastIndexOf(' ') + 1;
        var prefix = text[start..];
        if (prefix.Length == 0) return;
        if (_analysis.CompleteName(prefix) is { Count: > 0 } matches)
        {
            CommandBox.Text = text[..start] + matches[0];
            CommandBox.CaretIndex = CommandBox.Text.Length;
        }
    }

    private async void RunCommand()
    {
        if (_analysis is null) return;
        var line = CommandBox.Text.Trim();
        if (line.Length == 0) return;
        try
        {
            var command = DisasmCommand.Parse(line);
            await Execute(command);
            if (_history.LastOrDefault() != line) _history.Add(line);
            _historyIndex = _history.Count;
            CommandBox.Clear();
        }
        // Execute returns a Task so a mistyped name lands here as a message instead of crashing the window.
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { ShowStatus(error.Message, true); }
    }

    private async Task Execute(DisasmCommand command)
    {
        switch (command.Action)
        {
            case CommandAction.Help:
                ExplainTitle.Text = "Command help";
                ExplainText.Text = DisasmCommand.HelpText;
                AiActions.Visibility = Visibility.Collapsed;
                break;
            case CommandAction.Goto:
                Navigate(_analysis!.Resolve(command.Argument));
                Log($"Go to {_analysis.Describe(_current)}", _current);
                break;
            case CommandAction.Xref:
                Navigate(_analysis!.Resolve(command.Argument));
                XrefTabs.SelectedIndex = 0;
                XrefToGrid.Focus();
                break;
            case CommandAction.FindText:
                RunSearch(command.Extra == "utf16" ? SearchKind.Utf16 : SearchKind.Ascii, command.Argument);
                break;
            case CommandAction.FindBytes:
                RunSearch(SearchKind.Bytes, command.Argument);
                break;
            case CommandAction.FindInteger:
                RunSearch(SearchKind.Integer, command.Argument);
                break;
            case CommandAction.Rename:
                _analysis!.Rename(_analysis.Resolve(command.Argument), command.Extra);
                Refresh(_current);
                Log($"Rename {command.Argument} to {command.Extra}");
                ShowStatus($"Renamed to {command.Extra}.");
                break;
            case CommandAction.Comment:
                _analysis!.SetComment(_analysis.Resolve(command.Argument), command.Extra);
                Refresh(_current);
                ShowStatus("Comment saved.");
                break;
            case CommandAction.Dump:
                PointDump(ActiveDump, _analysis!.Resolve(command.Argument));
                BottomTabs.SelectedItem = DumpsTab;
                break;
            case CommandAction.ListSymbols:
                SymbolFilter.Text = command.Argument;
                SymbolGrid.ItemsSource = _analysis!.Symbols(command.Argument);
                BottomTabs.SelectedItem = SymbolsTab;
                break;
            case CommandAction.Graph:
                if (command.Argument.Length > 0) Navigate(_analysis!.Resolve(command.Argument));
                CenterTabs.SelectedItem = GraphTab;
                break;
            case CommandAction.Overview:
                CenterTabs.SelectedItem = OverviewTab;
                break;
            case CommandAction.Report:
                await ExportReportAsync();
                break;
            case CommandAction.Calc:
                Calculate(command.Argument);
                break;
            case CommandAction.Bookmark:
                ToggleBookmark(command.Argument.Length == 0 ? SelectedRow?.Address ?? _current : _analysis!.Resolve(command.Argument));
                break;
            case CommandAction.Bookmarks:
                RefreshBookmarks();
                BottomTabs.SelectedItem = BookmarksTab;
                break;
            case CommandAction.Database:
                await DatabaseAction(command.Argument);
                break;
            case CommandAction.Ai:
                AiQuestion.SelectedIndex = (int)DisassemblyQuestion.Custom;
                AiQuestionText.Text = command.Argument;
                await AskAsync(DisassemblyQuestion.Custom);
                break;
        }
    }

    // ---------- AI ----------

    private DisassemblyQuestion SelectedQuestion => (DisassemblyQuestion)Math.Max(0, AiQuestion.SelectedIndex);

    private void AiChanged(object? sender, EventArgs e) => Dispatcher.Invoke(() => { ShowAiStatus(); UpdateButtons(); });

    private void ShowAiStatus() => AiStatus.Text = _ai.IsReady
        ? $"Using {_ai.Summary}." + (_ai.SendsOffThisPc ? " Ask AI sends the selected code to this provider and may incur API charges." : " Runs on this PC; a local model may take a minute or two to answer.")
        : "No model connected. Select Set up to choose one, or use Copy brief with any AI chat.";

    private void AiSetupClick(object sender, RoutedEventArgs e)
    {
        if (Owner is MainWindow main) main.ShowAiSetup();
    }

    private void AiQuestionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AiQuestionText is null) return;
        AiQuestionText.Visibility = SelectedQuestion == DisassemblyQuestion.Custom ? Visibility.Visible : Visibility.Collapsed;
        if (AiQuestionText.IsVisible) AiQuestionText.Focus();
        UpdateButtons();
    }

    private void AiQuestionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AskAiClick(sender, e);
    }

    private string BuildPrompt(DisassemblyQuestion question) =>
        DisassemblyAdvice.Prompt(_analysis!, _current, question, AiQuestionText.Text, overview: _overview);

    private void CopyBriefClick(object sender, RoutedEventArgs e) => CopyBrief(SelectedQuestion);

    private void CopyBrief(DisassemblyQuestion question)
    {
        if (_analysis is null) return;
        try
        {
            Clipboard.SetText(DisassemblyAdvice.Instructions + "\n\n" + BuildPrompt(question));
            ShowStatus("AI brief copied. Paste it into any AI chat, then paste the answer back as a comment if you like.");
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
        catch (System.Runtime.InteropServices.ExternalException) { ShowStatus("The clipboard is busy. Try Copy brief again.", true); }
    }

    private async void AskAiClick(object sender, RoutedEventArgs e) => await AskAsync(SelectedQuestion);

    private async Task AskAsync(DisassemblyQuestion question)
    {
        if (_analysis is null || _aiRequest is not null) return;
        if (!_ai.IsReady)
        {
            ShowHelp("AI");
            ShowStatus("Connect an AI model first: select Set up, or use Copy brief.", true);
            return;
        }
        string prompt;
        try { prompt = BuildPrompt(question); }
        catch (ArgumentException error) { ShowStatus(error.Message, true); return; }

        var function = _analysis.IsFunction(_current) ? _current : _analysis.FunctionContaining(_current) ?? _current;
        // Cloud models answer fast; a local Ollama model can take minutes, so give it longer. Cancel still works.
        var deadline = _ai.SendsOffThisPc ? TimeSpan.FromSeconds(120) : AiConnection.LocalTimeout;
        using var request = new CancellationTokenSource(deadline);
        _aiRequest = request;
        UpdateButtons();
        AiActions.Visibility = Visibility.Collapsed;
        ExplainTitle.Text = $"AI · {DisassemblyAdvice.Label(question)} · {_analysis.Describe(question == DisassemblyQuestion.File ? _analysis.Image.EntryPoint : function)}";
        ExplainText.Text = $"Waiting for {_ai.Summary}…" + (_ai.SendsOffThisPc ? "" : "\n\nA local model can take a minute or two, especially the first question. Click Cancel to stop.");
        ShowStatus($"Sent about {prompt.Length:N0} characters to {_ai.ProviderName}.");
        try
        {
            var answer = await _ai.AskAsync(DisassemblyAdvice.Instructions, prompt, DisassemblyAdvice.MaxTokens(question), request.Token);
            _lastAnswer = answer;
            _answerFunction = function;
            ExplainText.Text = answer;
            var suggested = DisassemblyAdvice.SuggestedName(answer);
            ApplyNameButton.Content = suggested is null ? "" : $"Apply name: {suggested}";
            ApplyNameButton.Tag = suggested;
            ApplyNameButton.Visibility = suggested is null ? Visibility.Collapsed : Visibility.Visible;
            AiCommentButton.Visibility = question == DisassemblyQuestion.File ? Visibility.Collapsed : Visibility.Visible;
            AiActions.Visibility = Visibility.Visible;
            Log($"AI · {DisassemblyAdvice.Label(question)}", function);
            ShowStatus("AI answer ready. AI can be wrong, so check it against the listing.");
        }
        catch (OperationCanceledException)
        {
            ExplainText.Text = request.IsCancellationRequested ? "The AI request was canceled or timed out." : "";
            ShowStatus("No AI answer.", true);
        }
        catch (Exception error) when (error is HttpRequestException)
        {
            ExplainText.Text = "";
            ShowStatus(_ai.SendsOffThisPc ? "Could not reach the AI provider's API." : "Ollama is unavailable. Start it, then choose Find models in the main window.", true);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException)
        {
            ExplainText.Text = "";
            ShowStatus(error.Message, true);
        }
        finally
        {
            _aiRequest = null;
            UpdateButtons();
        }
    }

    private void AiCancelClick(object sender, RoutedEventArgs e) => _aiRequest?.Cancel();

    private void ApplyNameClick(object sender, RoutedEventArgs e)
    {
        if (_analysis is null || ApplyNameButton.Tag is not string name) return;
        try
        {
            _analysis.Rename(_answerFunction, name);
            Refresh(_current);
            ShowStatus($"Renamed 0x{_answerFunction:X} to {name}. Every reference now uses it.");
            ApplyNameButton.Visibility = Visibility.Collapsed;
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    private void AiCommentClick(object sender, RoutedEventArgs e)
    {
        if (_analysis is null || _lastAnswer.Length == 0) return;
        try
        {
            _analysis.SetComment(_answerFunction, DisassemblyAdvice.CommentFrom(_lastAnswer));
            Refresh(_current);
            ShowStatus("Added the answer's first line as a comment on the function. Save notes keeps it.");
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    private void CopyAnswerClick(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_lastAnswer); ShowStatus("AI answer copied."); }
        catch (System.Runtime.InteropServices.ExternalException) { ShowStatus("The clipboard is busy. Try again.", true); }
    }

    private async void AiMenuClick(object sender, RoutedEventArgs e) => await RunMenuQuestion((sender as MenuItem)?.Tag as string);

    private async void FunctionAiMenuClick(object sender, RoutedEventArgs e)
    {
        if (FunctionGrid.SelectedItem is not FunctionRow function) return;
        Navigate(function.Address);
        await RunMenuQuestion((sender as MenuItem)?.Tag as string);
    }

    private async Task RunMenuQuestion(string? tag)
    {
        if (tag == "Brief") { CopyBrief(DisassemblyQuestion.Function); return; }
        if (!Enum.TryParse<DisassemblyQuestion>(tag, out var question)) return;
        AiQuestion.SelectedIndex = (int)question;
        await AskAsync(question);
    }

    private void FollowMenuClick(object sender, RoutedEventArgs e) => FollowSelected();
    private void RenameMenuClick(object sender, RoutedEventArgs e) { NameBox.Focus(); NameBox.SelectAll(); }
    private void CommentMenuClick(object sender, RoutedEventArgs e) { CommentBox.Focus(); CommentBox.SelectAll(); }

    private static void SelectRowUnderMouse(object sender, MouseButtonEventArgs e)
    {
        var element = e.OriginalSource as DependencyObject;
        while (element is not null and not DataGridRow) element = VisualTreeHelper.GetParent(element);
        if (element is DataGridRow row) row.IsSelected = true;
    }

    // ---------- Loading ----------

    private async void OpenClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Windows programs|*.exe;*.dll;*.sys;*.ocx|All files|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        await OpenFileAsync(dialog.FileName);
    }

    private async void DemoClick(object sender, RoutedEventArgs e) => await LoadAsync(_ => Task.FromResult(DemoProgram.Open()));

    internal Task OpenFileAsync(string path) => LoadAsync(token => PeImage.OpenAsync(path, token));

    private async Task LoadAsync(Func<CancellationToken, Task<PeImage>> open)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try
        {
            ShowStatus("Reading file…");
            var image = await open(CancellationToken.None);
            ShowStatus($"Analyzing {image.Name}… Large files can take a few seconds.");
            var analysis = await CodeAnalysis.AnalyzeAsync(image);
            ShowStatus("Reading headers and computing fingerprints…");
            var overview = await PeOverview.BuildAsync(image);
            SaveDatabase(quiet: true);
            _analysis = analysis;
            _overview = overview;
            ShowOverview();
            ClearGraph("Select an instruction inside a function, then open this tab.");
            _back.Clear();
            _forward.Clear();
            FileInfo.Text = $"{image.Name} · {image.Machine} {(image.IsDll ? "DLL" : "program")} · image base 0x{image.ImageBase:X} · " +
                $"entry 0x{image.EntryPoint:X} · {image.Bytes.Length:N0} bytes · SHA-256 {image.Fingerprint[..16]}…";
            FunctionFilter.Text = StringFilter.Text = SymbolFilter.Text = "";
            RefreshNavigator();
            ImportGrid.ItemsSource = image.Imports;
            ExportGrid.ItemsSource = image.Exports;
            SectionGrid.ItemsSource = image.Sections;
            SymbolGrid.ItemsSource = analysis.Symbols();
            SearchGrid.ItemsSource = null;
            SearchHint.Text = "";
            _log.Clear();
            LoadDatabase(analysis);
            foreach (var slot in _dumps) { slot.HasData = false; slot.Follow = false; slot.Grid.ItemsSource = null; }
            DumpAddress.Text = "";
            DumpFollow.IsChecked = false;
            Log($"Opened {image.Name} ({image.Machine})", image.EntryPoint);
            if (analysis.Revision > 0) Log($"Loaded this file's database: {analysis.UserNames.Count:N0} names, {analysis.Comments.Count:N0} comments, {analysis.Bookmarks.Count:N0} bookmarks");
            var first = image.EntryPoint != 0 ? image.EntryPoint
                : image.Exports.FirstOrDefault(x => x.Forwarder is null)?.Address ?? image.Sections.FirstOrDefault(s => s.IsExecutable)?.Address ?? image.ImageBase;
            Navigate(first, record: false);
            ShowStatus($"{analysis.FunctionCount:N0} functions · {analysis.InstructionCount:N0} instructions · {image.Imports.Count:N0} imports · " +
                $"{image.Exports.Count:N0} exports · {analysis.StringCount:N0} strings" +
                (analysis.Truncated ? $" · analysis stopped at {CodeAnalysis.MaxInstructions:N0} instructions" : ""));
            if (_tutorialStep == 0) ShowTutorial(1);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowStatus(error.Message, true);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void RefreshNavigator()
    {
        if (_analysis is null) return;
        FunctionGrid.ItemsSource = _analysis.FunctionRows(FunctionFilter.Text);
        StringGrid.ItemsSource = _analysis.StringRows(StringFilter.Text);
    }

    private void FunctionFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (_analysis is not null) FunctionGrid.ItemsSource = _analysis.FunctionRows(FunctionFilter.Text);
    }

    private void StringFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (_analysis is not null) StringGrid.ItemsSource = _analysis.StringRows(StringFilter.Text);
    }

    // ---------- Navigation ----------

    private void Navigate(ulong address, bool record = true)
    {
        if (_analysis is null) return;
        if (_analysis.Image.SectionAt(address) is null)
        {
            ShowStatus($"0x{address:X} is not inside any section of this file.", true);
            return;
        }
        if (record && address != _current)
        {
            _back.Push(_current);
            _forward.Clear();
        }
        _current = address;
        ShowListing(ListingStartFor(address), address);
        UpdateButtons();
    }

    private ulong ListingStartFor(ulong address)
    {
        var analysis = _analysis!;
        var section = analysis.Image.SectionAt(address)!;
        if (!section.IsExecutable || analysis.IsFunction(address)) return address;
        if (analysis.FunctionContaining(address) is ulong function && address - function < 0x600) return function;
        return analysis.PreviousStart(address, 25);
    }

    private void ShowListing(ulong start, ulong select)
    {
        var rows = _analysis!.Listing(start, ListingRows);
        _listingStart = start;
        ListingGrid.ItemsSource = rows;
        var target = rows.FirstOrDefault(r => r.Address == select && r.Kind is RowKind.Instruction or RowKind.Data)
            ?? rows.FirstOrDefault(r => r.Address == select && r.Kind == RowKind.Label)
            ?? rows.FirstOrDefault(r => r.Kind != RowKind.Separator);
        if (target is null) return;
        ListingGrid.SelectedItem = target;
        ListingGrid.UpdateLayout();
        ListingGrid.ScrollIntoView(rows[^1]);
        ListingGrid.ScrollIntoView(target);
        ShowSelection(target);
    }

    private void BackClick(object sender, RoutedEventArgs e) => GoBack();
    private void ForwardClick(object sender, RoutedEventArgs e) => GoForward();

    private void GoBack()
    {
        if (_back.Count == 0) return;
        _forward.Push(_current);
        Navigate(_back.Pop(), record: false);
    }

    private void GoForward()
    {
        if (_forward.Count == 0) return;
        _back.Push(_current);
        Navigate(_forward.Pop(), record: false);
    }

    private void GotoClick(object sender, RoutedEventArgs e) => Goto();
    private void GotoKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Goto();
    }

    private void Goto()
    {
        if (_analysis is null) return;
        try
        {
            Navigate(_analysis.Resolve(GotoBox.Text));
            ListingGrid.Focus();
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    private void EarlierClick(object sender, RoutedEventArgs e)
    {
        if (_analysis is null) return;
        var start = _analysis.PreviousStart(_listingStart, 200);
        if (start != _listingStart) ShowListing(start, _listingStart);
    }

    private void LaterClick(object sender, RoutedEventArgs e)
    {
        if (ListingGrid.ItemsSource is not IReadOnlyList<ListingRow> { Count: > 1 } rows) return;
        var last = rows[^1].Address;
        if (last != _listingStart) ShowListing(last, last);
    }

    // ---------- Listing interaction ----------

    private ListingRow? SelectedRow => ListingGrid.SelectedItem as ListingRow;

    private void ListingSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedRow is ListingRow row) ShowSelection(row);
    }

    private void ShowSelection(ListingRow row)
    {
        if (_analysis is null) return;
        _current = row.Address;
        LocationText.Text = _analysis.Describe(row.Address);
        ExplainTitle.Text = row.Kind == RowKind.Label ? row.Text : $"{row.AddressText}  {row.Text}";
        ExplainText.Text = row.Explanation ?? "";
        XrefToGrid.ItemsSource = _analysis.XrefsTo(row.Address);
        XrefFromGrid.ItemsSource = _analysis.XrefsFrom(row.Address);
        NameBox.Text = _analysis.UserNames.GetValueOrDefault(row.Address) ?? _analysis.NameOf(row.Address) ?? "";
        CommentBox.Text = _analysis.Comments.GetValueOrDefault(row.Address) ?? "";
        AiActions.Visibility = Visibility.Collapsed;
        UpdateFollowingDumps();
        if (GraphShown) ShowGraph(row.Address);
        UpdateButtons();
    }

    private void ListingDoubleClick(object sender, MouseButtonEventArgs e) => FollowSelected();

    private void FollowSelected()
    {
        if (SelectedRow is not ListingRow row) return;
        if (row.Target is ulong target) Navigate(target);
        else if (row.Kind == RowKind.Label) { XrefTabs.SelectedIndex = 0; ShowStatus("This is a label. Its references are listed on the right."); }
        else ShowStatus("This row doesn't point anywhere. Calls, jumps, and rows that load an address can be followed.");
    }

    private void ListingKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: FollowSelected(); e.Handled = true; break;
            case Key.N: NameBox.Focus(); NameBox.SelectAll(); e.Handled = true; break;
            case Key.OemSemicolon: CommentBox.Focus(); CommentBox.SelectAll(); e.Handled = true; break;
            case Key.X: XrefTabs.SelectedIndex = 0; XrefToGrid.Focus(); e.Handled = true; break;
            case Key.Space when Keyboard.Modifiers == ModifierKeys.None: ToggleGraph(); e.Handled = true; break;
        }
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.G && Keyboard.Modifiers == ModifierKeys.Control) { GotoBox.Focus(); GotoBox.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Control && _analysis is not null) { ToggleBookmark(SelectedRow?.Address ?? _current); e.Handled = true; }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && _analysis is not null) { _ = DatabaseAction("save"); e.Handled = true; }
        else if (e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt) { GoBack(); e.Handled = true; }
        else if (e.SystemKey == Key.Right && Keyboard.Modifiers == ModifierKeys.Alt) { GoForward(); e.Handled = true; }
        else if (e.Key == Key.Escape && e.OriginalSource is not TextBox) { GoBack(); e.Handled = true; }
        else if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && CenterTabs.SelectedItem != OverviewTab &&
                 e.OriginalSource is not (TextBox or System.Windows.Controls.Primitives.ButtonBase or ComboBox or ComboBoxItem))
        { ToggleGraph(); e.Handled = true; }
    }

    private void NavigatorDoubleClick(object sender, MouseButtonEventArgs e) => OpenNavigatorItem(sender);
    private void NavigatorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OpenNavigatorItem(sender);
    }

    private void OpenNavigatorItem(object sender)
    {
        ulong? address = (sender as DataGrid)?.SelectedItem switch
        {
            FunctionRow function => function.Address,
            PeImport import => import.SlotAddress,
            PeExport { Forwarder: null } export => export.Address,
            PeExport export => Report($"{export.Name} is forwarded to {export.Forwarder}. Its code is in that other DLL."),
            StringRow text => text.Address,
            PeSection section => section.Address,
            SearchHit hit => hit.Address,
            CodeAnalysis.SymbolRow symbol => symbol.Address,
            _ => null
        };
        if (address is not ulong target) return;
        Navigate(target);
        if (_analysis!.XrefsTo(target).Count > 0) XrefTabs.SelectedIndex = 0;
    }

    private ulong? Report(string message)
    {
        ShowStatus(message);
        return null;
    }

    /// <summary>The address a navigator row stands for, for showing its references.</summary>
    private static ulong? AddressOf(object? item) => item switch
    {
        FunctionRow function => function.Address,
        PeImport import => import.SlotAddress,
        PeExport { Forwarder: null } export => export.Address,
        StringRow text => text.Address,
        PeSection section => section.Address,
        SearchHit hit => hit.Address,
        CodeAnalysis.SymbolRow symbol => symbol.Address,
        _ => null
    };

    /// <summary>Selecting a function, import, export, string, or symbol fills the References panel for that address.</summary>
    private void NavigatorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_analysis is null || AddressOf((sender as DataGrid)?.SelectedItem) is not ulong address) return;
        XrefToGrid.ItemsSource = _analysis.XrefsTo(address);
        XrefFromGrid.ItemsSource = _analysis.XrefsFrom(address);
    }

    private void StringUseClick(object sender, RoutedEventArgs e)
    {
        if (_analysis is null || StringGrid.SelectedItem is not StringRow text) return;
        var xrefs = _analysis.XrefsTo(text.Address);
        if (xrefs.Count == 0) { Navigate(text.Address); ShowStatus("Nothing in the code references this string; showing the bytes instead."); return; }
        Navigate(xrefs[0].From);
        XrefTabs.SelectedIndex = 0;
        ShowStatus(xrefs.Count == 1
            ? "Jumped to the one place in the code that uses this string."
            : $"Jumped to the first of {xrefs.Count} places that use this string. The rest are in References → To here.");
    }

    private void StringBytesClick(object sender, RoutedEventArgs e)
    {
        if (StringGrid.SelectedItem is StringRow text) Navigate(text.Address);
    }

    private void XrefDoubleClick(object sender, MouseButtonEventArgs e) => OpenXref(sender);
    private void XrefKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OpenXref(sender);
    }

    private void OpenXref(object sender)
    {
        if ((sender as DataGrid)?.SelectedItem is not CodeXref xref) return;
        Navigate(sender == XrefToGrid ? xref.From : xref.To);
    }

    // ---------- Names, comments, notes ----------

    private void RenameClick(object sender, RoutedEventArgs e) => Rename();
    private void NameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; Rename(); }
        else if (e.Key == Key.Escape) { e.Handled = true; ListingGrid.Focus(); }
    }

    private void Rename()
    {
        if (_analysis is null || SelectedRow is not ListingRow row) return;
        try
        {
            var generated = _analysis.UserNames.ContainsKey(row.Address) ? null : _analysis.NameOf(row.Address);
            var text = NameBox.Text.Trim();
            if (text == generated) { ShowStatus("Type a new name first."); return; }
            _analysis.Rename(row.Address, text);
            Refresh(row.Address);
            ShowStatus(text.Length == 0 ? $"Removed your name at 0x{row.Address:X}." : $"Renamed 0x{row.Address:X} to {text}. Every reference now uses it.");
            ListingGrid.Focus();
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    private void CommentClick(object sender, RoutedEventArgs e) => Comment();
    private void CommentKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; Comment(); }
        else if (e.Key == Key.Escape) { e.Handled = true; ListingGrid.Focus(); }
    }

    private void Comment()
    {
        if (_analysis is null || SelectedRow is not ListingRow row) return;
        try
        {
            _analysis.SetComment(row.Address, CommentBox.Text);
            Refresh(row.Address);
            ShowStatus(CommentBox.Text.Trim().Length == 0 ? "Comment removed." : "Comment saved for this session. Save notes keeps it.");
            ListingGrid.Focus();
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    private void Refresh(ulong select)
    {
        // Keep an AI answer on screen while the listing redraws with the new name or comment.
        var (title, text, actions) = (ExplainTitle.Text, ExplainText.Text, AiActions.Visibility);
        ShowListing(_listingStart, select);
        RefreshNavigator();
        if (_analysis is not null) SymbolGrid.ItemsSource = _analysis.Symbols(SymbolFilter.Text);
        RefreshBookmarks();
        if (actions == Visibility.Visible) (ExplainTitle.Text, ExplainText.Text, AiActions.Visibility) = (title, text, actions);
    }

    // ---------- Database ----------

    /// <summary>Loads this file's saved database, if it has one, and shows its notes.</summary>
    private void LoadDatabase(CodeAnalysis analysis)
    {
        _databaseFailed = false;
        try { _database.Reload(analysis); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            _databaseFailed = true;
            Log($"This file's database couldn't be read ({error.Message}). It won't be overwritten; use Database › Restore backup or Clear.");
        }
        _savedRevision = analysis.Revision;
        _loadingNotes = true;
        FileNotesBox.Text = analysis.FreeNotes;
        _loadingNotes = false;
        RefreshBookmarks();
    }

    /// <summary>Saves the database when something changed. Quiet saves (the timer, closing) only report problems.</summary>
    private bool SaveDatabase(bool quiet)
    {
        if (_analysis is not { } analysis || DemoProgram.IsDemo(analysis.Image)) return false;
        if (quiet && (analysis.Revision == _savedRevision || _databaseFailed)) return false;
        try
        {
            _database.Save(analysis);
            _savedRevision = analysis.Revision;
            _databaseFailed = false;
            if (!quiet) ShowStatus($"Database saved: {analysis.UserNames.Count:N0} names, {analysis.Comments.Count:N0} comments, {analysis.Bookmarks.Count:N0} bookmarks.");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _databaseFailed = true;
            ShowStatus($"Couldn't save the database: {error.Message}", true);
            return false;
        }
    }

    private void DatabaseButtonClick(object sender, RoutedEventArgs e)
    {
        if (DatabaseButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = DatabaseButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void DatabaseMenuClick(object sender, RoutedEventArgs e) => await DatabaseAction((sender as MenuItem)?.Tag as string ?? "");

    private async Task DatabaseAction(string action)
    {
        if (_analysis is not { } analysis) return;
        var demo = DemoProgram.IsDemo(analysis.Image);
        try
        {
            switch (action)
            {
                case "save":
                    if (demo) { ShowStatus("The demo isn't saved to a database. Use Export database to keep a copy."); return; }
                    if (SaveDatabase(quiet: false)) Log("Saved the database");
                    return;
                case "reload":
                    if (demo || !_database.Exists(analysis)) { ShowStatus("This file has no saved database yet. It's created the first time you name, comment, or bookmark something."); return; }
                    if (analysis.Revision != _savedRevision && !Confirm("Reload the database? Changes since the last save will be lost.")) return;
                    LoadDatabase(analysis);
                    break;
                case "restore":
                    if (demo || !_database.HasBackup(analysis)) { ShowStatus("There is no backup yet. One is made each time the database is saved over an older copy."); return; }
                    if (!Confirm("Go back to the backup database? What you have now becomes the backup, so you can restore again to undo this.")) return;
                    SaveDatabase(quiet: true);
                    _database.RestoreBackup(analysis);
                    LoadDatabase(analysis);
                    break;
                case "clear":
                    if (!Confirm("Remove every name, comment, bookmark, and note you added to this file? The current database stays as the backup, so Restore backup database can bring it back.")) return;
                    SaveDatabase(quiet: true);
                    if (demo) analysis.ClearNotes(); else _database.Clear(analysis);
                    LoadDatabase(analysis);
                    break;
                case "export":
                {
                    var dialog = new SaveFileDialog { Filter = "Disassembly database|*.json", FileName = $"{Path.GetFileNameWithoutExtension(analysis.Image.Name)}-database.json" };
                    if (dialog.ShowDialog(this) != true) return;
                    await File.WriteAllTextAsync(dialog.FileName, analysis.SaveNotes());
                    ShowStatus($"Exported {analysis.UserNames.Count:N0} names, {analysis.Comments.Count:N0} comments, and {analysis.Bookmarks.Count:N0} bookmarks.");
                    return;
                }
                case "import":
                {
                    var dialog = new OpenFileDialog { Filter = "Disassembly database or notes|*.json" };
                    if (dialog.ShowDialog(this) != true) return;
                    if (new System.IO.FileInfo(dialog.FileName).Length > NotesDatabase.MaxFileBytes) throw new ArgumentException("The file is larger than 8 MiB.");
                    var count = analysis.LoadNotes(await File.ReadAllTextAsync(dialog.FileName));
                    _loadingNotes = true;
                    FileNotesBox.Text = analysis.FreeNotes;
                    _loadingNotes = false;
                    Refresh(_current);
                    ShowStatus($"Imported {count:N0} entries and added them to what you had.");
                    return;
                }
                case "folder":
                    Directory.CreateDirectory(_database.Folder);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{_database.Folder}\"") { UseShellExecute = true });
                    return;
                default:
                    return;
            }
            Refresh(_current);
            var verb = action switch { "reload" => "Reloaded", "restore" => "Restored the backup", _ => "Cleared" };
            ShowStatus($"{verb}: {analysis.UserNames.Count:N0} names, {analysis.Comments.Count:N0} comments, {analysis.Bookmarks.Count:N0} bookmarks.");
            Log($"{verb} the database");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException or System.ComponentModel.Win32Exception)
        { ShowStatus(error.Message, true); }
    }

    private bool Confirm(string question) =>
        MessageBox.Show(this, question, "Database", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

    // ---------- Bookmarks ----------

    private void RefreshBookmarks()
    {
        if (BookmarkGrid is null) return;
        var rows = _analysis?.BookmarkRows() ?? [];
        BookmarkGrid.ItemsSource = rows;
        if (BookmarksTab.Header is StackPanel { Children: [TextBlock title, ..] }) title.Text = rows.Count == 0 ? "Bookmarks" : $"Bookmarks ({rows.Count:N0})";
    }

    private void ToggleBookmark(ulong address)
    {
        if (_analysis is null) return;
        try
        {
            var added = _analysis.ToggleBookmark(address);
            Refresh(_current);
            ShowStatus(added ? $"Bookmarked {_analysis.Describe(address)}. It's listed on the Bookmarks tab." : $"Removed the bookmark at 0x{address:X}.");
            Log(added ? "Bookmarked" : "Removed bookmark", address);
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    private void BookmarkMenuClick(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is ListingRow row) ToggleBookmark(row.Address);
    }

    private void BookmarkDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (BookmarkGrid.SelectedItem is CodeAnalysis.BookmarkRow row) Navigate(row.Address);
    }

    private void BookmarkKeyDown(object sender, KeyEventArgs e)
    {
        if (BookmarkGrid.SelectedItem is not CodeAnalysis.BookmarkRow row) return;
        if (e.Key == Key.Enter) { e.Handled = true; Navigate(row.Address); }
        else if (e.Key == Key.Delete) { e.Handled = true; ToggleBookmark(row.Address); }
    }

    // ---------- Calculator ----------

    private void Calculate(string expression)
    {
        if (_analysis is not { } analysis) return;
        var value = ExpressionCalculator.Evaluate(expression, name =>
            name.Equals("base", StringComparison.OrdinalIgnoreCase) || name.Equals("imagebase", StringComparison.OrdinalIgnoreCase) ? analysis.Image.ImageBase
            : name.Equals("here", StringComparison.OrdinalIgnoreCase) || name == "$" ? SelectedRow?.Address ?? _current
            : analysis.Resolve(name));
        ExplainTitle.Text = $"? {expression.Trim()}";
        ExplainText.Text = string.Join("\n", ExpressionCalculator.Explain(value, analysis)) +
            "\n\nType g followed by the hex value to go there, or ? again for another sum. Names, here ($), and base work in sums.";
        AiActions.Visibility = Visibility.Collapsed;
        Log($"? {expression.Trim()} = 0x{value:X}", value >= analysis.Image.ImageBase && value - analysis.Image.ImageBase < (ulong)analysis.Image.ImageSize ? value : null);
        ShowStatus($"= 0x{value:X} ({value:N0})");
    }

    private void CalcMenuClick(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not ListingRow row) return;
        CommandBox.Text = $"? 0x{row.Address:X} - base";
        CommandBox.Focus();
        CommandBox.CaretIndex = CommandBox.Text.Length;
        ShowStatus("Edit the sum and press Enter. \"base\" is the image base, so this gives the offset from it (RVA).");
    }

    // ---------- Hex view ----------

    private void InspectClick(object sender, RoutedEventArgs e)
    {
        if (_analysis is null) return;
        var image = _analysis.Image;
        var section = image.SectionAt(_current);
        if (section is null || section.RawSize == 0 || image.FileOffset(_current) < 0)
        {
            ShowStatus("This address has no bytes in the file to inspect.", true);
            return;
        }
        var relative = (int)(_current - section.Address);
        var windowStart = section.RawSize <= Snapshot.MaxBytes ? 0 : Math.Clamp(relative - Snapshot.MaxBytes / 2, 0, section.RawSize - Snapshot.MaxBytes);
        var length = Math.Min(section.RawSize - windowStart, Snapshot.MaxBytes);
        var bytes = image.Bytes.Slice(section.FileOffset + windowStart, length);
        var snapshot = new Snapshot($"{image.Name} {section.Name}", bytes, section.Address + (ulong)windowStart, image.ImageBase);
        var inspector = new SnapshotInspector(snapshot);
        if (!_bookmarks.TryGetValue(inspector.Fingerprint, out var marks)) _bookmarks.Add(inspector.Fingerprint, marks = []);
        new InspectorWindow(inspector, relative - windowStart, true, marks) { Owner = this }.ShowDialog();
    }

    // ---------- Help and tutorial ----------

    private void HelpClick(object sender, RoutedEventArgs e)
    {
        ShowHelp((sender as Button)?.Tag as string ?? "Overview");
        if (sender is Button button) HelpBubble.Show(button, ExplainTitle.Text, ExplainText.Text);
        e.Handled = true;
    }

    private void ShowHelp(string topic)
    {
        var (title, body) = InstructionGuide.Help(topic);
        ExplainTitle.Text = title;
        ExplainText.Text = body;
    }

    private void TutorialClick(object sender, RoutedEventArgs e) => ShowTutorial(0);
    private void TutorialPrevClick(object sender, RoutedEventArgs e) => ShowTutorial(_tutorialStep - 1);
    private void TutorialNextClick(object sender, RoutedEventArgs e)
    {
        if (_tutorialStep == 0 && _analysis?.Image.Name.StartsWith("demo.exe") != true)
        {
            DemoClick(sender, e);
            return;
        }
        ShowTutorial(_tutorialStep + 1);
    }

    private void TutorialCloseClick(object sender, RoutedEventArgs e)
    {
        _tutorialStep = -1;
        TutorialPanel.Visibility = Visibility.Collapsed;
        Highlight(null);
    }

    private void ShowTutorial(int step)
    {
        var steps = InstructionGuide.Tutorial;
        if (step < 0 || step >= steps.Count) return;
        _tutorialStep = step;
        var current = steps[step];
        TutorialPanel.Visibility = Visibility.Visible;
        TutorialTitle.Text = $"{current.Title}   ({step + 1} of {steps.Count})";
        TutorialText.Text = current.Body;
        TutorialPrev.IsEnabled = step > 0;
        TutorialNext.IsEnabled = step + 1 < steps.Count;
        TutorialNext.Content = step == 0 && _analysis?.Image.Name.StartsWith("demo.exe") != true ? "Load demo ▶" : "Next ▶";
        ShowHelp(current.Focus);
        CenterTabs.SelectedItem = current.Focus switch { "Graph" => GraphTab, "FileOverview" => OverviewTab, _ => ListingTab };
        switch (current.Focus)
        {
            case "Graph" when _analysis is not null: Navigator.SelectedItem = FunctionsTab; Navigate(DemoProgram.CheckValue, record: false); break;
            case "Functions": Navigator.SelectedItem = FunctionsTab; break;
            case "Strings": Navigator.SelectedItem = StringsTab; break;
            case "Sections": Navigator.SelectedItem = SectionsTab; break;
            case "Listing" when step == 1 && _analysis is not null: Navigate(_analysis.Image.EntryPoint, record: false); break;
        }
        Highlight(current.Focus);
    }

    private void Highlight(string? focus)
    {
        var accent = (Brush)FindResource("Accent");
        NavigatorFrame.BorderBrush = focus is "Functions" or "Strings" or "Sections" or "Imports" ? accent : Brushes.Transparent;
        ListingFrame.BorderBrush = focus is "Listing" or "Graph" or "FileOverview" ? accent : (Brush)FindResource("Line");
        NotesFrame.BorderBrush = focus == "Notes" ? accent : (Brush)FindResource("Line");
        AiFrame.BorderBrush = focus == "AI" ? accent : (Brush)FindResource("Line");
        XrefFrame.BorderBrush = focus is "Functions" or "Strings" ? accent : (Brush)FindResource("Line");
        OpenButton.BorderBrush = DemoButton.BorderBrush = focus == "Open" ? accent : (Brush)new BrushConverter().ConvertFrom("#49685C")!;
    }

    // ---------- Shared ----------

    private void UpdateButtons()
    {
        if (OpenButton is null || FitButton is null || OverviewExportButton is null) return;
        var ready = !_busy && _analysis is not null;
        OpenButton.IsEnabled = DemoButton.IsEnabled = TutorialButton.IsEnabled = !_busy;
        GotoBox.IsEnabled = GotoButton.IsEnabled = InspectButton.IsEnabled = DatabaseButton.IsEnabled = ready;
        EarlierButton.IsEnabled = LaterButton.IsEnabled = ready;
        CommandBox.IsEnabled = CommandRun.IsEnabled = SearchBox.IsEnabled = SearchButton.IsEnabled = ready;
        DumpAddress.IsEnabled = DumpFollow.IsEnabled = SymbolFilter.IsEnabled = FileNotesBox.IsEnabled = ready;
        RenameButton.IsEnabled = CommentButton.IsEnabled = NameBox.IsEnabled = CommentBox.IsEnabled = ready && SelectedRow is not null;
        var asking = _aiRequest is not null;
        AskAiButton.IsEnabled = ready && !asking && _ai.IsReady;
        CopyBriefButton.IsEnabled = ready && !asking;
        AiQuestion.IsEnabled = AiQuestionText.IsEnabled = !asking;
        AiCancelButton.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
        AiSetupButton.Visibility = Owner is MainWindow ? Visibility.Visible : Visibility.Collapsed;
        ExportReportButton.IsEnabled = OverviewExportButton.IsEnabled = ready && _overview is not null;
        ZoomInButton.IsEnabled = ZoomOutButton.IsEnabled = FitButton.IsEnabled = GraphToListingButton.IsEnabled = ready && _graph is not null;
        BackButton.IsEnabled = ready && _back.Count > 0;
        ForwardButton.IsEnabled = ready && _forward.Count > 0;
    }

    private void ShowStatus(string message, bool error = false)
    {
        Status.Text = message;
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "Muted");
    }
}
