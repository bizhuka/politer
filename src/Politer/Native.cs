using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Politer;

public static partial class Native
{
    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterHotKey(IntPtr hWnd, int id);

    [LibraryImport("user32.dll")]
    public static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [LibraryImport("kernel32.dll")]
    public static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [LibraryImport("user32.dll")]
    public static partial short GetAsyncKeyState(int vKey);

    [LibraryImport("user32.dll")]
    public static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out POINT pt);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ClientToScreen(IntPtr hWnd, ref POINT pt);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial uint SendInput(uint nInputs, [In] INPUT[] inputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    private const uint INPUT_KEYBOARD = 1, KEYEVENTF_KEYUP = 0x2;
    public const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

    private static INPUT Key(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0 } },
    };

    /// <summary>Sends Ctrl+&lt;key&gt; (e.g. 'C' or 'V') to the focused window.</summary>
    public static void SendCtrl(char key)
    {
        ushort vk = key;
        var inputs = new[] { Key(VK_CONTROL, false), Key(vk, false), Key(vk, true), Key(VK_CONTROL, true) };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private const uint KEYEVENTF_UNICODE = 0x4;
    private const ushort VK_RETURN = 0x0D, VK_TAB = 0x09;

    /// <summary>Types text as keystrokes (no clipboard): new lines become Enter, tabs become Tab.</summary>
    public static void TypeText(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char c in text.Replace("\r\n", "\n"))
        {
            if (c == '\r') continue;
            if (c is '\n' or '\t')
            {
                ushort vk = c == '\n' ? VK_RETURN : VK_TAB;
                inputs.Add(Key(vk, false));
                inputs.Add(Key(vk, true));
                continue;
            }
            inputs.Add(Unicode(c, false));
            inputs.Add(Unicode(c, true));
        }
        // Small batches: some apps drop characters when a long burst arrives at once.
        for (int i = 0; i < inputs.Count; i += 32)
        {
            var batch = inputs.Skip(i).Take(32).ToArray();
            SendInput((uint)batch.Length, batch, Marshal.SizeOf<INPUT>());
            if (i + 32 < inputs.Count) Thread.Sleep(5);
        }
    }

    private static INPUT Unicode(char c, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0) } },
    };

    private const uint KEYEVENTF_EXTENDEDKEY = 0x1;
    /// <summary>An unassigned key: tapping it before Win/Alt goes up stops Start or the menu bar from opening.</summary>
    private const ushort VK_MASK = 0xE8;
    private static readonly (ushort Vk, bool Extended)[] Modifiers =
    [
        (0x5B, true), (0x5C, true),   // LWin, RWin
        (0xA4, false), (0xA5, true),  // LAlt, RAlt
        (0xA2, false), (0xA3, true),  // LCtrl, RCtrl
        (0xA0, false), (0xA1, false), // LShift, RShift
    ];

    /// <summary>
    /// Sends Ctrl+&lt;key&gt; even while the shortcut's keys are still physically held: the held modifiers are
    /// released first, in the same atomic batch, so the app sees a plain Ctrl+C and not Win+Ctrl+C. No waiting
    /// for the user to let go. A masking tap keeps Start / the menu bar from opening when Win or Alt goes up.
    /// </summary>
    public static void SendCtrlReleasingModifiers(char key)
    {
        var inputs = new List<INPUT>();
        var held = Modifiers.Where(m => IsKeyDown(m.Vk)).ToList();
        if (held.Any(m => m.Vk is 0x5B or 0x5C or 0xA4 or 0xA5))
        {
            inputs.Add(Key(VK_MASK, false));
            inputs.Add(Key(VK_MASK, true));
        }
        foreach (var m in held) inputs.Add(Key(m.Vk, true, m.Extended));
        ushort vk = key;
        inputs.AddRange([Key(VK_CONTROL, false), Key(vk, false), Key(vk, true), Key(VK_CONTROL, true)]);
        SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private static INPUT Key(ushort vk, bool up, bool extended) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = (up ? KEYEVENTF_KEYUP : 0) | (extended ? KEYEVENTF_EXTENDEDKEY : 0) } },
    };

    public static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>True while Win, Ctrl, Shift or Alt is down, when injected keys would combine into another shortcut.</summary>
    public static bool AnyModifierHeld() =>
        IsKeyDown(VK_LWIN) || IsKeyDown(VK_RWIN) || IsKeyDown(VK_SHIFT) || IsKeyDown(VK_CONTROL) || IsKeyDown(VK_MENU);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

    /// <summary>The window can be shown without taking focus, and clicks pass through it.</summary>
    public static void MakeNonActivating(IntPtr hwnd)
    {
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
    }

    /// <summary>Brings a window to the front even when Windows' foreground lock would refuse it.</summary>
    public static void ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || SetForegroundWindow(hwnd)) return;
        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        uint me = GetCurrentThreadId();
        if (fgThread != me) AttachThreadInput(me, fgThread, true);
        SetForegroundWindow(hwnd);
        if (fgThread != me) AttachThreadInput(me, fgThread, false);
    }

    public static string? ProcessNameOf(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        try { return Process.GetProcessById((int)pid).ProcessName; } catch { return null; }
    }

    /// <summary>Screen position (pixels) of the text caret in the given window, if the app exposes one.</summary>
    public static POINT? CaretPosition(IntPtr hwnd)
    {
        uint thread = GetWindowThreadProcessId(hwnd, out _);
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(thread, ref info) || info.hwndCaret == IntPtr.Zero) return null;
        var pt = new POINT { X = info.rcCaret.Left, Y = info.rcCaret.Bottom };
        ClientToScreen(info.hwndCaret, ref pt);
        return pt;
    }

    public static POINT CursorPosition()
    {
        GetCursorPos(out var pt);
        return pt;
    }
}
