using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Orbit.Services.DesktopInteraction;

public interface IInputSimulator
{
    VirtualScreenBounds GetVirtualScreenBounds();
    (int X, int Y) GetCursorPosition();
    bool MoveCursorAbsolute(int x, int y);
    bool MoveCursorRelative(int dx, int dy);
    bool MouseButtonDown(DesktopMouseButton button);
    bool MouseButtonUp(DesktopMouseButton button);
    bool MouseScroll(int deltaX, int deltaY);
    bool KeyDown(ushort virtualKey);
    bool KeyUp(ushort virtualKey);
    bool TypeUnicodeChar(char ch);
    void ReleaseAllHeldInputs();
    IReadOnlyCollection<ushort> GetCurrentlyHeldVirtualKeys();
    IReadOnlyCollection<DesktopMouseButton> GetCurrentlyHeldMouseButtons();
}

/// <summary>
/// Native Win32 input simulator using SendInput (MOUSEINPUT + KEYBDINPUT with
/// KEYEVENTF_UNICODE and KEYEVENTF_EXTENDEDKEY) and SetCursorPos.
/// Tracks all held keys/buttons so cleanup is guaranteed on cancellation or takeover.
/// </summary>
public sealed class WindowsInputSimulator : IInputSimulator
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    // Navigation keys that share scan codes with numpad require KEYEVENTF_EXTENDEDKEY
    private static readonly HashSet<ushort> ExtendedKeys = new()
    {
        0x21, 0x22, 0x23, 0x24, // PageUp, PageDown, End, Home
        0x25, 0x26, 0x27, 0x28, // Left, Up, Right, Down
        0x2D, 0x2E,             // Insert, Delete
        0x5B, 0x5C              // LWin, RWin
    };

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    private readonly object _stateLock = new();
    private readonly HashSet<ushort> _heldKeys = new();
    private readonly HashSet<DesktopMouseButton> _heldButtons = new();
    private readonly IUserTakeoverMonitor? _takeoverMonitor;

    public WindowsInputSimulator(IUserTakeoverMonitor? takeoverMonitor = null)
    {
        _takeoverMonitor = takeoverMonitor;
    }

    public VirtualScreenBounds GetVirtualScreenBounds()
    {
        int left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return new VirtualScreenBounds(left, top, width, height);
    }

    public (int X, int Y) GetCursorPosition()
    {
        return GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
    }

    public bool MoveCursorAbsolute(int x, int y)
    {
        _takeoverMonitor?.RecordInjectedCursorTarget(x, y);
        if (!SetCursorPos(x, y)) return false;
        var (obsX, obsY) = GetCursorPosition();
        _takeoverMonitor?.RecordInjectedCursorTarget(obsX, obsY);
        return true;
    }

    public bool MoveCursorRelative(int dx, int dy)
    {
        var (curX, curY) = GetCursorPosition();
        _takeoverMonitor?.RecordInjectedCursorTarget(curX + dx, curY + dy);
        return SendMouseInput(dx, dy, 0, MOUSEEVENTF_MOVE);
    }

    public bool MouseButtonDown(DesktopMouseButton button)
    {
        _takeoverMonitor?.RecordInjectedInputActivity();
        uint flag = button switch
        {
            DesktopMouseButton.Right => MOUSEEVENTF_RIGHTDOWN,
            DesktopMouseButton.Middle => MOUSEEVENTF_MIDDLEDOWN,
            _ => MOUSEEVENTF_LEFTDOWN
        };
        if (!SendMouseInput(0, 0, 0, flag)) return false;
        lock (_stateLock) { _heldButtons.Add(button); }
        return true;
    }

    public bool MouseButtonUp(DesktopMouseButton button)
    {
        _takeoverMonitor?.RecordInjectedInputActivity();
        uint flag = button switch
        {
            DesktopMouseButton.Right => MOUSEEVENTF_RIGHTUP,
            DesktopMouseButton.Middle => MOUSEEVENTF_MIDDLEUP,
            _ => MOUSEEVENTF_LEFTUP
        };
        lock (_stateLock) { _heldButtons.Remove(button); }
        return SendMouseInput(0, 0, 0, flag);
    }

    public bool MouseScroll(int deltaX, int deltaY)
    {
        _takeoverMonitor?.RecordInjectedInputActivity();
        bool ok = true;
        if (deltaY != 0)
        {
            ok &= SendMouseInput(0, 0, unchecked((uint)deltaY), MOUSEEVENTF_WHEEL);
        }
        if (deltaX != 0)
        {
            ok &= SendMouseInput(0, 0, unchecked((uint)deltaX), MOUSEEVENTF_HWHEEL);
        }
        return ok;
    }

    public bool KeyDown(ushort virtualKey)
    {
        _takeoverMonitor?.RecordInjectedInputActivity();
        uint flags = ExtendedKeys.Contains(virtualKey) ? KEYEVENTF_EXTENDEDKEY : 0;
        if (!SendKeyInput(virtualKey, 0, flags)) return false;
        lock (_stateLock) { _heldKeys.Add(virtualKey); }
        return true;
    }

    public bool KeyUp(ushort virtualKey)
    {
        _takeoverMonitor?.RecordInjectedInputActivity();
        uint flags = KEYEVENTF_KEYUP | (ExtendedKeys.Contains(virtualKey) ? KEYEVENTF_EXTENDEDKEY : 0);
        lock (_stateLock) { _heldKeys.Remove(virtualKey); }
        return SendKeyInput(virtualKey, 0, flags);
    }

    public bool TypeUnicodeChar(char ch)
    {
        _takeoverMonitor?.RecordInjectedInputActivity();
        bool downOk = SendKeyInput(0, ch, KEYEVENTF_UNICODE);
        bool upOk = SendKeyInput(0, ch, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
        return downOk && upOk;
    }

    public void ReleaseAllHeldInputs()
    {
        List<DesktopMouseButton> buttons;
        List<ushort> keys;
        lock (_stateLock)
        {
            buttons = new List<DesktopMouseButton>(_heldButtons);
            keys = new List<ushort>(_heldKeys);
            _heldButtons.Clear();
            _heldKeys.Clear();
        }

        foreach (var btn in buttons)
        {
            try { MouseButtonUp(btn); } catch { }
        }
        foreach (var vk in keys)
        {
            try { KeyUp(vk); } catch { }
        }
    }

    public IReadOnlyCollection<ushort> GetCurrentlyHeldVirtualKeys()
    {
        lock (_stateLock) { return new List<ushort>(_heldKeys); }
    }

    public IReadOnlyCollection<DesktopMouseButton> GetCurrentlyHeldMouseButtons()
    {
        lock (_stateLock) { return new List<DesktopMouseButton>(_heldButtons); }
    }

    private static bool SendMouseInput(int dx, int dy, uint mouseData, uint dwFlags)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = mouseData, dwFlags = dwFlags }
            }
        };
        return SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>()) == 1;
    }

    private static bool SendKeyInput(ushort vk, ushort scan, uint dwFlags)
    {
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = dwFlags }
            }
        };
        return SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>()) == 1;
    }
}
