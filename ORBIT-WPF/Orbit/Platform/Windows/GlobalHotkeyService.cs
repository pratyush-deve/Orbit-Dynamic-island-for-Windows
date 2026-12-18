using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Orbit.Core;

namespace Orbit.Platform.Windows;

public interface IGlobalHotkeyService : IDisposable
{
    bool Register(IntPtr hwnd, uint modifiers, uint vkKey, Action onHotkeyPressed);
    void Unregister();

    event Action? CopilotKeyActivated;
    event Action? EscapeKeyPressed;
    bool IsCopilotHookActive { get; }
    bool StartCopilotKeyListener();
    void StopCopilotKeyListener();
}

/// <summary>
/// Low-level keyboard hook listener for the Windows 11 Copilot hardware key (<c>VK_F23</c> / <c>0x86</c>).
/// Implements tap-to-toggle activation with repeat suppression and strict rejection of ordinary
/// <c>Win+Shift</c> / <c>Win+Shift+S</c> shortcuts. Never blocks ordinary keyboard input.
/// </summary>
public sealed class GlobalHotkeyService : IGlobalHotkeyService
{
    private const string LogCategory = "GLOBAL_HOTKEY";
    public const int VkF23 = 0x86;
    public const int VkEscape = 0x1B;
    public const int VkLWin = 0x5B;
    public const int VkLShift = 0xA0;
    public const int VkShift = 0x10;
    private const int DebounceMs = 250;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    private readonly object _lock = new();
    private NativeMethods.LowLevelKeyboardProc? _hookProc;
    private IntPtr _hookHandle = IntPtr.Zero;
    private bool _disposed;

    private bool _lWinDown;
    private bool _lShiftDown;
    private bool _f23Held;
    private bool _otherKeyPressedWhileChord;
    private long _lastTriggerMs;
    private long _lastEscapeMs;

    public event Action? CopilotKeyActivated;
    public event Action? EscapeKeyPressed;

    public bool IsCopilotHookActive
    {
        get { lock (_lock) return _hookHandle != IntPtr.Zero; }
    }

    public bool Register(IntPtr hwnd, uint modifiers, uint vkKey, Action onHotkeyPressed)
    {
        // Legacy RegisterHotKey path intentionally remains disabled; use StartCopilotKeyListener().
        return false;
    }

    public void Unregister()
    {
        StopCopilotKeyListener();
    }

    public bool StartCopilotKeyListener()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_hookHandle != IntPtr.Zero) return true;

            _hookProc = HookCallback;
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            IntPtr hMod = NativeMethods.GetModuleHandle(curModule?.ModuleName);

            _hookHandle = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_KEYBOARD_LL,
                _hookProc,
                hMod,
                0);

            if (_hookHandle == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                OrbitLogger.Warn(LogCategory, $"Failed to install WH_KEYBOARD_LL Copilot hook (Win32 error {err}).");
                _hookProc = null;
                return false;
            }

            OrbitLogger.Info(LogCategory, "Copilot key WH_KEYBOARD_LL listener installed (VK_F23 / 0x86).");
            return true;
        }
    }

    public void StopCopilotKeyListener()
    {
        lock (_lock)
        {
            if (_hookHandle != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
                _hookProc = null;
                OrbitLogger.Info(LogCategory, "Copilot key WH_KEYBOARD_LL listener removed.");
            }

            _lWinDown = false;
            _lShiftDown = false;
            _f23Held = false;
            _otherKeyPressedWhileChord = false;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero)
        {
            int msg = wParam.ToInt32();
            bool isKeyDown = msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN;
            bool isKeyUp = msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                var hookStruct = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                int vk = (int)hookStruct.vkCode;
                if (isKeyDown && vk == VkEscape)
                {
                    long now = Environment.TickCount64;
                    if (now - _lastEscapeMs >= 180)
                    {
                        _lastEscapeMs = now;
                        _ = System.Threading.Tasks.Task.Run(() =>
                        {
                            try { EscapeKeyPressed?.Invoke(); }
                            catch (Exception ex) { OrbitLogger.Warn(LogCategory, $"EscapeKeyPressed handler failed: {ex.Message}"); }
                        });
                    }
                }

                bool triggered = ProcessKeyEvent(vk, isKeyDown, Environment.TickCount64);
                if (triggered)
                {
                    // Dispatch asynchronously so the low-level hook returns immediately.
                    _ = System.Threading.Tasks.Task.Run(() =>
                    {
                        try { CopilotKeyActivated?.Invoke(); }
                        catch (Exception ex) { OrbitLogger.Warn(LogCategory, $"CopilotKeyActivated handler failed: {ex.Message}"); }
                    });
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    /// <summary>
    /// Processes a low-level keyboard event and returns <c>true</c> if a valid Copilot key
    /// tap-to-toggle activation occurred.
    /// </summary>
    internal bool ProcessKeyEvent(int vkCode, bool isKeyDown, long timestampMs)
    {
        lock (_lock)
        {
            if (vkCode == VkLWin)
            {
                _lWinDown = isKeyDown;
                if (!isKeyDown && !_lShiftDown) _otherKeyPressedWhileChord = false;
                return false;
            }

            if (vkCode == VkLShift || vkCode == VkShift)
            {
                _lShiftDown = isKeyDown;
                if (!isKeyDown && !_lWinDown) _otherKeyPressedWhileChord = false;
                return false;
            }

            if (vkCode == VkF23)
            {
                if (!isKeyDown)
                {
                    _f23Held = false;
                    return false;
                }

                // Suppress key-repeat while held down
                if (_f23Held) return false;
                _f23Held = true;

                if (_otherKeyPressedWhileChord)
                {
                    OrbitLogger.Debug(LogCategory, "Ignored VK_F23 because another chord key was pressed.");
                    return false;
                }

                if (timestampMs - _lastTriggerMs < DebounceMs)
                {
                    return false;
                }

                _lastTriggerMs = timestampMs;
                Orbit.Services.DesktopInteraction.UserTakeoverMonitor.RecordAllowedTriggerActivity();
                OrbitLogger.Info(LogCategory, $"Copilot key detected (VK_F23, LWin={_lWinDown}, LShift={_lShiftDown}).");
                return true;
            }

            // Any other key pressed while Win/Shift is down disqualifies the chord (e.g. Win+Shift+S)
            if (isKeyDown && (_lWinDown || _lShiftDown))
            {
                _otherKeyPressedWhileChord = true;
            }

            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        StopCopilotKeyListener();
    }
}
