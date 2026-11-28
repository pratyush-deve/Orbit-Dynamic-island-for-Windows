using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Orbit.Core;

namespace Orbit.Services.Mobile.RemotePc;

public interface IRemotePcInputInjector
{
    RemotePcDisplayBounds GetPrimaryMonitorBounds();
    RemotePcDisplayBounds GetVirtualDesktopBounds();
    void SendMouseMoveAbsolute(int absX, int absY);
    void SendMouseMoveRelative(int dx, int dy);
    void SendMouseButtonFlag(uint mouseDataFlags, int absX, int absY, bool includeMove);
    void SendMouseWheel(int wheelDelta, bool horizontal);
    void SendVirtualKey(ushort vkCode, bool keyUp);
    void SendUnicodeChar(char ch, bool keyUp);
}

public sealed class Win32RemotePcInputInjector : IRemotePcInputInjector
{
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x01000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    public RemotePcDisplayBounds GetPrimaryMonitorBounds()
    {
        int w = Math.Max(1, GetSystemMetrics(SM_CXSCREEN));
        int h = Math.Max(1, GetSystemMetrics(SM_CYSCREEN));
        return new RemotePcDisplayBounds(0, 0, w, h);
    }

    public RemotePcDisplayBounds GetVirtualDesktopBounds()
    {
        int left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int h = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        return new RemotePcDisplayBounds(left, top, w, h);
    }

