using System.Windows.Input;
using System.Windows.Interop;

namespace Politer;

/// <summary>A global shortcut such as "Win+Oem3" (Win + `/~).</summary>
public sealed record HotkeyGesture(ModifierKeys Modifiers, Key Key)
{
    public static HotkeyGesture Default { get; } = new(ModifierKeys.Windows, Key.Oem3);

    public static HotkeyGesture? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var mods = ModifierKeys.None;
        Key? key = null;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "win": case "windows": mods |= ModifierKeys.Windows; break;
                case "ctrl": case "control": mods |= ModifierKeys.Control; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                case "`": case "~": key = Key.Oem3; break;
                default:
                    if (Enum.TryParse<Key>(raw, true, out var k)) key = k;
                    else return null;
                    break;
            }
        }
        return key is { } kk && mods != ModifierKeys.None ? new HotkeyGesture(mods, kk) : null;
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        parts.Add(Key.ToString());
        return string.Join("+", parts);
    }

    /// <summary>Human-friendly form, e.g. "Win + `".</summary>
    public string Display => ToString().Replace("Oem3", "`").Replace("+", " + ");

    public uint NativeModifiers =>
        (Modifiers.HasFlag(ModifierKeys.Windows) ? Native.MOD_WIN : 0) |
        (Modifiers.HasFlag(ModifierKeys.Control) ? Native.MOD_CONTROL : 0) |
        (Modifiers.HasFlag(ModifierKeys.Alt) ? Native.MOD_ALT : 0) |
        (Modifiers.HasFlag(ModifierKeys.Shift) ? Native.MOD_SHIFT : 0) |
        Native.MOD_NOREPEAT;

    public uint VirtualKey => (uint)KeyInterop.VirtualKeyFromKey(Key);
}

/// <summary>Registers one global hotkey on a hidden message window.</summary>
public sealed class HotkeyService : IDisposable
{
    private const int Id = 0x5054; // "PT"
    private readonly HwndSource _source;
    private bool _registered;

    public event Action? Pressed;

    public HotkeyService()
    {
        _source = new HwndSource(new HwndSourceParameters("Politer.Hotkey") { WindowStyle = 0, ParentWindow = new IntPtr(-3) /* HWND_MESSAGE */ });
        _source.AddHook(WndProc);
    }

    public bool Register(HotkeyGesture gesture)
    {
        Unregister();
        _registered = Native.RegisterHotKey(_source.Handle, Id, gesture.NativeModifiers, gesture.VirtualKey);
        return _registered;
    }

    public void Unregister()
    {
        if (_registered) Native.UnregisterHotKey(_source.Handle, Id);
        _registered = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == Id)
        {
            handled = true;
            Pressed?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Unregister();
        _source.Dispose();
    }
}
