using System.Windows;
using Politer.Core;
using Politer.Core.Ai;
using Politer.Core.Diagnostics;
using Politer.Core.Office;

namespace Politer;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private AppSettings _settings = new();
    private CopilotAcpClient _client = null!;
    private HotkeyService _hotkeys = null!;
    private TrayIcon _tray = null!;
    private PopupWindow? _popup;
    private SnippetPicker? _picker;
    private SnippetsWindow? _snippetsWindow;
    private bool _capturing;
    private readonly HistoryStore _history = new(HistoryStore.DefaultFolder, TimeSpan.FromHours(24));
    private System.Windows.Threading.DispatcherTimer? _purgeTimer;

    private static readonly TimeSpan HintDuration = TimeSpan.FromSeconds(4);
    private SessionMarker? _marker;
    private const string OpenSettingsEvent = "Politer.OpenSettings";
    private SettingsWindow? _settingsWindow;

    private static string WorkDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Politer", "copilot-workdir");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _singleInstance = new Mutex(true, "Politer.SingleInstance", out bool first);
        if (!first)
        {
            // Starting Politer again (e.g. from the Start menu) opens the running instance's settings.
            try { EventWaitHandle.OpenExisting(OpenSettingsEvent).Set(); }
            catch { MessageBox.Show("Politer is already running (see the tray icon).", "Politer"); }
            Shutdown();
            return;
        }
        var openSettings = new EventWaitHandle(false, EventResetMode.AutoReset, OpenSettingsEvent);
        new Thread(() =>
        {
            while (openSettings.WaitOne()) Dispatcher.BeginInvoke(new Action(OpenSettings));
        }) { IsBackground = true, Name = "Politer.OpenSettings" }.Start();

        StartDiagnostics();

        Theme.Apply(Resources);
        _settings = AppSettings.Load();
        try { _history.MigrateFrom(HistoryStore.LegacyFolder); } catch (Exception ex) { Log.Write("History migration failed: " + ex.Message); }
        PurgeHistory();
        _purgeTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMinutes(30),
            System.Windows.Threading.DispatcherPriority.Background, (_, _) => PurgeHistory(), Dispatcher);
        _client = new CopilotAcpClient(BuildOptions());
        _client.Log += Log.Write;

        _tray = new TrayIcon();
        _tray.RewriteClicked += () => Dispatcher.BeginInvoke(new Action(OnHotkey));
        _tray.SnippetsClicked += () => Dispatcher.BeginInvoke(new Action(OpenSnippets));
        _tray.HistoryClicked += () => Dispatcher.BeginInvoke(new Action(() => TrayIcon.OpenFolder(_history.Folder)));
        _tray.SettingsClicked += () => Dispatcher.BeginInvoke(new Action(OpenSettings));
        _tray.RestartClicked += () => Dispatcher.BeginInvoke(new Action(RestartEngine));
        _tray.ExitClicked += () => Dispatcher.BeginInvoke(new Action(Shutdown));

        _hotkeys = new HotkeyService();
        _hotkeys.Pressed += OnHotkey;
        RegisterHotkey(notifyOnSuccess: !File.Exists(AppSettings.FilePath));
        _settings.Save();

        WarmUp();
#if DEBUG
        RunCrashTestIfRequested();
