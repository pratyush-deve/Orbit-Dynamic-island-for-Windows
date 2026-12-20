using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.DesktopInteraction;

public sealed record UserTakeoverEvent(
    string Reason,
    DateTime OccurredAtUtc);

public interface IUserTakeoverMonitor : IDisposable
{
    event Action<UserTakeoverEvent>? TakeoverDetected;
    bool IsMonitoring { get; }
    void StartMonitoring(Func<IReadOnlyCollection<ushort>>? heldKeysProvider = null, Func<IReadOnlyCollection<DesktopMouseButton>>? heldButtonsProvider = null);
    void StopMonitoring();
    void RecordInjectedCursorTarget(int x, int y);
    void RecordInjectedInputActivity();
    bool IsUserCurrentlyInControl(out string? reason)
    {
        reason = null;
        return false;
    }
}

/// <summary>
/// Monitors physical mouse and keyboard activity during active AI desktop execution.
/// Filters out ORBIT's own injected inputs so the user can always take over immediately.
/// </summary>
public sealed class UserTakeoverMonitor : IUserTakeoverMonitor
{
    private const int PollIntervalMs = 40;
    private const int CursorDriftTolerancePx = 180;
    private const int ConsecutiveDriftSamplesRequired = 2;
    private int _consecutiveDriftSamples;
    private const int InjectedInputGraceMs = 250;
    private const int ActiveUserControlWindowMs = 1200;

    private static long _lastAllowedTriggerTicks;

    /// <summary>
    /// Records an intentional ORBIT activation key press (e.g. Copilot hotkey) so it is not
    /// mistaken for conflicting user takeover input during the immediate startup window.
    /// </summary>
    public static void RecordAllowedTriggerActivity()
    {
        Interlocked.Exchange(ref _lastAllowedTriggerTicks, Environment.TickCount64);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Func<IReadOnlyCollection<ushort>>? _heldKeysProvider;
    private Func<IReadOnlyCollection<DesktopMouseButton>>? _heldButtonsProvider;
    private (int X, int Y)? _expectedCursor;
    private long _lastInjectedInputTicks;
    private bool _disposed;

    public event Action<UserTakeoverEvent>? TakeoverDetected;
    public bool IsMonitoring { get; private set; }

    public void RecordInjectedCursorTarget(int x, int y)
    {
        lock (_lock)
        {
            _expectedCursor = (x, y);
            _lastInjectedInputTicks = Environment.TickCount64;
        }
    }

    public void RecordInjectedInputActivity()
    {
        lock (_lock)
        {
            _lastInjectedInputTicks = Environment.TickCount64;
        }
    }

    public void StartMonitoring(
        Func<IReadOnlyCollection<ushort>>? heldKeysProvider = null,
        Func<IReadOnlyCollection<DesktopMouseButton>>? heldButtonsProvider = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        StopMonitoring();

        lock (_lock)
        {
            _heldKeysProvider = heldKeysProvider;
            _heldButtonsProvider = heldButtonsProvider;
            _expectedCursor = GetCursorPos(out var pt) ? (pt.X, pt.Y) : null;
            _lastInjectedInputTicks = Environment.TickCount64;
            _cts = new CancellationTokenSource();
            IsMonitoring = true;
        }

        var token = _cts.Token;
        _ = Task.Run(() => PollLoopAsync(token), token);
    }

    public void StopMonitoring()
    {
        lock (_lock)
        {
            IsMonitoring = false;
            try { _cts?.Cancel(); } catch { }
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                var cur = GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
                var pressedPhysical = DetectPhysicalPressedInput();

                string? takeoverReason = EvaluateSample(
                    currentCursor: cur,
                    physicalInputDetected: pressedPhysical,
                    nowTicks: Environment.TickCount64);

                if (takeoverReason != null)
                {
                    StopMonitoring();
                    TakeoverDetected?.Invoke(new UserTakeoverEvent(takeoverReason, DateTime.UtcNow));
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }
        }
    }

    /// <summary>
    /// Pure evaluation helper (unit-testable without Win32 hooks) that distinguishes
    /// ORBIT's own injected cursor moves and input windows from physical user takeover.
    /// </summary>
    internal string? EvaluateSample(
        (int X, int Y) currentCursor,
        string? physicalInputDetected,
        long nowTicks)
    {
        (int X, int Y)? expected;
        long lastInjected;
        lock (_lock)
        {
            expected = _expectedCursor;
            lastInjected = _lastInjectedInputTicks;
        }

        bool withinInjectedGrace = (nowTicks - lastInjected) <= InjectedInputGraceMs;

        if (!string.IsNullOrEmpty(physicalInputDetected) && !withinInjectedGrace)
        {
            return $"Physical user input detected ({physicalInputDetected}).";
        }

        if (expected.HasValue)
        {
            double dx = currentCursor.X - expected.Value.X;
            double dy = currentCursor.Y - expected.Value.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist > CursorDriftTolerancePx && !withinInjectedGrace)
            {
                _consecutiveDriftSamples++;
                if (_consecutiveDriftSamples >= ConsecutiveDriftSamplesRequired)
                {
                    _consecutiveDriftSamples = 0;
                    return $"Physical pointer movement detected (delta={dist:F0}px).";
                }
                return null;
            }
            _consecutiveDriftSamples = 0;
        }

        return null;
    }

