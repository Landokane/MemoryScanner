using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Toys.Core;
using Microsoft.Win32;

namespace Toys.App;

public partial class AddonWindow : Window
{
    private readonly List<ScanAddon> _addons;
    private readonly AiConnection _ai;
    private ScanResult? _result;
    private CancellationTokenSource? _active;
    private CancellationTokenSource? _writing;

    public AddonWindow(List<ScanAddon> addons, ScanResult? result, AiConnection ai)
    {
        _addons = addons;
        _result = result;
        _ai = ai;
        InitializeComponent();
        Refresh(addons.FirstOrDefault());
        RunStatus.Text = result is null ? "Run a scan first to enable add-ons." : $"{result.Count:N0} matches available.";
        _ai.Changed += AiChanged;
        ShowAiInfo();
        Closing += (_, args) =>
        {
            _writing?.Cancel();
            if (_active is null) return;
            args.Cancel = true;
            _active.Cancel();
        };
        Closed += (_, _) => _ai.Changed -= AiChanged;
    }

    /// <summary>Called by the main window after each scan, so this window always works on the latest results.</summary>
    public void ResultChanged(ScanResult? result)
    {
        _result = result;
        UpdateControls();
        if (_active is not null) return;
        RunStatus.Text = result is null ? "Run a scan first to enable add-ons." : $"{result.Count:N0} matches available.";
        if (result is not null && AutoRunBox.IsChecked == true && AddonList.SelectedItem is ScanAddon) RunClick(this, new RoutedEventArgs());
    }

    // ---------- AI script writer ----------

    private void AiChanged(object? sender, EventArgs e) => Dispatcher.Invoke(() => { ShowAiInfo(); UpdateControls(); });

    private void ShowAiInfo() => AiInfo.Text = _ai.IsReady
        ? $"Uses {_ai.Summary}. Only your request and the scan totals are sent" + (_ai.SendsOffThisPc ? " to the provider" : "") +
          "; values, addresses, and file names are not. Describe what you want from the results in plain words."
        : "Pick an AI provider and model first: switch the main window to Advanced, then use the Scan assistant panel (Find models). " +
          "Ollama runs on this PC for free; OpenAI and Anthropic use your own API key.";

    private ScriptLanguage ScriptLanguageChoice => (ScriptLanguage)Math.Max(0, LanguageBox.SelectedIndex);

