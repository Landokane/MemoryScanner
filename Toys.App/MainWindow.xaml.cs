using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Toys.Core;
using Toys.Sources;
using Microsoft.Win32;
using ScanType = Toys.Core.ValueType;

namespace Toys.App;

public partial class MainWindow : Window
{
    private static readonly HttpClient ModelClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    }) { Timeout = TimeSpan.FromSeconds(90) };
    /// <summary>Local models can take minutes to load and answer, so Ollama gets the long timeout.</summary>
    private readonly LocalScanModel _model = new(new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = AiConnection.LocalTimeout });
    private readonly CloudScanModel _cloudModel = new(ModelClient);
    private readonly AiConnection _ai = new(ModelClient);
    private readonly List<ScanAddon> _addons = [];
    private readonly Dictionary<string, ObservableCollection<SnapshotBookmark>> _bookmarks = new(StringComparer.Ordinal);
    private CoachingTopic _coachingTopic = CoachingTopic.Workflow;
    private ScanSession _session = new();
    private Snapshot? _snapshot;
    private ScanResult? _result;
    private AddonWindow? _addonWindow;
    private IReadOnlyList<GuidedProgress>? _guidedSteps;
    private IReadOnlyList<ScanMatch> _shown = Array.Empty<ScanMatch>();
    private int _page;
    private CancellationTokenSource? _operation;
    private bool _canNarrow;
    private int _demoStep;
    private readonly ObservableCollection<SavedRow> _saved = [];
    private readonly ListCollectionView _savedView;
    private AppSettings _settings = AppSettings.Load();

    /// <summary>A value type as shown in the dropdown, with a friendly name such as "Text (UTF-16)".</summary>
    private sealed record TypeChoice(ScanType Type)
    {
        public override string ToString() => ValueTypes.Label(Type);
    }

    private static readonly TypeChoice[] TypeChoices = Enum.GetValues<ScanType>().Select(type => new TypeChoice(type)).ToArray();
    private ScanType? SelectedType => (TypeBox.SelectedItem as TypeChoice)?.Type;
    private void SelectType(ScanType type) => TypeBox.SelectedItem = TypeChoices.First(choice => choice.Type == type);

    /// <summary>A comparison as shown in the dropdown, in the order a beginner reaches for them.</summary>
    private sealed record ModeChoice(CompareMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly ModeChoice[] ModeChoices = new[]
    {
        CompareMode.Exact, CompareMode.Unknown, CompareMode.BiggerThan, CompareMode.SmallerThan, CompareMode.Between,
        CompareMode.Formula, CompareMode.Changed, CompareMode.Unchanged, CompareMode.Increased, CompareMode.Decreased,
        CompareMode.IncreasedBy, CompareMode.DecreasedBy
    }.Select(mode => new ModeChoice(mode, CompareModes.Label(mode))).ToArray();

    private CompareMode SelectedMode => (ModeBox.SelectedItem as ModeChoice)?.Mode ?? CompareMode.Exact;
    private void SelectMode(CompareMode mode) => ModeBox.SelectedItem = ModeChoices.First(choice => choice.Mode == mode);

    /// <summary>One row of the saved-address list. Description, group, color, display, and watch are editable in the grid.</summary>
    public sealed class SavedRow(SavedAddress entry) : INotifyPropertyChanged
    {
        private string _address = "";
        private string _value = "";
        private string _change = "";
        private Snapshot? _snapshot;
        public SavedAddress Entry { get; private set; } = entry;
        public string Description
        {
            get => Entry.Description;
            set { Entry = Entry with { Description = SavedAddresses.Clean(value) }; Changed(nameof(Description)); }
        }
        public string Group
        {
            get => Entry.Group;
            set { Entry = Entry with { Group = SavedAddresses.CleanGroup(value) }; Changed(nameof(Group)); }
        }
        public string Color
        {
            get => Entry.Color;
            set { Entry = Entry with { Color = value ?? "" }; Changed(nameof(Color)); }
        }
        public ValueDisplay Display
        {
            get => Entry.Display;
            set { Entry = Entry with { Display = value }; Changed(nameof(Display)); _change = ""; Value = SavedAddresses.ReadValue(_snapshot, Entry); }
        }
        public bool Watch
        {
            get => Entry.Watch;
            set { Entry = Entry with { Watch = value }; Changed(nameof(Watch)); if (!value) { _change = ""; Changed(nameof(ValueText)); Changed(nameof(RowTip)); } }
        }
        public string FileOffset => Entry.FileOffsetText;
        public string TypeText => Entry.TypeText;
        public string Address { get => _address; private set { _address = value; Changed(nameof(Address)); } }
        public string Value { get => _value; private set { _value = value; Changed(nameof(Value)); Changed(nameof(ValueText)); Changed(nameof(RowTip)); } }

        /// <summary>The value with a ▲ or ▼ when a watched number changed since the last capture you opened.</summary>
        public string ValueText => _change.Length == 0 ? Value : $"{Value}  {_change}";

        public string RowTip => _change.Length == 0
            ? (Entry.Watch ? "Watching: changes are marked when you open another capture." : "Tick Watch to see when this value changes between captures.")
            : $"Changed since the last capture you opened: {_change}";

        public void Refresh(Snapshot? snapshot)
        {
            var before = Value;
            // Same capture again (for example after a scan): keep the existing change marker.
            var sameFile = _snapshot is not null && snapshot is not null && _snapshot.Bytes.Equals(snapshot.Bytes);
            _snapshot = snapshot;
            Address = SavedAddresses.AddressText(snapshot, Entry);
            var now = SavedAddresses.ReadValue(snapshot, Entry);
            if (!sameFile) _change = Entry.Watch && before.Length > 0 && now.Length > 0 && now != before ? Arrow(before, now) : "";
            Value = now;
        }

        private static string Arrow(string before, string now) =>
            double.TryParse(before, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var a) &&
            double.TryParse(now, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b)
                ? (b > a ? $"▲ was {before}" : $"▼ was {before}")
                : $"● was {before}";

        public override string ToString() => $"{Description}: {Value}";
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>The results and Scan assistant row never shrinks below this; a scroll bar appears instead.</summary>
    public const double LowerAreaMinHeight = 410;

    public MainWindow()
    {
        Theme.Apply(_settings.LightTheme);
        InitializeComponent();
        ThemePicker.SelectedIndex = Theme.IsLight ? 1 : 0;
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 16);
        TypeBox.ItemsSource = TypeChoices;
        ModeBox.ItemsSource = ModeChoices;
        ApplyDefaults();
        _savedView = new ListCollectionView(_saved) { IsLiveGrouping = true };
        _savedView.LiveGroupingProperties.Add(nameof(SavedRow.Group));
        SavedGrid.ItemsSource = _savedView;
        ColorColumn.ItemsSource = SavedAddresses.Colors;
        DisplayColumn.ItemsSource = Enum.GetValues<ValueDisplay>();
        _saved.CollectionChanged += (_, args) =>
        {
            SavedHeader.Text = _saved.Count == 0 ? "Saved addresses" : $"Saved addresses ({_saved.Count})";
            foreach (var row in args.NewItems?.OfType<SavedRow>() ?? [])
                row.PropertyChanged += (_, change) => { if (change.PropertyName == nameof(SavedRow.Group)) UpdateGrouping(); };
            UpdateGrouping();
            UpdateButtons();
        };
        if (_settings.StartAdvanced) WorkspaceMode.SelectedIndex = 1;
        RestoreAutoSavedList();
        ShowHelp("Guide");
        ApplyWorkspace();
        UpdateButtons();
    }

    private async void OpenClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Raw snapshots|*.bin;*.raw;*.mem|All files|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync("Loading snapshot…", async cancellation =>
        {
            var snapshot = await new RawFileSource(dialog.FileName).ReadAsync(cancellation);
            var reset = _demoStep != 0 || _debugProcess is not null;
            _debugProcess = null;
            DetachLive();
            _demoStep = 0;
            SetSnapshot(snapshot, reset);
        });
    }

    private async void DemoClick(object sender, RoutedEventArgs e) =>
        await RunAsync("Loading demo…", async cancellation =>
        {
            var snapshot = await new DemoSource(false).ReadAsync(cancellation);
            _debugProcess = null;
            DetachLive();
            SetSnapshot(snapshot, true);
            _demoStep = 1;
            SelectType(ScanType.Int32);
            SelectMode(CompareMode.Exact);
            OrderBox.SelectedIndex = 0;
            AlignBox.IsChecked = true;
            HexBox.IsChecked = NotBox.IsChecked = CompareFirstBox.IsChecked = false;
            FromOffsetBox.Clear(); ToOffsetBox.Clear(); LastDigitsBox.Clear();
            ValueBox.Text = "100";
        });

    private async void AdvanceClick(object sender, RoutedEventArgs e) =>
        await RunAsync("Loading next capture…", async cancellation =>
        {
            SetSnapshot(await new DemoSource(true).ReadAsync(cancellation), false);
            _demoStep = 2;
            if (_canNarrow) SelectMode(CompareMode.Decreased);
        });

    private void SetSnapshot(Snapshot snapshot, bool reset)
    {
        _snapshot = snapshot;
        if (reset)
        {
            _session = new ScanSession();
            _canNarrow = false;
            HistoryList.ItemsSource = null;
        }
        _result = null;
        _addonWindow?.ResultChanged(null);
        _guidedSteps = null;
        SetPage(0, Array.Empty<ScanMatch>());
        SnapshotName.Text = $"{snapshot.Name} · {snapshot.Bytes.Length:N0} bytes";
        StartAddress.Text = $"0x{snapshot.Start:X}";
        ModuleBase.Text = snapshot.ModuleBase is ulong address ? $"0x{address:X}" : "";
        ShowStatus(_canNarrow ? "Choose a comparison and run Next Scan, or start a First Scan." : "Choose a comparison and run First Scan.");
        RefreshSaved();
        UpdateValueFields();
        ShowCoach();
    }

    private async void FirstClick(object sender, RoutedEventArgs e) => await ScanAsync(true);
    private async void NextClick(object sender, RoutedEventArgs e) => await ScanAsync(false);

    private Task ScanAsync(bool first) => RunAsync("Scanning snapshot…", async cancellation =>
    {
        if (_snapshot is null || SelectedType is not ScanType type) return;
        var mode = SelectedMode;

        var snapshot = _snapshot with
        {
            Start = NumericText.Address(StartAddress.Text),
            ModuleBase = string.IsNullOrWhiteSpace(ModuleBase.Text) ? null : NumericText.Address(ModuleBase.Text)
        };
        var value = mode == CompareMode.Between ? $"{ValueBox.Text.Trim()}..{ValueBox2.Text.Trim()}" : ValueBox.Text;
        var options = CurrentOptions(type);
        var extras = ReadExtras(first);
        var (result, rows) = await Task.Run(() =>
        {
            var scanned = first ? _session.First(snapshot, options, mode, value, extras, cancellation)
                : _session.Next(snapshot, options, mode, value, extras, cancellation);
            return (scanned, scanned.Matches);
        }, cancellation);
        _canNarrow = true;
        ShowResult(result, rows);
    });

    private void ShowResult(ScanResult result, IReadOnlyList<ScanMatch> rows, IReadOnlyList<GuidedProgress>? guide = null)
    {
        _result = result;
        _addonWindow?.ResultChanged(result);
        TypeColumn.Visibility = result.Options.Type == ScanType.All ? Visibility.Visible : Visibility.Collapsed;
        _guidedSteps = guide;
        SetPage(0, rows);
        var count = result.Count == 1 ? "1 match" : $"{result.Count:N0} matches";
        ShowStatus(count);
        var history = _session.History;
        HistoryList.ItemsSource = history;
        HistoryList.SelectedItem = history.LastOrDefault();
        UpdateValueFields();
        ShowCoach();
    }

    private async void UndoClick(object sender, RoutedEventArgs e) =>
        await RunAsync("Restoring the previous scan…", async _ =>
        {
            var restored = _session.Undo();
            var rows = await Task.Run(() => restored.Matches);
            SelectType(restored.Options.Type);
            OrderBox.SelectedIndex = restored.Options.LittleEndian ? 0 : 1;
            AlignBox.IsChecked = restored.Options.Aligned;
            SelectMode(CompareMode.Changed);
            ShowResult(restored, rows);
            ShowStatus($"Stepped back to {restored.Count:N0} matches. The open capture is ready for another comparison." +
                (_session.CanUndo ? " You can undo again." : ""));
        }, canCancel: false);

    private void SetPage(int page, IReadOnlyList<ScanMatch> rows)
    {
        _page = page;
        _shown = rows;
        Matches.ItemsSource = rows;
        PageInfo.Text = _result is { PageCount: > 0 } result ? $"Page {page + 1:N0} of {result.PageCount:N0}" : "No pages";
        PageNumber.Text = _result is { PageCount: > 0 } ? (page + 1).ToString() : "";
    }

    private async void PrevPageClick(object sender, RoutedEventArgs e) => await GoToPageAsync(_page - 1);
    private async void NextPageClick(object sender, RoutedEventArgs e) => await GoToPageAsync(_page + 1);
    private async void GoPageClick(object sender, RoutedEventArgs e) => await GoToRequestedPageAsync();
    private async void PageNumberKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await GoToRequestedPageAsync();
    }

    private async Task GoToRequestedPageAsync()
    {
        if (_result is not { PageCount: > 0 } result) return;
        if (!int.TryParse(PageNumber.Text, out var page) || page < 1 || page > result.PageCount)
        {
            ShowStatus($"Enter a page from 1 to {result.PageCount:N0}.", true);
            return;
        }
        await GoToPageAsync(page - 1);
    }

    private Task GoToPageAsync(int page)
    {
        if (_result is not ScanResult result || page < 0 || page >= result.PageCount || page == _page)
            return Task.CompletedTask;
        return RunAsync("Loading results page…", async _ =>
        {
            var rows = await Task.Run(() => result.ReadPage(page));
            SetPage(page, rows);
            ShowStatus($"{result.Count:N0} matches · showing {page * ScanResult.PageSize + 1:N0}–{page * ScanResult.PageSize + rows.Count:N0}");
        }, canCancel: false);
    }

    private void SummaryClick(object sender, RoutedEventArgs e)
    {
        CoachFocus.SelectedIndex = 0;
        ShowSummary();
    }

    private CoachingFocus SelectedFocus => CoachFocus.SelectedIndex switch
    {
        1 => CoachingFocus.NextFilter,
        2 => CoachingFocus.Control,
        3 => CoachingFocus.Troubleshoot,
        4 => CoachingFocus.Question,
        _ => CoachingFocus.Results
    };

    private bool HasQuestion => QuestionBox is not null && !string.IsNullOrWhiteSpace(QuestionBox.Text);

    private bool CanExplain => SelectedFocus == CoachingFocus.Question
        ? HasQuestion
        : _result is not null || SelectedFocus is CoachingFocus.Control or CoachingFocus.Troubleshoot;

    private string? Question => SelectedFocus == CoachingFocus.Question ? QuestionBox.Text : null;

    private void CoachChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelHint is null) return;
        ShowCoach();
        UpdateButtons();
    }

    private void ShowCoach()
    {
        var asking = SelectedFocus == CoachingFocus.Question;
        AiScopeText.Text = asking ? "Optional AI · scan totals and your question" : "Optional AI · scan totals only";
        if (asking)
        {
            AssistantTitle.Text = "Your question";
            AssistantText.Text = "Type a question below and press Enter or Ask, for example \"Why did I get zero matches?\" or \"Should I use Float32?\"\n\n" +
                "If you've connected a model (Advanced), Ask uses it. Otherwise the built-in coach answers, and Copy brief puts your question " +
                "and the scan totals on the clipboard for any AI chat. Your snapshot bytes are never sent.";
            Dispatcher.BeginInvoke(() => QuestionBox.Focus(), System.Windows.Threading.DispatcherPriority.Input);
            return;
        }
        if (SelectedFocus == CoachingFocus.Results) { ShowSummary(); return; }
        AssistantTitle.Text = SelectedFocus switch
        {
            CoachingFocus.NextFilter => "Next filter",
            CoachingFocus.Control => "Control lesson",
            _ => "Troubleshooting"
        };
        AssistantText.Text = ScanAdvice.Coach(_result, SelectedFocus, _coachingTopic);
    }

    private void RootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateRootHeight();
    private void RootPartSizeChanged(object sender, SizeChangedEventArgs e) => UpdateRootHeight();

    /// <summary>
    /// Fills the window when it is tall enough. When it isn't, the page keeps room for the results and the Scan assistant
    /// and scrolls instead of squashing them, while the results list keeps its own scrolling.
    /// </summary>
    private void UpdateRootHeight()
    {
        if (RootScroll is null || RootGrid is null || HeaderPanel is null || TopPanels is null) return;
        var margin = RootGrid.Margin.Top + RootGrid.Margin.Bottom;
        var needed = HeaderPanel.ActualHeight + HeaderPanel.Margin.Top + HeaderPanel.Margin.Bottom +
            TopPanels.ActualHeight + TopPanels.Margin.Top + TopPanels.Margin.Bottom + LowerAreaMinHeight;
        var height = Math.Max(RootScroll.ViewportHeight > 0 ? RootScroll.ViewportHeight : RootScroll.ActualHeight, needed + margin) - margin;
        if (double.IsFinite(height) && height > 0 && Math.Abs(RootGrid.Height - height) > 0.5) RootGrid.Height = height;
    }

    private void ThemePickerChanged(object sender, SelectionChangedEventArgs e)
    {
        var light = ThemePicker.SelectedIndex == 1;
        if (light == Theme.IsLight) return;
        Theme.Apply(light);
        _settings.LightTheme = Theme.IsLight;
        try { _settings.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void WorkspaceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProviderSettings is not null) ApplyWorkspace();
    }

    private void ApplyWorkspace()
    {
        var advanced = WorkspaceMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        AddressSettings.Visibility = OrderSettings.Visibility = AlignmentSettings.Visibility =
            AddonsButton.Visibility = DisassemblyButton.Visibility = InspectButton.Visibility = InspectorInfo.Visibility = ProviderSettings.Visibility =
            PageNumber.Visibility = GoPage.Visibility = AddressColumn.Visibility = ModuleColumn.Visibility =
            MoreOptions.Visibility = ExportAllButton.Visibility = advanced;
    }

    private void ToolsClick(object sender, RoutedEventArgs e)
    {
        if (_snapshot is not Snapshot snapshot) { ShowStatus("Open a capture first, or click Demo.", true); return; }
        try
        {
            var current = snapshot with
            {
                Start = NumericText.Address(StartAddress.Text),
                ModuleBase = string.IsNullOrWhiteSpace(ModuleBase.Text) ? null : NumericText.Address(ModuleBase.Text)
            };
            var previous = _result is not null && _result.Capture.Bytes.Equals(snapshot.Bytes) ? _result.PreviousCapture : null;
            var at = Matches.SelectedItem is ScanMatch match ? NumericText.Address(match.FileOffset)
                : SavedGrid.SelectedItem is SavedRow row ? row.Entry.FileOffset : 0UL;
            var start = at < (ulong)snapshot.Bytes.Length ? (int)at : 0;
            var tab = (sender as FrameworkElement)?.Tag as string ?? "Hex";
            new CaptureToolsWindow(current, previous, _saved.Select(row => row.Entry).ToArray(), OrderBox.SelectedIndex == 0, start, AddSavedEntry, tab)
            { Owner = this }.Show();
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    /// <summary>Adds an address from another window (for example a structure field) to the saved list.</summary>
    private void AddSavedEntry(SavedAddress entry)
    {
        if (_saved.Count >= SavedAddresses.MaxEntries) { ShowStatus($"The list holds at most {SavedAddresses.MaxEntries:N0} addresses.", true); return; }
        if (_saved.Any(row => row.Entry.FileOffset == entry.FileOffset && row.Entry.Type == entry.Type && row.Entry.Length == entry.Length)) return;
        var added = new SavedRow(entry);
        added.Refresh(SavedSnapshot());
        _saved.Add(added);
        ShowStatus($"Added \"{entry.Description}\" to Saved addresses.");
    }

    private void InspectClick(object sender, RoutedEventArgs e) => OpenInspector((Matches.SelectedItem as ScanMatch)?.FileOffset);

    private void OpenInspector(string? fileOffset)
    {
        if (_snapshot is not Snapshot snapshot) return;
        try
        {
            var inspector = _result?.Inspect() ?? new SnapshotInspector(snapshot with
            {
                Start = NumericText.Address(StartAddress.Text),
                ModuleBase = string.IsNullOrWhiteSpace(ModuleBase.Text) ? null : NumericText.Address(ModuleBase.Text)
            });
            var offset = fileOffset is null ? 0 : inspector.Resolve(fileOffset, false);
            if (!_bookmarks.TryGetValue(inspector.Fingerprint, out var bookmarks))
                _bookmarks.Add(inspector.Fingerprint, bookmarks = []);
            new InspectorWindow(inspector, offset, OrderBox.SelectedIndex == 0, bookmarks) { Owner = this }.ShowDialog();
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    private void CopyBriefClick(object sender, RoutedEventArgs e)
    {
        if (!CanExplain) return;
        var counts = _guidedSteps?.Select(step => step.Remaining).ToArray();
        try
        {
            Clipboard.SetText(ScanAdvice.Brief(_result, counts, SelectedFocus, _coachingTopic, Question));
            ShowStatus("Scan brief copied. Paste it into an AI chat of your choice.");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowStatus("The clipboard is busy. Try Copy brief again.", true);
        }
        catch (ArgumentException error) { ShowStatus(error.Message, true); }
    }

    private void QuestionChanged(object sender, TextChangedEventArgs e)
    {
        if (QuestionHint is not null) QuestionHint.Visibility = HasQuestion ? Visibility.Collapsed : Visibility.Visible;
        UpdateButtons();
    }

    private void QuestionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        QuestionAskClick(sender, e);
    }

    /// <summary>Asks the connected model when there is one; otherwise answers from the built-in lessons.</summary>
    private void QuestionAskClick(object sender, RoutedEventArgs e)
    {
        if (!HasQuestion || !QuestionAskButton.IsEnabled) return;
        if (SelectedFocus != CoachingFocus.Question) CoachFocus.SelectedIndex = 4;
        if (ModelPicker.SelectedItem is AssistantModel && _operation is null && (!SelectedCloud.HasValue || ApiKey.Password.Length > 0))
        {
            AskClick(sender, e);
            return;
        }
        string question;
        try { question = ScanAdvice.CleanQuestion(QuestionBox.Text); }
        catch (ArgumentException error) { ShowStatus(error.Message, true); return; }
        AssistantTitle.Text = "Built-in coach";
        var answer = ScanAdvice.AnswerOffline(question, _result);
        var hint = ModelPicker.SelectedItem is AssistantModel && SelectedCloud.HasValue
            ? "\n\nYour model wasn't used because the API key box is empty. Paste your key in Advanced, then ask again."
            : "\n\nFor a fuller answer, open Advanced, choose a provider, select Find models and pick a model; Ask then uses it. Or select Copy brief and paste your question into any AI chat.";
        AssistantText.Text = (answer ?? "The built-in coach doesn't have a lesson that matches that question.") + hint;
        ShowStatus(answer is null ? "No built-in lesson matched. Try Copy brief or a connected model." : "Built-in answer shown.");
    }

    private void AddonsClick(object sender, RoutedEventArgs e)
    {
        if (_addonWindow is { IsLoaded: true })
        {
            _addonWindow.Activate();
            return;
        }
        _addonWindow = new AddonWindow(_addons, _result, _ai) { Owner = this };
        _addonWindow.Closed += (_, _) => _addonWindow = null;
        _addonWindow.Show();
    }


    private void SystemClick(object sender, RoutedEventArgs e)
    {
        var window = new SystemInspectionWindow(async path =>
        {
            var viewer = new DisassemblerWindow(_bookmarks, _ai) { Owner = this };
            viewer.Show();
            await viewer.OpenFileAsync(path);
        }) { Owner = this };
        window.Show();
    }

    private void DisassemblyClick(object sender, RoutedEventArgs e) =>
        new DisassemblerWindow(_bookmarks, _ai) { Owner = this }.Show();

    private async void GuidedClick(object sender, RoutedEventArgs e)
    {
        if (SelectedType is not ScanType type) return;
        var options = new ScanOptions(type, OrderBox.SelectedIndex == 0, AlignBox.IsChecked == true, _settings.AllTypes);
        var dialog = new GuidedWindow(options) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Completed is not GuidedRun guided) return;
        await RunAsync("Opening Smart Scan results…", async _ =>
        {
            var rows = await Task.Run(() => guided.Result.Matches);
            _debugProcess = null;
            _session = guided.Session;
            _demoStep = 0;
            _canNarrow = true;
            SetSnapshot(guided.Snapshot, false);
            SelectType(guided.Result.Options.Type);
            OrderBox.SelectedIndex = guided.Result.Options.LittleEndian ? 0 : 1;
            AlignBox.IsChecked = guided.Result.Options.Aligned;
            SelectMode(CompareMode.Changed);
            ShowResult(guided.Result, rows, guided.Steps);
        }, canCancel: false);
    }

    private void ShowSummary()
    {
        AssistantTitle.Text = "Scan summary";
        AssistantText.Text = ScanAdvice.Explain(_result);
        if (_guidedSteps is not null)
            AssistantText.Text += "\n\nAcross the captures\n" +
                string.Join("\n", _guidedSteps.Select(step => $"{step.Capture}. {step.Mode} · {step.Remaining:N0} remain"));
    }

    private void HelpClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as Button)?.Tag as string ?? "Guide";
        _coachingTopic = tag switch
        {
            "Snapshot" => CoachingTopic.Snapshot,
            "Start" => CoachingTopic.StartAddress,
            "Base" => CoachingTopic.ModuleBase,
            "Type" => CoachingTopic.ValueType,
            "Compare" => CoachingTopic.Comparison,
            "Order" => CoachingTopic.ByteOrder,
            "Align" => CoachingTopic.Alignment,
            "Results" => CoachingTopic.Results,
            "Inspector" => CoachingTopic.Inspector,
            "AI" => CoachingTopic.Assistant,
            _ => CoachingTopic.Workflow
        };
        if (tag != "Guide" && SelectedFocus != CoachingFocus.Question) CoachFocus.SelectedIndex = 2;
        ShowHelp(tag);
        if (tag != "Guide" && sender is Button button) HelpBubble.Show(button, AssistantTitle.Text, AssistantText.Text);
        e.Handled = true;
    }

    private void ShowHelp(string topic)
    {
        var (title, body) = topic switch
        {
            "Snapshot" => ("What is a snapshot?", "A snapshot is a saved block of bytes from one moment. Open any saved file up to 1 GB. Big files take longer to scan and use more memory, and keep fewer undo steps. To compare two captures, use files with the same size and byte layout."),
            "Start" => ("Start address", "Use 0x0 if you only know the file offset. If you know where the first byte was mapped, enter that address. The Address column adds it to the file offset."),
            "Base" => ("Module base", "This is the starting address of the module that owns the bytes. Leave it blank if you only need file offsets. Module offset = address − module base."),
            "Type" => ("Value type", "How the bytes are read.\n\n• Int32 (4 bytes) is the best first guess for whole numbers like health or gold. Int8/16/64 are smaller or larger; U types can't be negative.\n• Float32 and Float64 hold decimals. Use Between or Bigger/Smaller than with them, since Exact rarely matches a decimal.\n• Text finds letters stored one byte each; Text (UTF-16) finds Windows-style two-byte text. Untick Case sensitive to ignore capitals.\n• Byte array finds an exact run of bytes in hex, such as 48 8B 05, with ?? for any byte.\n• All searches several number types at once (choose which in Settings) and shows the type that matched in each row.\n\nTick Hex to type whole numbers in hexadecimal without 0x."),
            "Compare" => ("Comparison", "Start with First Scan:\n• Exact value when you know the number.\n• Unknown initial value when you don't.\n• Bigger than, Smaller than, or Between when you only know roughly. Between is best for decimals.\n• Formula for anything else: value % 10 == 0, or value > 100 and value < 5000.\n\nThen narrow with Next Scan after the value changes:\n• Changed or Unchanged when you only know whether it moved.\n• Increased or Decreased when you know the direction.\n• Increased by or Decreased by when you know exactly how much (for example, you took 25 damage).\n• Formula with previous, such as value == previous * 2.\n\nTick Not to keep the opposite: Not Exact 0 keeps every non-zero value. Text and byte arrays use Exact, Changed, or Unchanged."),
            "Saved" => ("Saved addresses", "Keep the positions you care about, with your own labels.\n\n• Double-click a result (or select rows and choose Add selected result) to save it. Add address manually lets you type an offset or address yourself.\n• Click a description or group to edit it. Rows with the same group are listed together.\n• Pick a Color to highlight a row, and Show as to see a number in hex, signed, or unsigned.\n• Tick Watch to get ▲ or ▼ when the value changes as you open each capture.\n• Table notes hold anything you want to remember, and are saved with the list.\n• Save list and Load list use a JSON file. Settings can keep the list between sessions.\n\nThis list only reads values. Nothing is written to any file or program."),
            "History" => ("Scan history", "Every scan in this session is listed in order, with the comparison you used and how many matches were left. The last line is the current result.\n\nSelect an earlier step and choose Go back to this step (or double-click it) to return to it. The steps after it are removed. Undo scan steps back one at a time.\n\nThe last " + ScanSession.MaxHistory + " scans are kept."),
            "Order" => ("Byte order", "Byte order describes how a multi-byte number is laid out. Choose Little endian for the demo. For your own captures, use the order documented by the exporter."),
            "ScanOptions" => ("More scan options", "Extra ways to narrow a scan (Advanced):\n\n• From offset / To offset: only look inside part of the file, such as 0x1000 to 0x2000.\n• Last digits: keep only addresses ending in certain hex digits, such as C. Use it once you know where a value tends to sit; it makes scans faster and smaller.\n• Compare to first scan: Next Scan compares with the capture from your First Scan instead of the previous one. Good when a value goes back to where it started.\n\nThese stay on until you clear them; the heading shows how many are on."),
            "Align" => ("Alignment", "With alignment on, an Int32 scan checks file offsets 0, 4, 8, and so on. Turn it off if a value may start between those offsets. That checks every byte position."),
            "Workflow" => ("First Scan, Next Scan, and Undo", ScanAdvice.Lesson(CoachingTopic.Workflow)),
            "Results" => ("Reading your results", ScanAdvice.Lesson(CoachingTopic.Results)),
            "Inspector" => ("Snapshot Inspector", ScanAdvice.Lesson(CoachingTopic.Inspector)),
            "AI" => ("AI coaching", ScanAdvice.Lesson(CoachingTopic.Assistant)),
            _ => ("Quick start", "1. Click Load demo to open a practice snapshot.\n\n2. Click First Scan to find three Int32 values equal to 100.\n\n3. Click Advance demo, then Next Scan. One value dropped from 100 to 75.\n\n4. File offset measures bytes from the start of the snapshot. Module offset measures bytes from the module base.\n\nTry Undo scan, choose Increased, then run Next Scan again.")
        };
        AssistantTitle.Text = title;
        AssistantText.Text = body;
    }

    private CloudProvider? SelectedCloud => ProviderBox.SelectedIndex switch
    {
        1 => CloudProvider.OpenAI,
        2 => CloudProvider.Anthropic,
        3 => CloudProvider.OpenRouter,
        _ => null
    };

    private void ProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelHint is null) return;
        ApiKey.Clear();
        KeyPanel.Visibility = SelectedCloud.HasValue ? Visibility.Visible : Visibility.Collapsed;
        ResetModelPicker();
    }

    private void ApiKeyChanged(object sender, RoutedEventArgs e)
    {
        if (ModelHint is not null) ResetModelPicker();
    }

    private void ModelPickerChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncAi();
        UpdateButtons();
    }

    // Shares the chosen provider, key, and model with the Disassembly window.
    private void SyncAi() => _ai.Update(SelectedCloud, SelectedCloud.HasValue ? ApiKey.Password : "", ModelPicker.SelectedItem as AssistantModel);

    /// <summary>Shows the AI settings so another window can send the user here to set them up.</summary>
    public void ShowAiSetup()
    {
        WorkspaceMode.SelectedIndex = 1;
        Activate();
        ProviderBox.Focus();
        ModelHint.Text = "Choose a provider, select Find models, then pick a model. The Disassembly window uses the same choice.";
    }

    private void ResetModelPicker()
    {
        ModelPicker.ItemsSource = null;
        SyncAi();
        ModelHint.Text = SelectedCloud.HasValue
            ? "Cloud requests send scan totals and may incur API charges."
            : "Start Ollama, then choose Find models.";
        UpdateButtons();
    }

    private async void FindModelsClick(object sender, RoutedEventArgs e)
    {
        var provider = SelectedCloud;
        var key = provider.HasValue ? ApiKey.Password : "";
        var previous = (ModelPicker.SelectedItem as AssistantModel)?.Id;
        await RunAsync("Finding available AI models…", async cancellation =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            ModelPicker.ItemsSource = null;
            try
            {
                var models = provider is CloudProvider cloud
                    ? await _cloudModel.ListAsync(cloud, key, timeout.Token)
                    : await _model.ListAsync(timeout.Token);
                ModelPicker.ItemsSource = models;
                ModelPicker.SelectedItem = models.FirstOrDefault(model => model.Id == previous)
                    ?? (provider.HasValue ? null : models.FirstOrDefault());
                ModelHint.Text = models.Count == 0 ? "No compatible models found."
                    : provider.HasValue ? "Choose a model. Ask AI sends scan totals and may incur API charges."
                    : $"{models.Count:N0} installed models. Sizes are shown on disk.";
                ShowStatus(models.Count == 1 ? "1 AI model found." : $"{models.Count:N0} AI models found.");
            }
            catch (HttpRequestException)
            {
                ModelHint.Text = provider.HasValue ? "Could not reach the provider's API."
                    : "Ollama is unavailable. Start it, then choose Find models.";
                ShowStatus(ModelHint.Text, true);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                ShowStatus("Model discovery timed out. Try Find models again.", true);
            }
        });
    }

    private async void AskClick(object sender, RoutedEventArgs e)
    {
        if (!CanExplain || ModelPicker.SelectedItem is not AssistantModel selected) return;
        var result = _result;
        var focus = SelectedFocus;
        var topic = _coachingTopic;
        var question = Question;
        var provider = SelectedCloud;
        var key = provider.HasValue ? ApiKey.Password : "";
        await RunAsync("Waiting for the selected AI model…", async cancellation =>
        {
            AssistantTitle.Text = $"{selected.Id} explanation";
            var what = focus == CoachingFocus.Question ? "your question and the scan totals" : "scan totals";
            AssistantText.Text = provider.HasValue ? $"Sending {what} to {provider}…" : $"Sending {what} to Ollama on this PC. A local model can take a minute or two.";
            try
            {
                var counts = _guidedSteps?.Select(step => step.Remaining).ToArray();
                AssistantText.Text = provider is CloudProvider cloud
                    ? await _cloudModel.ExplainAsync(cloud, key, selected, result, cancellation, counts, focus, topic, question)
                    : await _model.ExplainAsync(result, selected.Id, cancellation, counts, focus, topic, question);
                ShowStatus("AI explanation ready.");
            }
            catch (HttpRequestException)
            {
                ShowAiProblem(provider.HasValue ? "Could not reach the selected provider's API. Check your internet connection and API key."
                    : "Ollama isn't answering. Make sure Ollama is running (it shows in the system tray), then select Find models and try again.");
            }
            catch (OperationCanceledException)
            {
                ShowAiProblem(cancellation.IsCancellationRequested ? "AI answer canceled."
                    : "The model took too long to answer. A big local model can be slow, especially while a game is using the graphics card. Try a smaller model or ask again.");
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException)
            {
                ShowAiProblem(error.Message);
            }
        });
    }

    /// <summary>Keeps the reason an AI request failed on screen, instead of a status line that is easy to miss.</summary>
    private void ShowAiProblem(string message)
    {
        AssistantTitle.Text = "The AI didn't answer";
        AssistantText.Text = message + (SelectedFocus == CoachingFocus.Question
            ? "\n\nYour question is still in the box below, so you can just press Ask again." : "");
        ShowStatus(message, true);
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        var rows = _shown;
        if (rows.Count == 0) return;
        var dialog = new SaveFileDialog { Filter = "CSV file|*.csv", FileName = "memory-scan.csv" };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync("Exporting CSV…", async _ =>
        {
            await File.WriteAllTextAsync(dialog.FileName, ScanCsv.Format(rows));
            ShowStatus($"Exported {rows.Count:N0} rows to {Path.GetFileName(dialog.FileName)}.");
        }, canCancel: false);
    }

    private void CancelClick(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateValueFields();
        UpdateButtons();
    }

    /// <summary>Shows the value boxes the selected comparison needs and explains what it keeps.</summary>
    private void UpdateValueFields()
    {
        if (ValueBox2 is null || ModeHelp is null) return;
        var mode = SelectedMode;
        var between = mode == CompareMode.Between;
        AndText.Visibility = ValueBox2.Visibility = between ? Visibility.Visible : Visibility.Collapsed;
        var type = SelectedType ?? ScanType.Int32;
        var pattern = ValueTypes.IsPattern(type);
        ValueLabel.Content = between ? "Val_ue range" : mode is CompareMode.IncreasedBy or CompareMode.DecreasedBy ? "Amo_unt"
            : mode == CompareMode.Formula ? "Fo_rmula" : type == ScanType.ByteArray ? "B_ytes (hex)" : pattern ? "Te_xt" : "Val_ue";
        ValueBox.ToolTip = between ? "The lowest value to keep. Both ends of the range are included."
            : mode is CompareMode.IncreasedBy or CompareMode.DecreasedBy ? "How much the value changed since the previous capture, as a positive number."
            : mode == CompareMode.Formula ? ScanFormula.Help
            : type == ScanType.ByteArray ? "Bytes in hex, such as 48 8B 05. Use ?? for any byte."
            : pattern ? "The text to find, exactly as it appears."
            : "The number to compare with. Integers can use decimal or 0x hexadecimal.";
        var note = CompareModes.NeedsPrevious(mode) && !_canNarrow ? " Run a First Scan first: this compares with an earlier capture."
            : !CompareModes.CanStart(mode) ? " Use it with Next Scan."
            : mode == CompareMode.Unknown ? " First Scan only." : "";
        if (!ValueTypes.Supports(type, mode)) note = $" {ValueTypes.Label(type)} can use Exact, Changed, or Unchanged.";
        var typeNote = pattern || type == ScanType.All ? " " + ValueTypes.Explain(type) : "";
        if (mode == CompareMode.Formula) typeNote += " Use value and previous; for example value % 10 == 0.";
        ModeHelp.Text = (NotBox.IsChecked == true && mode != CompareMode.Unknown ? "Not: keeps the opposite. " : "") + CompareModes.Explain(mode) + note + typeNote;
    }

    private ScanOptions CurrentOptions(ScanType type) =>
        new(type, OrderBox.SelectedIndex == 0, AlignBox.IsChecked == true, _settings.AllTypes);

    /// <summary>Reads the Hex/Not/Case boxes and, in Advanced, the More scan options.</summary>
    private ScanExtras ReadExtras(bool first)
    {
        var advanced = WorkspaceMode.SelectedIndex == 1;
        ulong? Offset(TextBox box, string name)
        {
            if (!advanced || string.IsNullOrWhiteSpace(box.Text)) return null;
            try { return NumericText.Address(box.Text); }
            catch (ArgumentException) { throw new ArgumentException($"{name} needs a file offset in decimal or 0x hex, such as 0x1000."); }
        }
        var from = Offset(FromOffsetBox, "From offset");
        var to = Offset(ToOffsetBox, "To offset");
        if (from > to) throw new ArgumentException("From offset is after To offset. Swap them or clear one.");
        return new ScanExtras(
            Not: NotBox.IsChecked == true,
            HexInput: HexBox.IsChecked == true && HexBox.IsEnabled,
            CaseSensitive: CaseBox.IsChecked != false,
            FromOffset: from,
            ToOffset: to,
            LastDigits: advanced ? LastDigitsBox.Text : null,
            CompareToFirst: advanced && !first && CompareFirstBox.IsChecked == true);
    }

    private void TypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CaseBox is null || ModeHelp is null) return;
        var type = SelectedType ?? ScanType.Int32;
        CaseBox.Visibility = type is ScanType.Text or ScanType.Utf16Text ? Visibility.Visible : Visibility.Collapsed;
        HexBox.IsEnabled = ValueTypes.IsInteger(type) || type == ScanType.All;
        TypeBox.ToolTip = ValueTypes.Explain(type);
        UpdateValueFields();
        UpdateButtons();
    }

    private void ScanOptionClick(object sender, RoutedEventArgs e) => ScanOptionsChanged();
    private void ScanOptionTextChanged(object sender, TextChangedEventArgs e) => ScanOptionsChanged();

    private void ScanOptionsChanged()
    {
        if (MoreOptionsSummary is null || ModeHelp is null) return;
        var on = new[] { FromOffsetBox.Text, ToOffsetBox.Text, LastDigitsBox.Text }.Count(t => !string.IsNullOrWhiteSpace(t)) +
            (CompareFirstBox.IsChecked == true ? 1 : 0);
        MoreOptionsSummary.Text = on == 0 ? "" : $"· {on} on";
        UpdateValueFields();
        UpdateButtons();
    }

    /// <summary>Puts the Settings window's defaults into the scan controls.</summary>
    private void ApplyDefaults()
    {
        SelectType(_settings.DefaultType);
        SelectMode(_settings.DefaultMode);
        OrderBox.SelectedIndex = _settings.LittleEndian ? 0 : 1;
        AlignBox.IsChecked = _settings.Aligned;
        HexBox.IsChecked = _settings.HexInput;
        CaseBox.IsChecked = _settings.CaseSensitive;
        TypeChanged(this, null!);
    }

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_settings) { Owner = this };
        if (window.ShowDialog() != true) return;
        var allChanged = window.Result.AllTypes != _settings.AllTypes;
        _settings = window.Result;
        try { _settings.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Settings apply now but couldn't be saved: {error.Message}", true);
            return;
        }
        if (_result is null) ApplyDefaults();
        ShowStatus("Settings saved." + (allChanged && _result?.Options.Type == ScanType.All ? " Run a new First Scan to use the new All types." : "") +
            (_result is not null ? " New defaults apply to your next session or new capture." : ""));
    }

    private void WindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        (string Key, Button Button, Action Run)[] actions =
        [
            (_settings.FirstKey, FirstButton, () => FirstClick(this, new RoutedEventArgs())),
            (_settings.NextKey, NextButton, () => NextClick(this, new RoutedEventArgs())),
            (_settings.UndoKey, UndoButton, () => UndoClick(this, new RoutedEventArgs())),
            (_settings.AddSavedKey, AddSavedButton, () => AddSavedClick(this, new RoutedEventArgs())),
        ];
        foreach (var (key, button, run) in actions)
        {
            if (AppSettings.Gesture(key) is not KeyGesture gesture || !gesture.Matches(null, e)) continue;
            e.Handled = true;
            if (button.IsEnabled) run();
            else ShowStatus($"{button.Content.ToString()?.Replace("_", "")} isn't available right now.", true);
            return;
        }
    }


    private void MinimizeWindowClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeWindowClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindowClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_settings.AutoSaveList) return;
        try
        {
            if (_saved.Count == 0 && string.IsNullOrWhiteSpace(TableNotes.Text))
            {
                if (File.Exists(AppSettings.SavedListPath)) File.Delete(AppSettings.SavedListPath);
                return;
            }
            Directory.CreateDirectory(AppSettings.Folder);
            File.WriteAllText(AppSettings.SavedListPath, SavedAddresses.Save(_saved.Select(row => row.Entry), TableNotes.Text));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* closing anyway; nothing to show */ }
    }

    private void RestoreAutoSavedList()
    {
        if (!_settings.AutoSaveList || !File.Exists(AppSettings.SavedListPath)) return;
        try
        {
            if (new FileInfo(AppSettings.SavedListPath).Length > 1024 * 1024) return;
            var list = SavedAddresses.LoadList(File.ReadAllText(AppSettings.SavedListPath));
            foreach (var entry in list.Addresses.Take(SavedAddresses.MaxEntries)) _saved.Add(new SavedRow(entry));
            TableNotes.Text = list.Notes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowStatus("Your saved-address list from last time couldn't be read, so it starts empty.", true);
        }
    }

    private void UpdateGrouping()
    {
        var grouped = _saved.Any(row => row.Group.Length > 0);
        if (grouped == _savedView.GroupDescriptions.Count > 0) return;
        if (grouped) _savedView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SavedRow.Group)));
        else _savedView.GroupDescriptions.Clear();
    }

    private void TableNotesChanged(object sender, TextChangedEventArgs e)
    {
        if (NotesHeader is null) return;
        NotesHeader.Text = TableNotes.Text.Length == 0 ? "Table notes" : $"Table notes ({TableNotes.Text.Length:N0} characters)";
    }

    private void AddManualClick(object sender, RoutedEventArgs e)
    {
        ulong start = 0;
        try { if (!string.IsNullOrWhiteSpace(StartAddress.Text)) start = NumericText.Address(StartAddress.Text); }
        catch (ArgumentException) { }
        var type = SelectedType is ScanType chosen && chosen != ScanType.All ? chosen : ScanType.Int32;
        var window = new AddAddressWindow(start, type, OrderBox.SelectedIndex == 0, (Matches.SelectedItem as ScanMatch)?.FileOffset) { Owner = this };
        if (window.ShowDialog() != true || window.Result is not SavedAddress entry) return;
        if (_saved.Count >= SavedAddresses.MaxEntries) { ShowStatus($"The list holds at most {SavedAddresses.MaxEntries:N0} addresses.", true); return; }
        var row = new SavedRow(entry);
        row.Refresh(SavedSnapshot());
        _saved.Add(row);
        ResultTabs.SelectedItem = SavedTab;
        ShowStatus($"Added \"{entry.Description}\" at {entry.FileOffsetText}.");
    }

    private async void ExportAllClick(object sender, RoutedEventArgs e)
    {
        if (_result is not ScanResult result || result.Count == 0) return;
        var dialog = new SaveFileDialog { Filter = "CSV file|*.csv", FileName = "memory-scan-all.csv" };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync("Exporting every match…", async cancellation =>
        {
            await using (var writer = new StreamWriter(dialog.FileName))
                await ScanCsv.WriteAllAsync(result, writer, cancellation);
            ShowStatus($"Exported all {result.Count:N0} matches to {Path.GetFileName(dialog.FileName)}.");
        });
    }

    // ---------- Saved addresses ----------

    private Snapshot? SavedSnapshot()
    {
        if (_snapshot is not Snapshot snapshot) return null;
        try { return snapshot with { Start = NumericText.Address(StartAddress.Text) }; }
        catch (ArgumentException) { return snapshot; }
    }

    private void RefreshSaved()
    {
        var snapshot = SavedSnapshot();
        foreach (var row in _saved) row.Refresh(snapshot);
    }

    private void AddSaved(IEnumerable<ScanMatch> matches)
    {
        if (_result is not ScanResult result) return;
        var picked = matches.ToList();
        if (picked.Count == 0) { ShowStatus("Select one or more results first.", true); return; }
        var description = picked.Count == 1 ? SavedDescription.Text : null;
        var snapshot = SavedSnapshot();
        int added = 0, skipped = 0;
        foreach (var match in picked)
        {
            if (_saved.Count >= SavedAddresses.MaxEntries) { ShowStatus($"The list holds at most {SavedAddresses.MaxEntries:N0} addresses.", true); return; }
            var entry = SavedAddresses.FromMatch(match, result, description);
            if (_saved.Any(row => row.Entry.FileOffset == entry.FileOffset && row.Entry.Type == entry.Type &&
                row.Entry.LittleEndian == entry.LittleEndian && row.Entry.Length == entry.Length)) { skipped++; continue; }
            var row = new SavedRow(entry);
            row.Refresh(snapshot);
            _saved.Add(row);
            added++;
        }
        SavedDescription.Clear();
        ShowStatus(added == 0 ? "Already saved." :
            (added == 1 ? $"Saved {picked[0].FileOffset} as \"{_saved[^1].Description}\"." : $"Saved {added:N0} addresses.") +
            (skipped > 0 ? $" {skipped:N0} were already in the list." : "") + " See the Saved addresses tab.");
    }

    private void AddSavedClick(object sender, RoutedEventArgs e) => AddSaved(Matches.SelectedItems.OfType<ScanMatch>());

    private void MatchesDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Matches, source) is DataGridRow { Item: ScanMatch match })
            AddSaved([match]);
    }

    private void MatchesSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();
    private void SavedSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void RemoveSavedClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in SavedGrid.SelectedItems.OfType<SavedRow>().ToList()) _saved.Remove(row);
    }

    private void SavedDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SavedGrid.CurrentColumn?.IsReadOnly != true || SavedGrid.SelectedItem is not SavedRow row) return;
        if (row.Value == "outside this capture") { ShowStatus("That address is outside the open capture.", true); return; }
        OpenInspector(row.FileOffset);
    }

    private async void SaveListClick(object sender, RoutedEventArgs e)
    {
        if (_saved.Count == 0) return;
        var dialog = new SaveFileDialog { Filter = "Saved addresses|*.json", FileName = "saved-addresses.json" };
        if (dialog.ShowDialog(this) != true) return;
        var json = SavedAddresses.Save(_saved.Select(row => row.Entry), TableNotes.Text);
        await RunAsync("Saving the list…", async _ =>
        {
            await File.WriteAllTextAsync(dialog.FileName, json);
            ShowStatus($"Saved {_saved.Count:N0} addresses to {Path.GetFileName(dialog.FileName)}.");
        }, canCancel: false);
    }

    private async void LoadListClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Saved addresses|*.json|All files|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync("Loading the list…", async _ =>
        {
            var info = new FileInfo(dialog.FileName);
            if (info.Length > 1024 * 1024) throw new ArgumentException("That file is too large to be a saved-address list.");
            var list = SavedAddresses.LoadList(await File.ReadAllTextAsync(dialog.FileName));
            var entries = list.Addresses;
            if (list.Notes.Length > 0 && !TableNotes.Text.Contains(list.Notes, StringComparison.Ordinal))
                TableNotes.Text = TableNotes.Text.Length == 0 ? list.Notes : TableNotes.Text + Environment.NewLine + list.Notes;
            var snapshot = SavedSnapshot();
            int added = 0;
            foreach (var entry in entries)
            {
                if (_saved.Count >= SavedAddresses.MaxEntries) break;
                if (_saved.Any(row => row.Entry.FileOffset == entry.FileOffset && row.Entry.Type == entry.Type && row.Entry.Length == entry.Length)) continue;
                var row = new SavedRow(entry);
                row.Refresh(snapshot);
                _saved.Add(row);
                added++;
            }
            ResultTabs.SelectedItem = SavedTab;
            ShowStatus($"Added {added:N0} saved addresses from {Path.GetFileName(dialog.FileName)}." +
                (_snapshot is null ? " Open a capture to see their values." : ""));
        }, canCancel: false);
    }

    private void CopyMatchClick(object sender, RoutedEventArgs e)
    {
        if (Matches.SelectedItem is not ScanMatch match) return;
        var text = (sender as MenuItem)?.Tag as string == "Address" ? match.Address : match.FileOffset;
        try { Clipboard.SetText(text); ShowStatus($"Copied {text}."); }
        catch (System.Runtime.InteropServices.ExternalException) { ShowStatus("The clipboard is busy. Try again.", true); }
    }

    // ---------- History ----------

    private void ResultTabsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == ResultTabs) UpdateButtons();
    }

    private void HistorySelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();
    private async void HistoryDoubleClick(object sender, MouseButtonEventArgs e) => await RestoreSelectedAsync();
    private async void RestoreClick(object sender, RoutedEventArgs e) => await RestoreSelectedAsync();

    private Task RestoreSelectedAsync()
    {
        if (HistoryList.SelectedItem is not ScanStep step || step.Number == _session.History.LastOrDefault()?.Number)
            return Task.CompletedTask;
        return RunAsync("Going back to an earlier scan…", async _ =>
        {
            var restored = _session.RestoreTo(step.Number);
            var rows = await Task.Run(() => restored.Matches);
            SelectType(restored.Options.Type);
            OrderBox.SelectedIndex = restored.Options.LittleEndian ? 0 : 1;
            AlignBox.IsChecked = restored.Options.Aligned;
            SelectMode(CompareMode.Changed);
            ShowResult(restored, rows);
            ShowStatus($"Back at step {step.Number}: {restored.Count:N0} matches. Later steps were removed.");
        }, canCancel: false);
    }

    private async Task RunAsync(string pending, Func<CancellationToken, Task> action, bool canCancel = true)
    {
        if (_operation is not null) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        ShowStatus(pending);
        UpdateButtons();
        CancelButton.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Canceled. The last completed scan is available.");
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException)
        {
            ShowStatus(error.Message, true);
        }
        finally
        {
            _operation = null;
            CancelButton.Visibility = Visibility.Collapsed;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        if (FirstButton is null || ExportButton is null || ModelHint is null || RestoreButton is null || ExportAllButton is null ||
            AddManualButton is null || QuestionBox is null || AttachProcessButton is null || LiveProcessName is null) return;
        var idle = _operation is null;
        AttachDebugButton.IsEnabled = CaptureDebugButton.IsEnabled = DetachDebugButton.IsEnabled = idle;
        DebugProcessControls.Visibility = _debugProcess is null ? Visibility.Collapsed : Visibility.Visible;
        AttachProcessButton.IsEnabled = CaptureLiveButton.IsEnabled = DetachLiveButton.IsEnabled = idle;
        LiveProcessControls.Visibility = _liveSession is null ? Visibility.Collapsed : Visibility.Visible;
        LiveProcessName.Text = LiveProcessText;
        var mode = SelectedMode;
        OpenButton.IsEnabled = DemoButton.IsEnabled = StartAddress.IsEnabled = ModuleBase.IsEnabled = ScanControls.IsEnabled = idle;
        AdvanceButton.IsEnabled = idle && _demoStep == 1;
        var selected = SelectedType ?? ScanType.Int32;
        var supported = ValueTypes.Supports(selected, mode);
        FirstButton.IsEnabled = idle && _snapshot is not null && CompareModes.CanStart(mode) && supported &&
            !(ValueTypes.IsPattern(selected) && mode != CompareMode.Exact);
        NextButton.IsEnabled = idle && _canNarrow && mode != CompareMode.Unknown && supported;
        ExportAllButton.IsEnabled = idle && _result is { Count: > 0 };
        AddManualButton.IsEnabled = idle;
        ValueBox.IsEnabled = ValueBox2.IsEnabled = idle && CompareModes.NeedsValue(mode);
        AddSavedButton.IsEnabled = idle && _result is not null && Matches.SelectedItems.Count > 0;
        RemoveSavedButton.IsEnabled = idle && SavedGrid.SelectedItems.Count > 0;
        WriteSavedButton.IsEnabled = idle && _liveSession is not null && SavedGrid.SelectedItems.Count > 0;
        SaveListButton.IsEnabled = idle && _saved.Count > 0;
        LoadListButton.IsEnabled = idle;
        RestoreButton.IsEnabled = idle && HistoryList.SelectedItem is ScanStep step && step.Number != _session.History.LastOrDefault()?.Number;
        ExportButton.IsEnabled = idle && _shown.Count > 0;
        UndoButton.IsEnabled = idle && _session.CanUndo;
        var pages = _result?.PageCount ?? 0;
        PrevPage.IsEnabled = idle && _page > 0;
        NextPage.IsEnabled = idle && _page + 1 < pages;
        GoPage.IsEnabled = PageNumber.IsEnabled = idle && pages > 1;
        AskButton.IsEnabled = idle && CanExplain && ModelPicker.SelectedItem is AssistantModel;
        CopyBriefButton.IsEnabled = idle && CanExplain;
        QuestionAskButton.IsEnabled = QuestionBox.IsEnabled = idle;
        QuestionAskButton.IsEnabled &= HasQuestion;
        using var key = ApiKey.SecurePassword;
        FindModelsButton.IsEnabled = idle && (!SelectedCloud.HasValue || key.Length > 0);
        ModelPicker.IsEnabled = ProviderBox.IsEnabled = ApiKey.IsEnabled = idle;
        AddonsButton.IsEnabled = idle;
        ToolsButton.IsEnabled = idle && _snapshot is not null;
        GuidedButton.IsEnabled = idle;
        InspectButton.IsEnabled = idle && _snapshot is not null;
        WorkspaceMode.IsEnabled = CoachFocus.IsEnabled = idle;
    }

    private void ShowStatus(string message, bool error = false)
    {
        Status.Text = message;
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "Muted");
    }
}
