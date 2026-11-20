using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Politer.Core;

namespace Politer;

/// <summary>Editor for snippets.ini plus the snippet options. Values are hidden unless revealed.</summary>
public partial class SnippetsWindow : Window
{
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private const string EyeGlyph = "", EyeOffGlyph = "", UpGlyph = "", DownGlyph = "", DeleteGlyph = "";

    private readonly AppSettings _settings;
    private readonly Action _saveSettings;
    private readonly List<Row> _rows = [];
    private DateTime _loadedStamp;
    private bool _dirty, _loading;

    public SnippetsWindow(AppSettings settings, Action saveSettings, string hotkeyDisplay)
    {
        InitializeComponent();
        _settings = settings;
        _saveSettings = saveSettings;
        Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            TrayIcon.CreateIcon().Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        SourceInitialized += (_, _) => SettingsWindow.UseDarkTitleBar(this, Theme.IsDark());

        Intro.Text = $"Press {hotkeyDisplay} with nothing selected to open the picker. It shows only the names, never the values. " +
                     $"Saved in {SnippetStore.FilePath}. Note: the file is plain text.";
        OnEmptyText.Text = $"Show the snippet picker when I press {hotkeyDisplay} with nothing selected";
        OnEmptyBox.IsChecked = settings.SnippetsOnEmptySelection;
        (settings.SnippetInsertMode == "type" ? TypeMode : PasteMode).IsChecked = true;
        PasteMode.Checked += (_, _) => UpdateModeHint();
        TypeMode.Checked += (_, _) => UpdateModeHint();
        OnEmptyBox.Checked += (_, _) => MarkDirty();
        OnEmptyBox.Unchecked += (_, _) => MarkDirty();
        UpdateModeHint();

        LoadRows();
        Activated += (_, _) => ReloadIfChangedOutside();
        PreviewKeyDown += OnKey;
        Closing += OnClosing;
    }

    // ---------- Rows ----------

    private void LoadRows()
    {
        _loading = true;
        Rows.Children.Clear();
        _rows.Clear();
        foreach (var s in SnippetStore.Load()) AddRow(s.Key, s.RawValue);
        if (_rows.Count == 0) AddRow("", "");
        _loadedStamp = Stamp();
        _loading = false;
        _dirty = false;
        SetStatus($"{_rows.Count(r => r.Name.Text.Trim().Length > 0)} snippets");
    }

    private Row AddRow(string name, string value)
    {
        var row = new Row(this, name, value, RevealAll.IsChecked == true);
        _rows.Add(row);
        Rows.Children.Add(row.Root);
        return row;
    }

    private void Add_Click(object sender, RoutedEventArgs e) => AddAndFocus();

