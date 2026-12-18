using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.DesktopAwareness;

public sealed record DesktopBoundingRect(
    double X,
    double Y,
    double Width,
    double Height);

public sealed record ActiveWindowInfo(
    long WindowHandle,
    string Title,
    int ProcessId,
    string ProcessName,
    string ClassName,
    DesktopBoundingRect Bounds,
    bool IsVisible,
    bool IsEnabled,
    bool IsMinimized,
    bool IsProtectedOrInaccessible = false);

public sealed record UIElementInfo(
    string Name,
    string AutomationId,
    string ControlType,
    string ClassName,
    DesktopBoundingRect BoundingRectangle,
    bool IsEnabled,
    bool IsOffscreen,
    IReadOnlyList<string> SupportedPatterns,
    int Depth);

public sealed record DesktopScreenshot(
    int Width,
    int Height,
    string Format,
    byte[] ImageBytes,
    DateTime CapturedAtUtc);

public sealed record UiAutomationHint(
    string Role,
    string Name,
    int CenterX,
    int CenterY,
    int X,
    int Y,
    int W,
    int H,
    bool IsEnabled);

public sealed record DesktopObservation(
    DateTime CapturedAtUtc,
    int CaptureWidth,
    int CaptureHeight,
    int VirtualLeft,
    int VirtualTop,
    int VirtualWidth,
    int VirtualHeight,
    DesktopScreenshot? Screenshot,
    ActiveWindowInfo? ActiveWindow,
    UIElementInfo? FocusedElement,
    IReadOnlyList<UiAutomationHint> UiAutomationHints,
    int CursorX,
    int CursorY,
    bool IsCachedFrame = false);

public sealed record DesktopAwarenessOptions(
    int MaxDepth = 12,
    int MaxElements = 128,
    int TimeoutMs = 1500,
    bool IncludeScreenshot = true,
    bool ExcludePasswordFields = true,
    bool ExcludeSelfProcess = true);

public sealed record DesktopSnapshot(
    DateTime CapturedAtUtc,
    ActiveWindowInfo? ActiveWindow,
    UIElementInfo? FocusedElement,
    IReadOnlyList<UIElementInfo> Elements,
    DesktopScreenshot? Screenshot,
    bool IsPartial,
    IReadOnlyList<string> Warnings);

public interface IUiAutomationProvider
{
    ActiveWindowInfo? GetActiveWindow(bool excludeSelfProcess);
    UIElementInfo? GetFocusedElement(bool excludePasswordFields);
    IReadOnlyList<UIElementInfo> EnumerateElements(
        long windowHandle,
        int maxDepth,
        int maxElements,
        bool excludePasswordFields,
        CancellationToken cancellationToken,
        out bool truncated);
}

public interface IScreenCaptureProvider
{
    DesktopScreenshot? CapturePrimaryScreen(CancellationToken cancellationToken);

    DesktopScreenshot? CaptureScaledVirtualScreenJpeg(
        int maxDimension = 1440,
        int quality = 78,
        CancellationToken cancellationToken = default)
        => CapturePrimaryScreen(cancellationToken);

    (int Left, int Top, int Width, int Height) GetVirtualScreenBounds()
        => (0, 0, 1920, 1080);
}

public interface IDesktopAwarenessService
{
    Task<ActiveWindowInfo?> GetActiveWindowAsync(CancellationToken cancellationToken = default);
    Task<UIElementInfo?> GetFocusedElementAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<UIElementInfo>> EnumerateActiveWindowElementsAsync(
        DesktopAwarenessOptions? options = null,
        CancellationToken cancellationToken = default);
    Task<DesktopScreenshot?> CaptureScreenshotAsync(CancellationToken cancellationToken = default);
    Task<DesktopSnapshot> CaptureSnapshotAsync(
        DesktopAwarenessOptions? options = null,
        CancellationToken cancellationToken = default);

    async Task<DesktopObservation> CaptureObservationAsync(
        bool allowCachedFrame = true,
        CancellationToken cancellationToken = default)
    {
        var snap = await CaptureSnapshotAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return new DesktopObservation(
            CapturedAtUtc: snap.CapturedAtUtc,
            CaptureWidth: snap.Screenshot?.Width ?? 0,
            CaptureHeight: snap.Screenshot?.Height ?? 0,
            VirtualLeft: 0,
            VirtualTop: 0,
            VirtualWidth: snap.Screenshot?.Width ?? 1920,
            VirtualHeight: snap.Screenshot?.Height ?? 1080,
            Screenshot: snap.Screenshot,
            ActiveWindow: snap.ActiveWindow,
            FocusedElement: snap.FocusedElement,
            UiAutomationHints: Array.Empty<UiAutomationHint>(),
            CursorX: 0,
            CursorY: 0);
    }
}
