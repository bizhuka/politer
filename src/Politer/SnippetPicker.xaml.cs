using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Politer.Core;

namespace Politer;

/// <summary>
/// Small picker shown when the shortcut is pressed with nothing selected. Lists snippet names only
/// (never values); type to filter, Enter or a click inserts, 1–9 inserts directly.
/// </summary>
public partial class SnippetPicker : Window
{
    private readonly List<Snippet> _all;
    private readonly Native.POINT _anchor;
    private readonly int? _anchorTop;
    private readonly string _defaultStatus;
    private bool _done, _userMoved;

    /// <summary>The user picked a snippet: insert it (<c>copy</c> = put it on the clipboard instead).</summary>
    public event Action<Snippet, bool>? Chosen;
    public event Action? EditRequested;
    /// <summary>Closed with Esc or ✕ (not by clicking elsewhere), so focus can go back to the app.</summary>
    public event Action? Cancelled;

    public SnippetPicker(List<Snippet> snippets, string appName, Native.POINT? anchor, int? anchorTop, string insertMode)
    {
        InitializeComponent();
        _all = snippets;
        _anchor = anchor ?? Native.CursorPosition();
        _anchorTop = anchorTop;
        SourceText.Text = $"into {appName}";
        _defaultStatus = (insertMode == "type" ? "Enter types it" : "Enter pastes it") + "  ·  1–9 quick pick  ·  Ctrl+C copy  ·  Esc";
        Opacity = 0;

        Loaded += (_, _) =>
        {
            Position();
            Opacity = 1;
            Native.ForceForeground(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            Activate();
            Filter.Focus();
        };
        SizeChanged += (_, _) => Position();
        Deactivated += (_, _) => { if (!_done) Close(); };
        PreviewKeyDown += OnKey;
        Refresh();
    }

    private Snippet? Selected => (List.SelectedItem as ListBoxItem)?.Tag as Snippet;

    private void Refresh()
    {
        var items = SnippetStore.Filter(_all, Filter.Text);
        List.Items.Clear();
        bool quick = Filter.Text.Length == 0;
        for (int i = 0; i < items.Count; i++)
            List.Items.Add(Row(items[i], quick && i < 9 ? (i + 1).ToString() : ""));
        if (List.Items.Count > 0) List.SelectedIndex = 0;

        bool none = items.Count == 0;
        List.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _all.Count == 0
            ? "No snippets yet. Add your e-mail, IDs, passwords or a signature, then pick them here by name."
            : $"Nothing matches “{Filter.Text.Trim()}”.";
        EmptyButton.Visibility = _all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SetStatus(_defaultStatus);
    }

    private ListBoxItem Row(Snippet s, string number)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var num = new TextBlock { Text = number, FontSize = 12, Opacity = 0.55, VerticalAlignment = VerticalAlignment.Center };
        var key = new TextBlock { Text = s.Key, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(key, 1);
        grid.Children.Add(num);
        grid.Children.Add(key);
        if (s.IsEmpty)
        {
            var tag = new TextBlock { Text = "empty", FontSize = 12, Opacity = 0.55, FontStyle = FontStyles.Italic, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(tag, 2);
            grid.Children.Add(tag);
        }
        var item = new ListBoxItem { Content = grid, Tag = s };
        item.PreviewMouseLeftButtonUp += (_, e) => { e.Handled = true; item.IsSelected = true; Choose(s, copy: false); };
        return item;
    }

    private void Choose(Snippet? s, bool copy)
    {
        if (s == null) return;
        if (s.IsEmpty)
        {
            SetStatus($"“{s.Key}” has no value yet. Click the cog to set it.", error: true);
            return;
        }
        _done = true;
        Close();
        Chosen?.Invoke(s, copy);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        int count = List.Items.Count;
        switch (e.Key)
        {
            case Key.Escape: e.Handled = true; Cancel(); return;
            case Key.Enter: e.Handled = true; Choose(Selected, copy: false); return;
            case Key.Down when count > 0: e.Handled = true; Move(1); return;
            case Key.Up when count > 0: e.Handled = true; Move(-1); return;
            case Key.Tab when count > 0: e.Handled = true; Move(mods == ModifierKeys.Shift ? -1 : 1); return;
            case Key.C when mods == ModifierKeys.Control && Filter.SelectionLength == 0:
                e.Handled = true; Choose(Selected, copy: true); return;
        }
        // 1–9 pick directly while the filter is empty (once you type a name, digits filter as usual).
        if (Filter.Text.Length == 0 && mods == ModifierKeys.None)
        {
            int n = e.Key is >= Key.D1 and <= Key.D9 ? e.Key - Key.D1 : e.Key is >= Key.NumPad1 and <= Key.NumPad9 ? e.Key - Key.NumPad1 : -1;
            if (n >= 0 && n < count)
            {
                e.Handled = true;
                List.SelectedIndex = n;
                Choose(Selected, copy: false);
            }
        }
    }

    private void Move(int delta)
    {
        int count = List.Items.Count;
        List.SelectedIndex = ((List.SelectedIndex + delta) % count + count) % count;
        List.ScrollIntoView(List.SelectedItem);
    }

    private void SetStatus(string text, bool error = false)
    {
        Status.Text = text;
        Status.Foreground = (Brush)FindResource(error ? "Error" : "Muted");
    }

    private void Filter_TextChanged(object sender, TextChangedEventArgs e)
    {
        Watermark.Visibility = Filter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        _done = true;
        Close();
        EditRequested?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Cancel();

    private void Cancel()
    {
        _done = true;
        Close();
        Cancelled?.Invoke();
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { _userMoved = true; DragMove(); }
    }

    /// <summary>Below the caret, or above it when there's no room underneath.</summary>
    private void Position()
    {
        if (_userMoved) return;
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(_anchor.X, _anchor.Y)).WorkingArea;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double w = ActualWidth * scale, h = ActualHeight * scale;
        if (w <= 0 || h <= 0) return;
        const int margin = 12; // the window's shadow margin, in DIPs
        double left = _anchor.X - (margin + 10) * scale;
        double top = _anchor.Y - (margin - 4) * scale;
        if (top + h > screen.Bottom)
        {
            double selectionTop = _anchorTop ?? _anchor.Y - 24 * scale;
            top = selectionTop - h + margin * scale;
        }
        Left = Math.Clamp(left, screen.Left, Math.Max(screen.Left, screen.Right - w)) / scale;
        Top = Math.Clamp(top, screen.Top, Math.Max(screen.Top, screen.Bottom - h)) / scale;
    }
}
