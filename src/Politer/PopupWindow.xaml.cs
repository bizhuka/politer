using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Politer.Core;
using Politer.Core.Ai;
using Politer.Core.Rewrite;
using Politer.Core.Text;

namespace Politer;

/// <summary>
/// The quick popup: one instruction box (empty = default "fix + make polite"), a live preview with
/// highlighted changes, and Replace / Copy / Retry.
/// </summary>
public partial class PopupWindow : Window
{
    private readonly RewriteTarget _target;
    private readonly AppSettings _settings;
    private readonly CopilotAcpClient _client;
    private readonly Func<CopilotOptions> _options;
    private readonly Action _saveSettings;
    private readonly HistoryStore? _history;
    private readonly string _appName;
    private readonly Native.POINT _anchor;
    private readonly StringBuilder _stream = new();
    private readonly DispatcherTimer _streamTimer;
    private CancellationTokenSource? _cts;
    private int _runId;
    private string? _result;
    private RewritePlan? _plan;
    private string? _resultInstruction;
    private string _resultText = "";
    private List<TextSpan> _resultBold = [];
    private string? _historyPath;
    private bool _busy, _applying, _closed, _userMoved, _menuOpen;
    private int _historyIndex = -1;

    public PopupWindow(RewriteTarget target, AppSettings settings, CopilotAcpClient client, Func<CopilotOptions> options,
        Action saveSettings, HistoryStore? history, string appName)
    {
        InitializeComponent();
        _target = target;
        _settings = settings;
        _client = client;
        _options = options;
        _saveSettings = saveSettings;
        _history = history;
        _appName = appName;
        // Fixed once: re-reading the mouse position later made the popup chase the cursor on resize.
        _anchor = target.Anchor ?? Native.CursorPosition();
        _streamTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(60), DispatcherPriority.Background, (_, _) => RenderStream(), Dispatcher);
        _streamTimer.Stop();

        Opacity = 0; // shown once positioned
        SourceText.Text = target.SourceLabel;
        Watermark.Text = $"{settings.DefaultInstruction}  — or type your own instruction";
        ShowChanges.IsChecked = settings.ShowChanges;
        ReplaceButton.IsEnabled = false;
        CopyButton.IsEnabled = false;
        UpdateModelButton();
        RenderOriginal();
        SetStatus(settings.AutoRun ? "" : "Press Enter to rewrite");

        Loaded += OnLoaded;
        SizeChanged += (_, _) => PositionNearAnchor();
        // Losing focus (a click elsewhere, a notification) must not throw the result away:
        // just let other windows cover the popup. Esc / ✕ / the next hotkey closes it.
        Activated += (_, _) => Topmost = true;
        Deactivated += (_, _) => { if (!_menuOpen) Topmost = false; };
        Closed += (_, _) => { _closed = true; _cts?.Cancel(); _streamTimer.Stop(); };
        PreviewKeyDown += Window_PreviewKeyDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PositionNearAnchor();
        Opacity = 1;
        Native.ForceForeground(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        Activate();
        Instruction.Focus();
        if (_settings.AutoRun) _ = RunAsync();
    }

    // ---------- AI run ----------

    private string EffectiveInstruction() =>
        string.IsNullOrWhiteSpace(Instruction.Text) ? _settings.DefaultInstruction : Instruction.Text.Trim();