#endif
    }

    /// <summary>Records every way the app can end or freeze, and explains how the last session ended.</summary>
    private void StartDiagnostics()
    {
        Log.Configure(AppConfig.Load(AppPaths.DataFolder));
        _marker = new SessionMarker(Path.Combine(AppPaths.DataFolder, "politer.session"));
        DateTime? previous = _marker.Begin();

        Log.Write($"=== Politer {GetType().Assembly.GetName().Version} started (pid {Environment.ProcessId}, {Environment.ProcessPath}).");
        if (previous is { } lastAlive)
        {
            var bootTime = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            Log.Write(SessionMarker.Explain(lastAlive, bootTime, CrashEvidence.Find(lastAlive)));
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Write($"FATAL unhandled exception (terminating={args.IsTerminating}): {args.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Write("Unobserved task exception: " + args.Exception);
            args.SetObserved();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write("Unhandled UI exception (app keeps running): " + args.Exception);
            args.Handled = true;
        };
        SessionEnding += (_, args) => Log.Write($"Windows session ending ({args.ReasonSessionEnding}).");

        new Watchdog(Dispatcher, _marker).Start();
    }

#if DEBUG
    /// <summary>Lets the test suite trigger each failure mode: POLITER_TEST_CRASH=thread|ui|task|hang.</summary>
    private void RunCrashTestIfRequested()
    {
        switch (Environment.GetEnvironmentVariable("POLITER_TEST_CRASH"))
        {
            case "thread": new Thread(() => throw new InvalidOperationException("crash test: background thread")).Start(); break;
            case "ui": Dispatcher.BeginInvoke(new Action(() => throw new InvalidOperationException("crash test: UI thread"))); break;
            case "task":
                _ = Task.Run(() => throw new InvalidOperationException("crash test: task"));
                Task.Delay(1000).ContinueWith(_ => { GC.Collect(); GC.WaitForPendingFinalizers(); });
                break;
            case "hang": Dispatcher.BeginInvoke(new Action(() => Thread.Sleep(TimeSpan.FromSeconds(35)))); break;
            case "hint": HintWindow.Display("Release the keys to continue…", TimeSpan.FromSeconds(6)); break;
        }
    }
#endif

    private CopilotOptions BuildOptions() => new(
        CopilotAcpClient.Locate(_settings.CopilotPath) ?? "copilot",
        _settings.Model, _settings.ReasoningEffort, WorkDir);

    private void PurgeHistory()
    {
        try { _history.Purge(); } catch (Exception ex) { Log.Write("History purge failed: " + ex.Message); }
    }

    private void WarmUp()
    {
        _client.Options = BuildOptions();
        _ = Task.Run(async () =>
        {
            try { await _client.WarmUpAsync(); }
            catch (Exception ex)
            {
                Log.Write("Warm-up failed: " + ex.Message);
                Dispatcher.Invoke(() => _tray.Notify("Politer: Copilot CLI problem", ex.Message, error: true));
            }
        });
    }

    private void RegisterHotkey(bool notifyOnSuccess)
    {
        var gesture = HotkeyGesture.Parse(_settings.Hotkey) ?? HotkeyGesture.Default;
        _tray.SetHotkeyText(gesture.Display);
        if (!_hotkeys.Register(gesture))
        {
            Log.Write($"Hotkey {gesture} could not be registered.");
            _tray.Notify("Politer: shortcut unavailable",
                $"{gesture.Display} is already used by another app (e.g. Windows Terminal). Double-click the tray icon to pick another.", error: true);
        }
        else
        {
            Log.Write($"Hotkey {gesture} registered.");
            if (notifyOnSuccess) _tray.Notify("Politer is running", $"Select text anywhere and press {gesture.Display}.");
        }
    }

    private async void OnHotkey()
    {
        Log.Write($"Hotkey (capturing={_capturing}, popup={_popup != null}).");
        if (_capturing) return;
        if (_picker != null) { _picker.Close(); return; } // the shortcut again toggles the picker off
        if (_popup != null)
        {
            if (_popup.IsActive) return;
            _popup.Close(); // stale popup from an earlier selection; start over with the current one
        }
        _capturing = true;
        try
        {
            IntPtr fg = Native.GetForegroundWindow();
            string? process = Native.ProcessNameOf(fg);
            Log.Write($"Capturing the selection from {process}.");
            RewriteTarget? target = null;
            string? reason = null;

            if (string.Equals(process, "OUTLOOK", StringComparison.OrdinalIgnoreCase))
            {
                if (_settings.SnippetsOnEmptySelection)
                {
                    CaretInfo? caret = null;
                    try { caret = OutlookBridge.ProbeActiveSelection(out _); }
                    catch (Exception ex) { Log.Write("Outlook caret probe failed: " + ex.Message); }
                    if (caret is { IsEmpty: true })
                    {
                        var at = caret.Left is { } x && caret.Bottom is { } y ? new Native.POINT { X = x, Y = y } : (Native.POINT?)null;
                        ShowSnippetPicker(fg, "Outlook", at, caret.Top);
                        return;
                    }
                }
                try { target = OutlookTarget.TryCapture(fg, out reason); }
                catch (WordCaptureException ex)
                {
                    Log.Write("Outlook selection refused: " + ex.Message);
                    HintWindow.Display(ex.Message, HintDuration);
                    return;
                }
                catch (Exception ex)
                {
                    reason = ex.Message;
                    Log.Write("Outlook capture failed: " + ex);
                }
                if (target == null) Log.Write($"Outlook editor not available ({reason}); falling back to clipboard.");
            }

            if (target == null)
            {
                var (clipboardTarget, failure, late) = await ClipboardTarget.CaptureAsync(fg);
                if (clipboardTarget == null && failure == CaptureFailure.NothingCopied && _settings.SnippetsOnEmptySelection)
                {
                    Log.Write($"Nothing selected in {process}; showing snippets.");
                    var picker = ShowSnippetPicker(fg, process ?? "the app", Native.CaretPosition(fg), null);
                    if (late != null) _ = SwitchToRewriteIfCopiedLateAsync(picker, late, process);
                    return;
                }
                if (clipboardTarget == null && late != null) clipboardTarget = await late.Result;
                if (clipboardTarget == null)
                {
                    Log.Write($"Nothing captured from {process}: {failure}.");
                    HintWindow.Display(failure == CaptureFailure.FocusChanged
                        ? "The window changed before the text could be copied. Please try again."
                        : "No text was copied. Select some text, then press the shortcut.", HintDuration);
                    return;
                }
                target = clipboardTarget;
            }

            OpenRewritePopup(target, process);
        }
        catch (Exception ex)
        {
            Log.Write("Hotkey handling failed: " + ex);
            _tray.Notify("Politer", ex.Message, error: true);
        }
        finally { _capturing = false; }
    }

    private void OpenRewritePopup(RewriteTarget target, string? process)
    {
        Log.Write($"Rewrite requested in {process} via {target.GetType().Name}, {target.ModelText.Length} chars.");
        string appName = target is OutlookTarget ? "Outlook" : process ?? "App";
        _popup = new PopupWindow(target, _settings, _client, BuildOptions, () => _settings.Save(),
            _settings.KeepHistory ? _history : null, appName);
        _popup.Closed += (_, _) => _popup = null;
        _popup.Show();
    }

    /// <summary>
    /// The picker opens as soon as a quick Ctrl+C brings nothing. If a slow app's copy shows up a moment later,
    /// there was a selection after all: swap the picker for the rewrite popup.
    /// </summary>
    private async Task SwitchToRewriteIfCopiedLateAsync(SnippetPicker picker, ClipboardTarget.LateCopy late, string? process)
    {
        picker.Closed += (_, _) => late.Cancel();
        ClipboardTarget? target = await late.Result;
        if (target == null || _picker != picker) return;
        Log.Write($"Late copy from {process}; switching from snippets to rewrite.");
        picker.Close();
        OpenRewritePopup(target, process);
    }

    private SnippetPicker ShowSnippetPicker(IntPtr window, string appName, Native.POINT? anchor, int? anchorTop)
    {
        var picker = _picker = new SnippetPicker(SnippetStore.Load(), appName, anchor, anchorTop, _settings.SnippetInsertMode);
        picker.Closed += (_, _) => _picker = null;
        picker.Cancelled += () => Native.ForceForeground(window);
        picker.EditRequested += () => Dispatcher.BeginInvoke(new Action(OpenSnippets));
        picker.Chosen += async (snippet, copy) =>
        {
            try
            {
                if (copy)
                {
                    SnippetInserter.Copy(snippet.Value);
                    Native.ForceForeground(window);
                    HintWindow.Display($"“{snippet.Key}” copied. It stays out of clipboard history.", TimeSpan.FromSeconds(2));
                    return;
                }
                Log.Write($"Inserting a snippet ({_settings.SnippetInsertMode}).");
                await SnippetInserter.InsertAsync(window, snippet.Value, _settings.SnippetInsertMode);
            }
            catch (Exception ex)
            {
                Log.Write("Snippet insert failed: " + ex.Message);
                HintWindow.Display("Couldn't insert: " + ex.Message, HintDuration);
            }
        };
        picker.Show();
        return picker;
    }

    private void OpenSnippets()
    {
        if (_snippetsWindow != null) { _snippetsWindow.Activate(); return; }
        var gesture = HotkeyGesture.Parse(_settings.Hotkey) ?? HotkeyGesture.Default;
        var window = _snippetsWindow = new SnippetsWindow(_settings, () => _settings.Save(), gesture.Display);
        window.Closed += (_, _) => _snippetsWindow = null;
        window.Loaded += (_, _) => Native.ForceForeground(new System.Windows.Interop.WindowInteropHelper(window).Handle);
        window.Show();
    }

    private void OpenSettings()
    {
        if (_settingsWindow != null) { _settingsWindow.Activate(); return; }
        var window = _settingsWindow = new SettingsWindow(_settings, _history, OpenSnippets);
        window.Loaded += (_, _) => Native.ForceForeground(new System.Windows.Interop.WindowInteropHelper(window).Handle);
        bool saved = window.ShowDialog() == true;
        _settingsWindow = null;
        if (!saved) return;
        _settings.Save();
        RegisterHotkey(notifyOnSuccess: false);
        WarmUp();
    }

    private void RestartEngine()
    {
        var old = _client;
        _client = new CopilotAcpClient(BuildOptions());
        _client.Log += Log.Write;
        _ = old.DisposeAsync();
        WarmUp();
        _tray.Notify("Politer", "AI engine restarted.");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Null in a second instance, which must leave the running instance's marker alone.
        if (_marker != null)
        {
            Log.Write($"Politer exited normally (exit code {e.ApplicationExitCode}).");
            _marker.End();
        }
        try { _hotkeys?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _client?.DisposeAsync().AsTask().Wait(2000); } catch { }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