    private string? DetectPhysicalPressedInput()
    {
        var heldKeys = _heldKeysProvider?.Invoke() ?? Array.Empty<ushort>();
        var heldButtons = _heldButtonsProvider?.Invoke() ?? Array.Empty<DesktopMouseButton>();

        var heldKeySet = new HashSet<ushort>(heldKeys);

        // Mouse buttons (VK_LBUTTON=1, VK_RBUTTON=2, VK_MBUTTON=4)
        if (!heldButtons.Contains(DesktopMouseButton.Left) && (GetAsyncKeyState(0x01) & 0x8000) != 0)
            return "Mouse Left";
        if (!heldButtons.Contains(DesktopMouseButton.Right) && (GetAsyncKeyState(0x02) & 0x8000) != 0)
            return "Mouse Right";
        if (!heldButtons.Contains(DesktopMouseButton.Middle) && (GetAsyncKeyState(0x04) & 0x8000) != 0)
            return "Mouse Middle";

        // Keyboard keys 0x08..0xDF (excluding F13..F24 OEM macro/Copilot keys 0x7C..0x87 and gamepad 0xC3..0xDA;
        // laptop OEM firmware often latches VK_F23 / 0x86 in GetAsyncKeyState after Copilot key taps!)
        for (int vk = 0x08; vk < 0xE0; vk++)
        {
            if (vk >= 0x7C && vk <= 0x87) continue;
            if (vk >= 0xC3 && vk <= 0xDA) continue;
            if (heldKeySet.Contains((ushort)vk)) continue;
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
            {
                return $"Key 0x{vk:X2}";
            }
        }

        return null;
    }

    public bool IsUserCurrentlyInControl(out string? reason)
    {
        reason = null;
        long nowTicks = Environment.TickCount64;
        long lastInjected;
        lock (_lock)
        {
            lastInjected = _lastInjectedInputTicks;
        }

        if ((nowTicks - lastInjected) <= ActiveUserControlWindowMs)
        {
            return false;
        }

        long lastTrigger = Interlocked.Read(ref _lastAllowedTriggerTicks);
        if ((nowTicks - lastTrigger) <= 1800)
        {
            return false;
        }

        string? heldNow = DetectPhysicalPressedInput();
        if (!string.IsNullOrEmpty(heldNow))
        {
            reason = $"Paused: you are holding {heldNow}";
            return true;
        }

        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (GetLastInputInfo(ref lii))
        {
            uint elapsedMs = unchecked((uint)Environment.TickCount - lii.dwTime);
            if (elapsedMs <= ActiveUserControlWindowMs)
            {
                reason = "Paused: you are actively using mouse/keyboard";
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopMonitoring();
    }
}