    private async Task RunAsync()
    {
        string instruction = EffectiveInstruction();
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        int runId = ++_runId;

        _busy = true;
        _result = null;
        _plan = null;
        ReplaceButton.IsEnabled = false;
        CopyButton.IsEnabled = false;
        SetStatus($"Rewriting with {AppSettings.ModelLabel(_settings.Model)}…");
        var sw = Stopwatch.StartNew();

        try
        {
            string result = "";
            RewritePlan? plan = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                lock (_stream) _stream.Clear();
                _streamTimer.Start();
                _client.Options = _options();
                string prompt = PromptBuilder.Build(instruction, _target.ModelText, _target.HasTokens,
                    strictRetry: attempt > 0, boldKeyPhrases: _settings.BoldKeyPhrases);
                string raw = await _client.PromptAsync(prompt, chunk => { lock (_stream) _stream.Append(chunk); }, cts.Token);
                _streamTimer.Stop();
                if (runId != _runId || _closed) return;

                result = PromptBuilder.ParseResult(raw);
                plan = _target.Plan(result);
                if (plan.Ok || !_target.HasTokens) break;
                Log.Write($"Marker check failed ({plan.Error}); retrying.");
                SetStatus("Fixing links/images markers… retrying");
            }

            _result = result;
            _plan = plan;
            _resultInstruction = instruction;
            (_resultText, _resultBold) = DisplayVersion(result);
            Render();
            CopyButton.IsEnabled = _resultText.Length > 0;
            ReplaceButton.IsEnabled = plan!.Ok;

            string secs = $"{sw.Elapsed.TotalSeconds:0.0} s";
            if (!plan.Ok)
                SetStatus($"⚠ {plan.Error} You can still copy the text.", error: true);
            else if (plan.Edits.Count == 0 && plan.Bold.Count == 0)
                SetStatus($"Looks good already — no changes · {secs}");
            else
                SetStatus($"{AppSettings.ModelLabel(_settings.Model)} · {secs} · Enter to replace");
            SaveHistory(plan.Ok ? "Not applied" : "Not applied (links/images changed by AI)");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (runId != _runId || _closed) return;
            Log.Write("Rewrite failed: " + ex);
            RenderOriginal();
            SetStatus("⚠ " + ex.Message, error: true);
        }
        finally
        {
            if (runId == _runId)
            {
                _busy = false;
                _streamTimer.Stop();
            }
        }
    }

    /// <summary>What the user sees: markers removed, ** turned into bold ranges.</summary>
    private static (string Text, List<TextSpan> Bold) DisplayVersion(string modelOutput)
    {
        var (clean, bold) = Emphasis.Extract(RewritePlanner.NormalizeNewlines(modelOutput));
        var (trimmed, trimmedBold) = Emphasis.Trim(clean, bold);
        return RewritePlanner.StripTokens(trimmed, trimmedBold);
    }

    // ---------- Actions ----------

    private async void Replace()
    {
        if (_busy || _plan is not { Ok: true } plan || _applying) return;
        _applying = true;
        try
        {
            RememberInstruction();
            Log.Write($"Applying rewrite via {_target.GetType().Name} ({plan.Edits.Count} edits).");
            if (_target is ClipboardTarget)
            {
                Hide();
                await _target.ApplyAsync(plan);
                Close();
            }
            else
            {
                await _target.ApplyAsync(plan);
                Close();
                _target.RestoreFocus();
            }
            SaveHistory("Replaced");
            Log.Write("Rewrite applied.");
        }
        catch (Exception ex)
        {
            Log.Write("Replace failed: " + ex);
            if (!IsVisible) Show();
            _applying = false;
            SetStatus("⚠ Couldn't replace: " + ex.Message, error: true);
        }
    }

    private void Copy()
    {
        if (_resultText.Length == 0) return;
        ClipboardBackup.Try(() => { Clipboard.SetDataObject(ClipboardTarget.RichText(_resultText, _resultBold), true); return true; });
        RememberInstruction();
        SaveHistory("Copied");
        Close();
        _target.RestoreFocus();
    }

    private void RememberInstruction()
    {
        if (!string.IsNullOrWhiteSpace(Instruction.Text) && Instruction.Text.Trim() != _settings.DefaultInstruction)
        {
            _settings.Remember(Instruction.Text);
            _saveSettings();
        }
    }

    /// <summary>Writes the current prompt/reply to the 24-hour history (one file per rewrite, updated with the outcome).</summary>
    private void SaveHistory(string outcome)
    {
        if (_history == null || _result == null) return;
        try
        {
            var entry = new HistoryEntry(DateTime.Now, _appName, AppSettings.ModelLabel(_settings.Model),
                _resultInstruction ?? "", _target.DisplayText, BoldAsMarkdown(_resultText, _resultBold), outcome);
            _historyPath = _history.Save(entry, outcome == "Replaced" || outcome == "Copied" ? _historyPath : null);
        }
        catch (Exception ex) { Log.Write("History save failed: " + ex.Message); }
    }

    private static string BoldAsMarkdown(string text, IReadOnlyList<TextSpan> bold)
    {
        var sb = new StringBuilder(text);
        foreach (var s in bold.OrderByDescending(s => s.Start))
            sb.Insert(s.End, "**").Insert(s.Start, "**");
        return sb.ToString();
    }

    private void CloseAndReturn()
    {
        Close();
        _target.RestoreFocus();
    }

    // ---------- Rendering ----------

    private void RenderOriginal()
    {
        var p = new Paragraph();
        AddText(p, _target.DisplayText, (Brush)FindResource("Muted"));
        SetDocument(p);
    }

    private void RenderStream()
    {
        string text;
        lock (_stream) text = _stream.ToString();
        var (partial, bold) = DisplayVersion(PromptBuilder.ParseResult(text));
        if (partial.Length == 0) return;
        var p = new Paragraph();
        AddText(p, partial, (Brush)FindResource("Fg"), bold: bold, offset: 0);
        SetDocument(p);
        Preview.ScrollToEnd();
    }

    private void Render()
    {
        if (_result == null) { RenderOriginal(); return; }
        var p = new Paragraph();
        var fg = (Brush)FindResource("Fg");
        if (ShowChanges.IsChecked == true)
        {
            var del = (Brush)FindResource("DelFg");
            var insBg = (Brush)FindResource("InsBg");
            var insFg = (Brush)FindResource("InsFg");
            int pos = 0; // offset in the new text, to line up bold ranges
            foreach (var part in TextDiff.Diff(_target.DisplayText, _resultText))
            {
                switch (part.Kind)
                {
                    case DiffKind.Equal: AddText(p, part.Text, fg, bold: _resultBold, offset: pos); pos += part.Text.Length; break;
                    case DiffKind.Delete: AddText(p, part.Text, del, strike: true); break;
                    case DiffKind.Insert: AddText(p, part.Text, insFg, background: insBg, bold: _resultBold, offset: pos); pos += part.Text.Length; break;
                }
            }
        }
        else AddText(p, _resultText, fg, bold: _resultBold, offset: 0);
        SetDocument(p);
    }

    /// <summary>Adds text as runs; characters at <paramref name="offset"/>+i inside a bold span are bold.</summary>
    private static void AddText(Paragraph p, string text, Brush fg, bool strike = false, Brush? background = null,
        IReadOnlyList<TextSpan>? bold = null, int offset = 0)
    {
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\n') { p.Inlines.Add(new LineBreak()); i++; continue; }
            bool isBold = bold?.Any(s => s.Contains(offset + i)) == true;
            int j = i;
            while (j < text.Length && text[j] != '\n' && (bold?.Any(s => s.Contains(offset + j)) == true) == isBold) j++;
            var run = new Run(text[i..j]) { Foreground = fg };
            if (isBold) run.FontWeight = FontWeights.Bold;
            if (strike) run.TextDecorations = TextDecorations.Strikethrough;
            if (background != null) run.Background = background;
            p.Inlines.Add(run);
            i = j;
        }
    }

    private void SetDocument(Paragraph p)
    {
        p.Margin = new Thickness(0);
        Preview.Document.Blocks.Clear();
        Preview.Document.Blocks.Add(p);
    }

    private void SetStatus(string text, bool error = false)
    {
        Status.Text = text;
        Status.ToolTip = text.Length > 60 ? text : null;
        Status.Foreground = (Brush)FindResource(error ? "Error" : "Muted");
    }

    // ---------- Model picker ----------

    private void UpdateModelButton() => ModelButton.Content = AppSettings.ModelLabel(_settings.Model) + "  ▾";

    private void ModelButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ModelButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var id in AppSettings.KnownModels)
        {
            var item = new MenuItem { Header = AppSettings.ModelLabel(id), IsCheckable = true, IsChecked = id == _settings.Model };
            item.Click += (_, _) => SelectModel(id);
            menu.Items.Add(item);
        }
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) => { _menuOpen = false; Activate(); };
        menu.IsOpen = true;
    }

    private void CycleModel()
    {
        var models = AppSettings.KnownModels;
        int i = Array.IndexOf(models, _settings.Model);
        SelectModel(models[(i + 1) % models.Length]);
    }

    private void SelectModel(string id)
    {
        if (id == _settings.Model) return;
        _settings.Model = id; // remembered for the next popup and app start
        _saveSettings();
        UpdateModelButton();
        if (_busy || _result != null) { _ = RunAsync(); return; }
        SetStatus($"Model: {AppSettings.ModelLabel(id)} — starting…");
        _client.Options = _options();
        _ = _client.WarmUpAsync().ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            if (_closed || _busy || _result != null) return;
            if (t.IsFaulted) SetStatus("⚠ " + t.Exception!.GetBaseException().Message, error: true);
            else SetStatus($"Model: {AppSettings.ModelLabel(id)} — ready. Press Enter to rewrite");
        }));
    }

    // ---------- Input ----------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.Escape) { e.Handled = true; CloseAndReturn(); }
        else if (e.Key == Key.Enter && mods == ModifierKeys.Control) { e.Handled = true; Replace(); }
        else if (e.Key == Key.R && mods == ModifierKeys.Control) { e.Handled = true; _ = RunAsync(); }
        else if (e.Key == Key.C && mods == (ModifierKeys.Control | ModifierKeys.Shift)) { e.Handled = true; Copy(); }
        else if (e.Key == Key.M && mods == ModifierKeys.Control) { e.Handled = true; CycleModel(); }
        else if (e.Key == Key.D && mods == ModifierKeys.Control) { e.Handled = true; ShowChanges.IsChecked = ShowChanges.IsChecked != true; }
    }

    private void Instruction_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            bool sameInstruction = _resultInstruction == EffectiveInstruction();
            if (_plan is { Ok: true } && sameInstruction && !_busy) Replace();
            else if (!(_busy && sameInstruction)) _ = RunAsync();
        }
        else if ((e.Key == Key.Up || e.Key == Key.Down) && Keyboard.Modifiers == ModifierKeys.None && _settings.History.Count > 0)
        {
            bool browsing = _historyIndex >= 0 || Instruction.Text.Length == 0;
            if (!browsing) return;
            e.Handled = true;
            _historyIndex = e.Key == Key.Up
                ? Math.Min(_historyIndex + 1, _settings.History.Count - 1)
                : _historyIndex - 1;
            Instruction.Text = _historyIndex >= 0 ? _settings.History[_historyIndex] : "";
            Instruction.CaretIndex = Instruction.Text.Length;
        }
    }

    private void Instruction_TextChanged(object sender, TextChangedEventArgs e) =>
        Watermark.Visibility = Instruction.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void ShowChanges_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.ShowChanges = ShowChanges.IsChecked == true;
        _saveSettings();
        if (_result != null) Render();
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { _userMoved = true; DragMove(); }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseAndReturn();
    private void Retry_Click(object sender, RoutedEventArgs e) => _ = RunAsync();
    private void Copy_Click(object sender, RoutedEventArgs e) => Copy();
    private void Replace_Click(object sender, RoutedEventArgs e) => Replace();

    // ---------- Placement ----------

    private const double MaxPopupHeight = 560; // DIPs: header + instruction + 340 preview + footer + shadow
    private bool? _placeAbove;
    private double? _lastTop;

    private void PositionNearAnchor()
    {
        if (_userMoved) return;
        var anchor = _anchor;
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(anchor.X, anchor.Y)).WorkingArea;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double w = ActualWidth * scale, h = ActualHeight * scale;
        if (w <= 0 || h <= 0) return;

        const int margin = 12; // the window's own shadow margin, in DIPs
        double selectionTop = _target.AnchorTop ?? anchor.Y - 28 * scale;
        // Decide once, using the popup's maximum height, whether it opens below or above the
        // selection, so it doesn't jump while the result streams in and the window grows.
        _placeAbove ??= anchor.Y + MaxPopupHeight * scale > screen.Bottom && selectionTop - MaxPopupHeight * scale > screen.Top;

        double left = anchor.X - (margin + 16) * scale;
        double top = _placeAbove.Value ? selectionTop - h + margin * scale : anchor.Y - (margin - 4) * scale;
        // Above the selection the popup grows upward but never jumps back down when it shrinks.
        if (_placeAbove.Value && _lastTop is { } last) top = Math.Min(top, last);
        left = Math.Clamp(left, screen.Left, Math.Max(screen.Left, screen.Right - w));
        top = Math.Clamp(top, screen.Top, Math.Max(screen.Top, screen.Bottom - h));
        _lastTop = top;
        Left = left / scale;
        Top = top / scale;
    }
}
