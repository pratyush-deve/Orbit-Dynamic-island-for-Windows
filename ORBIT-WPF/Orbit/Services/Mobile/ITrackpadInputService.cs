using System;

namespace Orbit.Services.Mobile;

/// <summary>
/// Mouse button identifiers for trackpad operations.
/// </summary>
public enum TrackpadMouseButton
{
    Left,
    Right,
    Middle
}

/// <summary>
/// Press or release state for trackpad mouse buttons.
/// </summary>
public enum TrackpadButtonState
{
    Down,
    Up
}

/// <summary>
/// High-performance Windows mouse and trackpad input simulation service.
/// Guarantees safe button state recovery on disconnection, cancellation, or error.
/// </summary>
public interface ITrackpadInputService : IDisposable
{
    bool IsLeftButtonDown { get; }
    bool IsRightButtonDown { get; }
    void HandleMouseMove(int dx, int dy);
    void HandleMouseButton(TrackpadMouseButton button, TrackpadButtonState state);
    void HandleScroll(int deltaX, int deltaY);
    void HandleZoom(double zoomDelta);
    void ReleaseHeldButtons();
}