    public void SendMouseMoveAbsolute(int absX, int absY)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = absX,
                    dy = absY,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void SendMouseMoveRelative(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    dwFlags = MOUSEEVENTF_MOVE
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void SendMouseButtonFlag(uint mouseDataFlags, int absX, int absY, bool includeMove)
    {
        uint flags = mouseDataFlags;
        if (includeMove)
        {
            flags |= MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        }
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = includeMove ? absX : 0,
                    dy = includeMove ? absY : 0,
                    dwFlags = flags
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void SendMouseWheel(int wheelDelta, bool horizontal)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    mouseData = unchecked((uint)wheelDelta),
                    dwFlags = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void SendVirtualKey(ushort vkCode, bool keyUp)
    {
        uint flags = keyUp ? KEYEVENTF_KEYUP : 0;
        if (IsExtendedKey(vkCode))
        {
            flags |= KEYEVENTF_EXTENDEDKEY;
        }
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vkCode,
                    wScan = 0,
                    dwFlags = flags
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public void SendUnicodeChar(char ch, bool keyUp)
    {
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = ch,
                    dwFlags = KEYEVENTF_UNICODE | (keyUp ? KEYEVENTF_KEYUP : 0)
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static bool IsExtendedKey(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or // PageUp, PageDown, End, Home
        0x25 or 0x26 or 0x27 or 0x28 or // Arrow keys
        0x2D or 0x2E or                 // Insert, Delete
        0x5B or 0x5C or                 // LWin, RWin
        0xA3 or 0xA5;                   // RCtrl, RAlt

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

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
        [FieldOffset(0)] public HARDWAREINPUT hi;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}

/// <summary>
/// Thread-safe Remote PC mouse & keyboard injector using Win32 SendInput.
/// Tracks held buttons and modifier keys so disconnects never leave stuck input.
/// </summary>
public sealed class RemotePcInputService : IDisposable
{
    private const string LogCategory = "REMOTE_PC_INPUT";
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;

    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12; // Alt
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_BACK = 0x08;
    private const ushort VK_TAB = 0x09;

    private const int MaxScrollDeltaPerEvent = 1200;
    private const int MaxTextCharsPerEvent = 512;
    private const int MaxMoveEventsPerSecond = 240;

    private readonly IRemotePcInputInjector _injector;
    private readonly object _lock = new();
    private readonly HashSet<ushort> _heldKeys = new();
    private bool _isLeftDown;
    private bool _isRightDown;
    private bool _isMiddleDown;
    private long _moveWindowStartTicks;
    private int _moveWindowCount;
    private bool _disposed;

    public bool IsLeftButtonDown { get { lock (_lock) return _isLeftDown; } }
    public bool IsRightButtonDown { get { lock (_lock) return _isRightDown; } }
    public int HeldKeyCount { get { lock (_lock) return _heldKeys.Count; } }

    public RemotePcInputService(IRemotePcInputInjector? injector = null)
    {
        _injector = injector ?? new Win32RemotePcInputInjector();
    }

    public bool HandleMouseMove(double normX, double normY)
    {
        if (!IsValidNorm(normX) || !IsValidNorm(normY)) return false;

        lock (_lock)
        {
            if (_disposed) return false;
            long now = Environment.TickCount64;
            if (now - _moveWindowStartTicks >= 1000)
            {
                _moveWindowStartTicks = now;
                _moveWindowCount = 0;
            }
            if (++_moveWindowCount > MaxMoveEventsPerSecond)
            {
                return false;
            }

            var (absX, absY) = MapCoordinates(normX, normY);
            _injector.SendMouseMoveAbsolute(absX, absY);
            return true;
        }
    }

    public bool HandleMouseMoveRelative(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return false;

        lock (_lock)
        {
            if (_disposed) return false;
            long now = Environment.TickCount64;
            if (now - _moveWindowStartTicks >= 1000)
            {
                _moveWindowStartTicks = now;
                _moveWindowCount = 0;
            }
            if (++_moveWindowCount > MaxMoveEventsPerSecond)
            {
                return false;
            }

            int clampedDx = Math.Clamp(dx, -500, 500);
            int clampedDy = Math.Clamp(dy, -500, 500);
            _injector.SendMouseMoveRelative(clampedDx, clampedDy);
            return true;
        }
    }

    public bool HandleMouseButtonAtCurrentPosition(RemotePcMouseButton button, RemotePcMouseAction action)
    {
        if (!Enum.IsDefined(button) || !Enum.IsDefined(action)) return false;

        lock (_lock)
        {
            if (_disposed) return false;
            (uint downFlag, uint upFlag) = GetButtonFlags(button);

            switch (action)
            {
                case RemotePcMouseAction.Down:
                    SetButtonState(button, true);
                    _injector.SendMouseButtonFlag(downFlag, 0, 0, includeMove: false);
                    break;
                case RemotePcMouseAction.Up:
                    SetButtonState(button, false);
                    _injector.SendMouseButtonFlag(upFlag, 0, 0, includeMove: false);
                    break;
                case RemotePcMouseAction.Click:
                    _injector.SendMouseButtonFlag(downFlag, 0, 0, includeMove: false);
                    _injector.SendMouseButtonFlag(upFlag, 0, 0, includeMove: false);
                    SetButtonState(button, false);
                    break;
                case RemotePcMouseAction.DoubleClick:
                    _injector.SendMouseButtonFlag(downFlag, 0, 0, includeMove: false);
                    _injector.SendMouseButtonFlag(upFlag, 0, 0, includeMove: false);
                    _injector.SendMouseButtonFlag(downFlag, 0, 0, includeMove: false);
                    _injector.SendMouseButtonFlag(upFlag, 0, 0, includeMove: false);
                    SetButtonState(button, false);
                    break;
            }
            return true;
        }
    }

    public bool HandleMouseButton(RemotePcMouseButton button, RemotePcMouseAction action, double normX, double normY)
    {
        if (!IsValidNorm(normX) || !IsValidNorm(normY)) return false;
        if (!Enum.IsDefined(button) || !Enum.IsDefined(action)) return false;

        lock (_lock)
        {
            if (_disposed) return false;
            var (absX, absY) = MapCoordinates(normX, normY);
            (uint downFlag, uint upFlag) = GetButtonFlags(button);

            switch (action)
            {
                case RemotePcMouseAction.Down:
                    SetButtonState(button, true);
                    _injector.SendMouseButtonFlag(downFlag, absX, absY, includeMove: true);
                    break;
                case RemotePcMouseAction.Up:
                    SetButtonState(button, false);
                    _injector.SendMouseButtonFlag(upFlag, absX, absY, includeMove: true);
                    break;
                case RemotePcMouseAction.Click:
                    _injector.SendMouseButtonFlag(downFlag, absX, absY, includeMove: true);
                    _injector.SendMouseButtonFlag(upFlag, absX, absY, includeMove: false);
                    SetButtonState(button, false);
                    break;
                case RemotePcMouseAction.DoubleClick:
                    _injector.SendMouseButtonFlag(downFlag, absX, absY, includeMove: true);
                    _injector.SendMouseButtonFlag(upFlag, absX, absY, includeMove: false);
                    _injector.SendMouseButtonFlag(downFlag, absX, absY, includeMove: false);
                    _injector.SendMouseButtonFlag(upFlag, absX, absY, includeMove: false);
                    SetButtonState(button, false);
                    break;
            }
            return true;
        }
    }

    public bool HandleScroll(int deltaX, int deltaY)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            int clampedY = Math.Clamp(deltaY, -MaxScrollDeltaPerEvent, MaxScrollDeltaPerEvent);
            int clampedX = Math.Clamp(deltaX, -MaxScrollDeltaPerEvent, MaxScrollDeltaPerEvent);
            if (clampedY != 0) _injector.SendMouseWheel(clampedY, horizontal: false);
            if (clampedX != 0) _injector.SendMouseWheel(clampedX, horizontal: true);
            return clampedX != 0 || clampedY != 0;
        }
    }

    public bool HandleKeyEvent(RemotePcKeyAction action, ushort vkCode, RemotePcModifierFlags modifiers)
    {
        if (!Enum.IsDefined(action) || vkCode == 0 || vkCode > 0xFE) return false;

        lock (_lock)
        {
            if (_disposed) return false;

            if (action == RemotePcKeyAction.Down)
            {
                if (_heldKeys.Add(vkCode))
                {
                    _injector.SendVirtualKey(vkCode, keyUp: false);
                }
                return true;
            }

            if (action == RemotePcKeyAction.Up)
            {
                _heldKeys.Remove(vkCode);
                _injector.SendVirtualKey(vkCode, keyUp: true);
                return true;
            }

            // RemotePcKeyAction.Press: apply transient modifiers if not already held, press key, release transient modifiers
            var transientMods = ApplyTransientModifiers(modifiers);
            _injector.SendVirtualKey(vkCode, keyUp: false);
            _injector.SendVirtualKey(vkCode, keyUp: true);
            ReleaseTransientModifiers(transientMods);
            return true;
        }
    }

    public bool HandleTextInput(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxTextCharsPerEvent) return false;

        lock (_lock)
        {
            if (_disposed) return false;
            foreach (char ch in text)
            {
                if (ch == '\n')
                {
                    _injector.SendVirtualKey(VK_RETURN, keyUp: false);
                    _injector.SendVirtualKey(VK_RETURN, keyUp: true);
                }
                else if (ch == '\r')
                {
                    continue;
                }
                else if (ch == '\b')
                {
                    _injector.SendVirtualKey(VK_BACK, keyUp: false);
                    _injector.SendVirtualKey(VK_BACK, keyUp: true);
                }
                else if (ch == '\t')
                {
                    _injector.SendVirtualKey(VK_TAB, keyUp: false);
                    _injector.SendVirtualKey(VK_TAB, keyUp: true);
                }
                else
                {
                    _injector.SendUnicodeChar(ch, keyUp: false);
                    _injector.SendUnicodeChar(ch, keyUp: true);
                }
            }
            return true;
        }
    }

    public void ReleaseAll()
    {
        lock (_lock)
        {
            if (_isLeftDown)
            {
                _isLeftDown = false;
                _injector.SendMouseButtonFlag(MOUSEEVENTF_LEFTUP, 0, 0, includeMove: false);
            }
            if (_isRightDown)
            {
                _isRightDown = false;
                _injector.SendMouseButtonFlag(MOUSEEVENTF_RIGHTUP, 0, 0, includeMove: false);
            }
            if (_isMiddleDown)
            {
                _isMiddleDown = false;
                _injector.SendMouseButtonFlag(MOUSEEVENTF_MIDDLEUP, 0, 0, includeMove: false);
            }
            if (_heldKeys.Count > 0)
            {
                foreach (ushort vk in _heldKeys)
                {
                    _injector.SendVirtualKey(vk, keyUp: true);
                }
                _heldKeys.Clear();
            }
        }
        OrbitLogger.Debug(LogCategory, "Released all held Remote PC mouse buttons and keys.");
    }

    private (int AbsX, int AbsY) MapCoordinates(double normX, double normY)
    {
        var monitor = _injector.GetPrimaryMonitorBounds();
        var virtualDesktop = _injector.GetVirtualDesktopBounds();
        return RemotePcCoordinateMapper.MapNormalizedToVirtualDesktopAbsolute(normX, normY, monitor, virtualDesktop);
    }

    private List<ushort> ApplyTransientModifiers(RemotePcModifierFlags modifiers)
    {
        var pressed = new List<ushort>(4);
        void TryPress(RemotePcModifierFlags flag, ushort vk)
        {
            if (modifiers.HasFlag(flag) && !_heldKeys.Contains(vk))
            {
                _injector.SendVirtualKey(vk, keyUp: false);
                pressed.Add(vk);
            }
        }
        TryPress(RemotePcModifierFlags.Ctrl, VK_CONTROL);
        TryPress(RemotePcModifierFlags.Alt, VK_MENU);
        TryPress(RemotePcModifierFlags.Shift, VK_SHIFT);
        TryPress(RemotePcModifierFlags.Win, VK_LWIN);
        return pressed;
    }

    private void ReleaseTransientModifiers(List<ushort> transientMods)
    {
        for (int i = transientMods.Count - 1; i >= 0; i--)
        {
            _injector.SendVirtualKey(transientMods[i], keyUp: true);
        }
    }

    private static (uint Down, uint Up) GetButtonFlags(RemotePcMouseButton button) => button switch
    {
        RemotePcMouseButton.Left => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        RemotePcMouseButton.Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
        RemotePcMouseButton.Middle => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
        _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP)
    };

    private void SetButtonState(RemotePcMouseButton button, bool down)
    {
        switch (button)
        {
            case RemotePcMouseButton.Left: _isLeftDown = down; break;
            case RemotePcMouseButton.Right: _isRightDown = down; break;
            case RemotePcMouseButton.Middle: _isMiddleDown = down; break;
        }
    }

    private static bool IsValidNorm(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && v >= -0.05 && v <= 1.05;

    public void Dispose()
    {
        if (_disposed) return;
        ReleaseAll();
        lock (_lock)
        {
            _disposed = true;
        }
    }
}
