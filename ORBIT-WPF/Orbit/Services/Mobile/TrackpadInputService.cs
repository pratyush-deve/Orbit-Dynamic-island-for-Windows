using System;
using Orbit.Core;
using Orbit.Models;
using Orbit.Platform.Windows;

namespace Orbit.Services.Mobile;

/// <summary>
/// Native Windows mouse and trackpad event dispatcher using low-latency Win32 input primitives.
/// Automatically releases any logically pressed buttons if the mobile device disconnects.
/// </summary>
public sealed class TrackpadInputService : ITrackpadInputService
{
    private const string LogCategory = "TRACKPAD_INPUT";
    private readonly IMobileConnectionManager? _connectionManager;
    private readonly object _buttonLock = new();
    private bool _isLeftButtonDown;
    private bool _isRightButtonDown;
    private bool _isDisposed;

    public bool IsLeftButtonDown
    {
        get
        {
            lock (_buttonLock) return _isLeftButtonDown;
        }
    }

    public bool IsRightButtonDown
    {
        get
        {
            lock (_buttonLock) return _isRightButtonDown;
        }
    }

    public TrackpadInputService(IMobileConnectionManager? connectionManager = null)
    {
        _connectionManager = connectionManager;
        if (_connectionManager != null)
        {
            _connectionManager.ConnectionStateChanged += OnConnectionStateChanged;
        }
    }

    private void OnConnectionStateChanged(MobileConnectionState state, MobileDevice? device)
    {
        if (state != MobileConnectionState.Connected)
        {
            ReleaseHeldButtons();
        }
    }

    public void HandleMouseMove(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_MOVE, unchecked((uint)dx), unchecked((uint)dy), 0, UIntPtr.Zero);
    }

    public void HandleMouseButton(TrackpadMouseButton button, TrackpadButtonState state)
    {
        lock (_buttonLock)
        {
            switch (button)
            {
                case TrackpadMouseButton.Left:
                    if (state == TrackpadButtonState.Down)
                    {
                        if (!_isLeftButtonDown)
                        {
                            _isLeftButtonDown = true;
                            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                        }
                    }
                    else
                    {
                        if (_isLeftButtonDown)
                        {
                            _isLeftButtonDown = false;
                            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                        }
                    }
                    break;

                case TrackpadMouseButton.Right:
                    if (state == TrackpadButtonState.Down)
                    {
                        if (!_isRightButtonDown)
                        {
                            _isRightButtonDown = true;
                            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
                        }
                    }
                    else
                    {
                        if (_isRightButtonDown)
                        {
                            _isRightButtonDown = false;
                            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
                        }
                    }
                    break;

                case TrackpadMouseButton.Middle:
                    if (state == TrackpadButtonState.Down)
                    {
                        NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_MIDDLEDOWN, 0, 0, 0, UIntPtr.Zero);
                    }
                    else
                    {
                        NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_MIDDLEUP, 0, 0, 0, UIntPtr.Zero);
                    }
                    break;
            }
        }
    }

    public void HandleScroll(int deltaX, int deltaY)
    {
        // On Windows MOUSEEVENTF_WHEEL: positive is scrolling forward (away from user / up)
        if (deltaY != 0)
        {
            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)deltaY), UIntPtr.Zero);
        }
        if (deltaX != 0)
        {
            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_HWHEEL, 0, 0, unchecked((uint)deltaX), UIntPtr.Zero);
        }
    }

    public void HandleZoom(double zoomDelta)
    {
        if (Math.Abs(zoomDelta) < 0.001) return;
        int wheelDelta = zoomDelta > 0 ? 120 : -120;
        try
        {
            NativeMethods.keybd_event(NativeMethods.VK_CONTROL, 0, 0, UIntPtr.Zero);
            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)wheelDelta), UIntPtr.Zero);
        }
        finally
        {
            NativeMethods.keybd_event(NativeMethods.VK_CONTROL, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
    }

    public void ReleaseHeldButtons()
    {
        lock (_buttonLock)
        {
            if (_isLeftButtonDown)
            {
                _isLeftButtonDown = false;
                NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                OrbitLogger.Info(LogCategory, "Safely released held left mouse button.");
            }

            if (_isRightButtonDown)
            {
                _isRightButtonDown = false;
                NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
                OrbitLogger.Info(LogCategory, "Safely released held right mouse button.");
            }
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        ReleaseHeldButtons();

        if (_connectionManager != null)
        {
            _connectionManager.ConnectionStateChanged -= OnConnectionStateChanged;
        }
    }
}