    private void RequestKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        if (WriteButton.IsEnabled) WriteClick(sender, e);
    }

    private async void WriteClick(object sender, RoutedEventArgs e)
    {
        if (_writing is not null) { _writing.Cancel(); return; }
        string prompt;
        try { prompt = ScriptWriter.Prompt(RequestBox.Text, _result); }
        catch (ArgumentException error) { AiStatus.Text = error.Message; return; }
        using var writing = new CancellationTokenSource();
        _writing = writing;
        WriteButton.Content = "Stop";
        AiStatus.Text = $"Asking {_ai.Summary} to write a {ScriptLanguageChoice} script…";
        try
        {
            var reply = await _ai.AskAsync(ScriptWriter.Instructions(ScriptLanguageChoice), prompt, 1800, writing.Token);
            CodeBox.Text = ScriptWriter.Clean(reply);
            AiStatus.Text = "Read the script before running it. Edit it here if you like, then choose Save and load.";
        }
        catch (OperationCanceledException) { AiStatus.Text = "Stopped."; }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Net.Http.HttpRequestException or JsonException)
        {
            AiStatus.Text = error.Message;
        }
        finally
        {
            _writing = null;
            WriteButton.Content = "_Write script";
            UpdateControls();
        }
    }

    private void CodeChanged(object sender, TextChangedEventArgs e) => UpdateControls();

    private void SaveScriptClick(object sender, RoutedEventArgs e)
    {
        var folder = Path.Combine(AppSettings.Folder, "Scripts");
        try { Directory.CreateDirectory(folder); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { folder = ""; }
        var extension = ScriptWriter.Extension(ScriptLanguageChoice);
        var dialog = new SaveFileDialog
        {
            Filter = $"{ScriptLanguageChoice} script|*{extension}",
            FileName = "ai-script" + extension,
            InitialDirectory = folder,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, CodeBox.Text);
            var addon = ScanAddon.OpenScript(dialog.FileName) with
            {
                Description = "Written with AI from: " + (RequestBox.Text.Length > 160 ? RequestBox.Text[..160] + "…" : RequestBox.Text)
            };
            var existing = _addons.FindIndex(item => string.Equals(item.ScriptPath, addon.ScriptPath, StringComparison.OrdinalIgnoreCase));
            if (existing < 0) _addons.Add(addon); else _addons[existing] = addon;
            Refresh(addon);
            AiStatus.Text = "Saved and loaded. Choose Run add-on when you're happy with it.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AiStatus.Text = error.Message;
        }
    }

    private async void OpenClick(object sender, RoutedEventArgs e)
    {
        var examples = Path.Combine(AppContext.BaseDirectory, "Addons");
        var dialog = new OpenFileDialog
        {
            Filter = "Scan add-ons and scripts|*.scanner-addon.json;*.lua;*.py;*.ps1;*.js;*.cjs",
            InitialDirectory = Directory.Exists(examples) ? examples : ""
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var chosen = dialog.FileName.EndsWith(".scanner-addon.json", StringComparison.OrdinalIgnoreCase)
                ? await ScanAddon.OpenManifestAsync(dialog.FileName)
                : ScanAddon.OpenScript(dialog.FileName);
            var existing = _addons.FindIndex(addon => string.Equals(addon.ScriptPath, chosen.ScriptPath, StringComparison.OrdinalIgnoreCase));
            if (existing < 0) _addons.Add(chosen);
            else _addons[existing] = chosen;
            Refresh(chosen);
            RunStatus.Text = _result is null ? "Loaded. Run a scan before running this add-on." : "Loaded and ready to run.";
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or JsonException)
        {
            RunStatus.Text = error.Message;
        }
    }

    private void Refresh(ScanAddon? chosen)
    {
        AddonList.ItemsSource = null;
        AddonList.ItemsSource = _addons;
        AddonList.SelectedItem = chosen;
        UpdateControls();
    }

    private void AddonChanged(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private void UpdateControls()
    {
        if (RunAddon is null || CancelAddon is null) return;
        var selected = AddonList.SelectedItem as ScanAddon;
        RunAddon.IsEnabled = _active is null && selected is not null && _result is not null;
        if (WriteButton is not null)
        {
            WriteButton.IsEnabled = _writing is not null || _ai.IsReady;
            SaveScriptButton.IsEnabled = _writing is null && !string.IsNullOrWhiteSpace(CodeBox.Text);
        }
        OpenAddon.IsEnabled = AddonList.IsEnabled = _active is null;
        CancelAddon.Visibility = _active is null ? Visibility.Collapsed : Visibility.Visible;
        Description.Text = selected?.Description ?? "Load a script or open a sample add-on from the Addons folder.";
        ScriptPath.Text = selected?.ScriptPath ?? "";
    }

    private async void RunClick(object sender, RoutedEventArgs e)
    {
        if (_active is not null || _result is not ScanResult result || AddonList.SelectedItem is not ScanAddon addon) return;
        using var run = new CancellationTokenSource();
        _active = run;
        UpdateControls();
        RunStatus.Text = $"Preparing {result.Count:N0} matches and running the add-on…";
        Output.Clear();
        try
        {
            var completed = await Task.Run(() => ScanAddonRunner.RunAsync(addon, result, run.Token), run.Token);
            Output.Text = completed.Output;
            if (!string.IsNullOrWhiteSpace(completed.ErrorOutput))
                Output.AppendText(Environment.NewLine + completed.ErrorOutput);
            RunStatus.Text = completed.ExitCode == 0 ? "Add-on finished." : $"Add-on exited with code {completed.ExitCode}.";
        }
        catch (OperationCanceledException)
        {
            RunStatus.Text = "Add-on run canceled.";
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or Win32Exception or TimeoutException or InvalidOperationException)
        {
            RunStatus.Text = error.Message;
        }
        finally
        {
            _active = null;
            UpdateControls();
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => _active?.Cancel();
}
