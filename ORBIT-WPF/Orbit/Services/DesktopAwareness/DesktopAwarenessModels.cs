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
}
