using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;
using Politer.Core;
using Politer.Core.Ai;

namespace Politer;

public partial class SettingsWindow : Window
{
    private static readonly string[] Efforts = ["none", "low", "medium", "high"];
    private readonly AppSettings _settings;
    private readonly HistoryStore _history;
    private HotkeyGesture _hotkey;

    private readonly Action _openSnippets;

    public SettingsWindow(AppSettings settings, HistoryStore history, Action openSnippets)
    {
        _openSnippets = openSnippets;
        InitializeComponent();
        _settings = settings;
        _history = history;
        _hotkey = HotkeyGesture.Parse(settings.Hotkey) ?? HotkeyGesture.Default;
        Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            TrayIcon.CreateIcon().Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        SourceInitialized += (_, _) => UseDarkTitleBar(this, Theme.IsDark());

        HotkeyBox.Text = _hotkey.Display;
        HotkeyHint.Text = "Default is Win + ` (the key left of 1). If another app already uses it (e.g. Windows Terminal's quake mode), pick another.";
        foreach (var id in AppSettings.KnownModels)
            ModelPanel.Children.Add(Segment(AppSettings.ModelLabel(id), id, "model", id == settings.Model));
        foreach (var effort in Efforts)
            EffortPanel.Children.Add(Segment(effort, effort, "effort", effort == settings.ReasoningEffort));
        InstructionBox.Text = settings.DefaultInstruction;
        AutoRunBox.IsChecked = settings.AutoRun;
        ChangesBox.IsChecked = settings.ShowChanges;
        BoldBox.IsChecked = settings.BoldKeyPhrases;
        StartupBox.IsChecked = settings.StartWithWindows;
        HistoryBox.IsChecked = settings.KeepHistory;
        CopilotPathBox.Text = settings.CopilotPath ?? "";
        CopilotHint.Text = "Detected: " + (CopilotAcpClient.Locate(settings.CopilotPath) ?? "not found — install GitHub Copilot CLI and run `copilot login`");
    }

    private RadioButton Segment(string label, string value, string group, bool isChecked) =>
        new() { Content = label, Tag = value, GroupName = group, IsChecked = isChecked, Style = (Style)FindResource("Segment") };

    private static string? Selected(Panel panel) =>
        panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return;
        var mods = Keyboard.Modifiers;
        if (Native.IsKeyDown(Native.VK_LWIN) || Native.IsKeyDown(Native.VK_RWIN)) mods |= ModifierKeys.Windows;
        if (mods == ModifierKeys.None) { HotkeyHint.Text = "Use at least one modifier (Win, Ctrl, Alt or Shift)."; return; }
        _hotkey = new HotkeyGesture(mods, key);
        HotkeyBox.Text = _hotkey.Display;
    }

    private void Snippets_Click(object sender, RoutedEventArgs e) => _openSnippets();

    private void OpenHistory_Click(object sender, RoutedEventArgs e) => TrayIcon.OpenFolder(_history.Folder);

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        _history.Clear();
        ((Button)sender).Content = "Cleared";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _settings.Hotkey = _hotkey.ToString();
        _settings.Model = Selected(ModelPanel) ?? AppSettings.KnownModels[0];
        _settings.ReasoningEffort = Selected(EffortPanel) ?? "low";
        _settings.DefaultInstruction = string.IsNullOrWhiteSpace(InstructionBox.Text) ? PromptBuilder.DefaultInstruction : InstructionBox.Text.Trim();
        _settings.AutoRun = AutoRunBox.IsChecked == true;
        _settings.ShowChanges = ChangesBox.IsChecked == true;
        _settings.BoldKeyPhrases = BoldBox.IsChecked == true;
        _settings.StartWithWindows = StartupBox.IsChecked == true;
        _settings.KeepHistory = HistoryBox.IsChecked == true;
        _settings.CopilotPath = string.IsNullOrWhiteSpace(CopilotPathBox.Text) ? null : CopilotPathBox.Text.Trim();
        ApplyStartup(_settings.StartWithWindows);
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private static void ApplyStartup(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            if (enabled) key.SetValue("Politer", $"\"{Environment.ProcessPath}\"");
            else if (key.GetValue("Politer") != null) key.DeleteValue("Politer");
        }
        catch (Exception ex) { Log.Write("Startup registration failed: " + ex.Message); }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Matches the title bar to the dark theme (Windows 11).</summary>
    public static void UseDarkTitleBar(Window window, bool dark)
    {
        if (!dark) return;
        int on = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref on, sizeof(int));
    }
}
