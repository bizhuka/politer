using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Politer;

internal static class Theme
{
    public static bool IsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    public static void Apply(ResourceDictionary resources)
    {
        if (!IsDark()) return;
        Set(resources, "Bg", "#202226");
        Set(resources, "Surface", "#2B2E34");
        Set(resources, "Fg", "#E8EAED");
        Set(resources, "Muted", "#9AA0A9");
        Set(resources, "Border", "#3A3D44");
        Set(resources, "Accent", "#818CF8");
        Set(resources, "AccentHover", "#6366F1");
        Set(resources, "OnAccent", "#0B0C10");
        Set(resources, "InsBg", "#14532D");
        Set(resources, "InsFg", "#BBF7D0");
        Set(resources, "DelFg", "#FCA5A5");
        Set(resources, "Error", "#F87171");
    }

    private static void Set(ResourceDictionary r, string key, string hex) =>
        r[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
}