    private void AddAndFocus()
    {
        var row = AddRow("", "");
        MarkDirty();
        Scroller.ScrollToEnd();
        Dispatcher.BeginInvoke(() => row.Name.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void Move(Row row, int delta)
    {
        int i = _rows.IndexOf(row), j = i + delta;
        if (j < 0 || j >= _rows.Count) return;
        _rows.RemoveAt(i);
        _rows.Insert(j, row);
        Rows.Children.RemoveAt(i);
        Rows.Children.Insert(j, row.Root);
        MarkDirty();
    }

    private void Remove(Row row)
    {
        int i = _rows.IndexOf(row);
        _rows.RemoveAt(i);
        Rows.Children.RemoveAt(i);
        if (_rows.Count == 0) AddRow("", "");
        MarkDirty();
    }

    private void RevealAll_Changed(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.SetRevealed(RevealAll.IsChecked == true);
    }

    private void MarkDirty()
    {
        if (_loading) return;
        _dirty = true;
        SetStatus("Unsaved changes");
    }

    // ---------- Save / load ----------

    private List<Snippet>? Collect()
    {
        var list = new List<Snippet>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _rows)
        {
            string name = r.Name.Text.Trim(), value = r.Value;
            if (name.Length == 0 && value.Length == 0) continue;
            string? problem =
                name.Length == 0 ? "Give this snippet a name." :
                name.Contains('=') ? "A name can't contain '='." :
                name[0] is '#' or ';' ? "A name can't start with # or ; (those mark comments)." :
                !seen.Add(name) ? $"There are two snippets called “{name}”." : null;
            if (problem != null)
            {
                SetStatus("⚠ " + problem, error: true);
                r.Name.Focus();
                r.Name.BringIntoView();
                return null;
            }
            list.Add(new Snippet(name, value));
        }
        return list;
    }

    private bool SaveAll()
    {
        var list = Collect();
        if (list == null) return false;
        try { SnippetStore.Save(list); }
        catch (Exception ex)
        {
            SetStatus("⚠ Couldn't save: " + ex.Message, error: true);
            return false;
        }
        _settings.SnippetsOnEmptySelection = OnEmptyBox.IsChecked == true;
        _settings.SnippetInsertMode = TypeMode.IsChecked == true ? "type" : "paste";
        _saveSettings();
        _loadedStamp = Stamp();
        _dirty = false;
        return true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (SaveAll()) { _dirty = false; Close(); }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _dirty = false;
        Close();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_dirty) return;
        var answer = MessageBox.Show(this, "Save your changes to the snippets?", "Politer", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel || (answer == MessageBoxResult.Yes && !SaveAll())) e.Cancel = true;
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_dirty && !SaveAll()) return;
        if (!File.Exists(SnippetStore.FilePath)) SnippetStore.Save([]);
        try { Process.Start(new ProcessStartInfo(SnippetStore.FilePath) { UseShellExecute = true }); }
        catch { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{SnippetStore.FilePath}\"") { UseShellExecute = true }); }
        SetStatus("Editing in your text editor. Save it there, then come back: this list reloads.");
    }

    /// <summary>Picks up edits made to snippets.ini in a text editor while this window was open.</summary>
    private void ReloadIfChangedOutside()
    {
        if (Stamp() == _loadedStamp) return;
        if (_dirty)
        {
            SetStatus("⚠ snippets.ini changed outside Politer. Save here to overwrite, or Cancel to keep the file.", error: true);
            _loadedStamp = Stamp();
            return;
        }
        LoadRows();
        SetStatus("Reloaded from snippets.ini");
    }

    private static DateTime Stamp()
    {
        try { return File.GetLastWriteTimeUtc(SnippetStore.FilePath); } catch { return default; }
    }

    private void UpdateModeHint()
    {
        ModeHint.Text = TypeMode.IsChecked == true ? "Works where paste is blocked" : "Fast, kept out of Win+V history";
        MarkDirty();
    }

    private void SetStatus(string text, bool error = false)
    {
        Status.Text = text;
        Status.ToolTip = text;
        Status.Foreground = (Brush)FindResource(error ? "Error" : "Muted");
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.S) { e.Handled = true; if (SaveAll()) SetStatus("Saved"); }
        else if (e.Key == Key.N) { e.Handled = true; AddAndFocus(); }
    }

    // ---------- One row: name | value (hidden or shown) | eye ↑ ↓ delete ----------

    private sealed class Row
    {
        public readonly Grid Root = new() { Margin = new Thickness(0, 0, 0, 6) };
        public readonly TextBox Name;
        private readonly TextBox _plain;
        private readonly PasswordBox _masked;
        private readonly Button _eye;
        private bool _revealed, _syncing;

        public string Value => _revealed ? _plain.Text : _masked.Password;

        public Row(SnippetsWindow owner, string name, string value, bool revealed)
        {
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Name = new TextBox { Text = name, ToolTip = "Name shown in the picker" };
            _plain = new TextBox { Text = value, Margin = new Thickness(10, 0, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas") };
            _masked = new PasswordBox { Password = value, Margin = new Thickness(10, 0, 0, 0) };
            var valueCell = new Grid();
            valueCell.Children.Add(_plain);
            valueCell.Children.Add(_masked);
            Grid.SetColumn(valueCell, 1);

            Name.TextChanged += (_, _) => owner.MarkDirty();
            _plain.TextChanged += (_, _) => { if (!_syncing) owner.MarkDirty(); };
            _masked.PasswordChanged += (_, _) => { if (!_syncing) owner.MarkDirty(); };

            _eye = Icon(EyeGlyph, "Show / hide the value");
            _eye.Click += (_, _) => SetRevealed(!_revealed);
            var up = Icon(UpGlyph, "Move up");
            up.Click += (_, _) => owner.Move(this, -1);
            var down = Icon(DownGlyph, "Move down");
            down.Click += (_, _) => owner.Move(this, 1);
            var delete = Icon(DeleteGlyph, "Delete");
            delete.Click += (_, _) => owner.Remove(this);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 0, 0) };
            foreach (var b in new[] { _eye, up, down, delete }) buttons.Children.Add(b);
            Grid.SetColumn(buttons, 2);

            Root.Children.Add(Name);
            Root.Children.Add(valueCell);
            Root.Children.Add(buttons);
            _revealed = !revealed;
            SetRevealed(revealed);
        }

        public void SetRevealed(bool revealed)
        {
            if (revealed == _revealed) return;
            _syncing = true;
            if (revealed) _plain.Text = _masked.Password;
            else _masked.Password = _plain.Text;
            _syncing = false;
            _revealed = revealed;
            _plain.Visibility = revealed ? Visibility.Visible : Visibility.Collapsed;
            _masked.Visibility = revealed ? Visibility.Collapsed : Visibility.Visible;
            _eye.Content = revealed ? EyeOffGlyph : EyeGlyph;
        }

        private static Button Icon(string glyph, string tip) => new()
        {
            Content = glyph, ToolTip = tip, FontFamily = IconFont, FontSize = 13,
            Style = (Style)Application.Current.FindResource("IconButton"),
            Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(2, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
