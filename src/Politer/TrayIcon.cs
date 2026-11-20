using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using WinForms = System.Windows.Forms;

namespace Politer;

/// <summary>Notification-area icon with the app menu.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ToolStripMenuItem _rewriteItem;

    public event Action? RewriteClicked, SnippetsClicked, HistoryClicked, SettingsClicked, RestartClicked, ExitClicked;

    public TrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();
        _rewriteItem = new WinForms.ToolStripMenuItem("Rewrite selection", null, (_, _) => RewriteClicked?.Invoke());
        menu.Items.Add(_rewriteItem);
        menu.Items.Add("Snippets…", null, (_, _) => SnippetsClicked?.Invoke());
        menu.Items.Add("History (last 24 hours)", null, (_, _) => HistoryClicked?.Invoke());
        menu.Items.Add("Settings…", null, (_, _) => SettingsClicked?.Invoke());
        menu.Items.Add("Restart AI engine", null, (_, _) => RestartClicked?.Invoke());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitClicked?.Invoke());

        _icon = new WinForms.NotifyIcon
        {
            Icon = CreateIcon(),
            Text = "Politer",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseDoubleClick += (_, _) => SettingsClicked?.Invoke();
    }

    public void SetHotkeyText(string display)
    {
        _rewriteItem.Text = $"Rewrite selection\t{display}";
        _icon.Text = $"Politer — select text, press {display}";
    }

    public void Notify(string title, string text, bool error = false) =>
        _icon.ShowBalloonTip(4000, title, text, error ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);

    /// <summary>Opens a folder in Explorer (creating it first so the click always does something).</summary>
    public static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    /// <summary>Draws the icon at runtime: an indigo rounded square with a white "P".</summary>
    public static Icon CreateIcon(int size = 32)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var path = new GraphicsPath();
            float r = size * 0.28f, s = size - 1;
            path.AddArc(0, 0, r, r, 180, 90);
            path.AddArc(s - r, 0, r, r, 270, 90);
            path.AddArc(s - r, s - r, r, r, 0, 90);
            path.AddArc(0, s - r, r, r, 90, 90);
            path.CloseFigure();
            using var brush = new SolidBrush(Color.FromArgb(0x4F, 0x46, 0xE5));
            g.FillPath(brush, path);
            using var font = new Font("Segoe UI", size * 0.55f, FontStyle.Bold, GraphicsUnit.Pixel);
            var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("P", font, Brushes.White, new RectangleF(0, size * 0.02f, size, size), fmt);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
