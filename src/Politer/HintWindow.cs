using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Politer;

/// <summary>
/// A small message near the mouse that never takes focus, so it can show while Politer still
/// needs to copy from the app you're in. Unlike a tray balloon, Do Not Disturb can't hide it.
/// </summary>
internal sealed class HintWindow : Window
{
    private static HintWindow? _current;
    private readonly TextBlock _text;
    private readonly DispatcherTimer _hideTimer;

    private HintWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = "Politer hint";
        _text = new TextBlock
        {
            Foreground = (Brush)FindResource("Fg"),
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 13,
            MaxWidth = 420,
            TextWrapping = TextWrapping.Wrap,
        };
        Content = new Border
        {
            Margin = new Thickness(10),
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(9),
            Background = (Brush)FindResource("Bg"),
            BorderBrush = (Brush)FindResource("Border"),
            BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.22, Direction = 270 },
            Child = _text,
        };
        _hideTimer = new DispatcherTimer();
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); Hide(); };
        SourceInitialized += (_, _) => Native.MakeNonActivating(new WindowInteropHelper(this).Handle);
        SizeChanged += (_, _) => MoveNearCursor();
    }

    public static void Display(string message, TimeSpan duration)
    {
        var w = _current ??= new HintWindow();
        w._text.Text = message;
        w.Show();
        w.MoveNearCursor();
        w._hideTimer.Stop();
        w._hideTimer.Interval = duration;
        w._hideTimer.Start();
    }

    public static void Dismiss()
    {
        if (_current == null) return;
        _current._hideTimer.Stop();
        _current.Hide();
    }

    private void MoveNearCursor()
    {
        var cursor = Native.CursorPosition();
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cursor.X, cursor.Y)).WorkingArea;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double w = ActualWidth * scale, h = ActualHeight * scale;
        Left = Math.Clamp(cursor.X + 12 * scale, screen.Left, Math.Max(screen.Left, screen.Right - w)) / scale;
        Top = Math.Clamp(cursor.Y + 12 * scale, screen.Top, Math.Max(screen.Top, screen.Bottom - h)) / scale;
    }
}
