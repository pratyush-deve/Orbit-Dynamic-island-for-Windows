using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.DesktopAwareness;
using Xunit;

namespace Orbit.Tests;

public sealed class DesktopAwarenessServiceTests
{
    private sealed class FakeUiAutomationProvider : IUiAutomationProvider
    {
        public ActiveWindowInfo? ActiveWindowToReturn { get; set; }
        public UIElementInfo? FocusedElementToReturn { get; set; }
        public IReadOnlyList<UIElementInfo> ElementsToReturn { get; set; } = Array.Empty<UIElementInfo>();
        public bool TruncatedToReturn { get; set; }
        public Exception? EnumerateException { get; set; }
        public int DelayMs { get; set; }
        public int LastMaxDepth { get; private set; }
        public int LastMaxElements { get; private set; }

        public ActiveWindowInfo? GetActiveWindow(bool excludeSelfProcess)
        {
            if (DelayMs > 0) Thread.Sleep(DelayMs);
            return ActiveWindowToReturn;
        }

        public UIElementInfo? GetFocusedElement(bool excludePasswordFields)
        {
            if (DelayMs > 0) Thread.Sleep(DelayMs);
            return FocusedElementToReturn;
        }

        public IReadOnlyList<UIElementInfo> EnumerateElements(
            long windowHandle,
            int maxDepth,
            int maxElements,
            bool excludePasswordFields,
            CancellationToken cancellationToken,
            out bool truncated)
        {
            LastMaxDepth = maxDepth;
            LastMaxElements = maxElements;
            if (DelayMs > 0)
            {
                for (int i = 0; i < DelayMs / 10; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Thread.Sleep(10);
                }
            }
            if (EnumerateException != null) throw EnumerateException;
            truncated = TruncatedToReturn;
            return ElementsToReturn;
        }
    }

    private sealed class FakeScreenCaptureProvider : IScreenCaptureProvider
    {
        public DesktopScreenshot? ScreenshotToReturn { get; set; }
        public Exception? CaptureException { get; set; }

        public DesktopScreenshot? CapturePrimaryScreen(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CaptureException != null) throw CaptureException;
            return ScreenshotToReturn;
        }
    }

    private static ActiveWindowInfo SampleWindow(bool isProtected = false) => new(
        WindowHandle: 0x12345,
        Title: "Visual Studio Code",
        ProcessId: 4242,
        ProcessName: "Code",
        ClassName: "Chrome_WidgetWin_1",
        Bounds: new DesktopBoundingRect(0, 0, 1920, 1080),
        IsVisible: true,
        IsEnabled: true,
        IsMinimized: false,
        IsProtectedOrInaccessible: isProtected);

    private static UIElementInfo SampleElement(string name = "Run", int depth = 1) => new(
        Name: name,
        AutomationId: "run-btn",
        ControlType: "ControlType.Button",
        ClassName: "Button",
        BoundingRectangle: new DesktopBoundingRect(100, 200, 80, 32),
        IsEnabled: true,
        IsOffscreen: false,
        SupportedPatterns: new[] { "InvokePattern" },
        Depth: depth);

    [Fact]
    public async Task GetActiveWindowAsync_ReturnsActiveWindow()
    {
        var uia = new FakeUiAutomationProvider { ActiveWindowToReturn = SampleWindow() };
        var svc = new DesktopAwarenessService(uia, new FakeScreenCaptureProvider());

        var result = await svc.GetActiveWindowAsync();

        Assert.NotNull(result);
        Assert.Equal("Visual Studio Code", result!.Title);
        Assert.Equal(4242, result.ProcessId);
    }

    [Fact]
    public async Task CaptureSnapshotAsync_HandlesMissingActiveWindow()
    {
        var uia = new FakeUiAutomationProvider { ActiveWindowToReturn = null };
        var cap = new FakeScreenCaptureProvider
        {
            ScreenshotToReturn = new DesktopScreenshot(1920, 1080, "png", new byte[] { 1, 2, 3 }, DateTime.UtcNow)
        };
        var svc = new DesktopAwarenessService(uia, cap);

        var snapshot = await svc.CaptureSnapshotAsync();

        Assert.Null(snapshot.ActiveWindow);
        Assert.Empty(snapshot.Elements);
        Assert.NotNull(snapshot.Screenshot);
        Assert.Contains(snapshot.Warnings, w => w.Contains("No eligible active window", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetFocusedElementAsync_ReturnsFocusedElement()
    {
        var uia = new FakeUiAutomationProvider { FocusedElementToReturn = SampleElement("Search Box", 0) };
        var svc = new DesktopAwarenessService(uia, new FakeScreenCaptureProvider());

        var focused = await svc.GetFocusedElementAsync();

        Assert.NotNull(focused);
        Assert.Equal("Search Box", focused!.Name);
        Assert.Contains("InvokePattern", focused.SupportedPatterns);
    }

    [Fact]
    public async Task EnumerateActiveWindowElementsAsync_RespectsDepthAndElementLimits_AndMarksTruncated()
    {
        var uia = new FakeUiAutomationProvider
        {
            ActiveWindowToReturn = SampleWindow(),
            ElementsToReturn = new[] { SampleElement("A", 1), SampleElement("B", 2) },
            TruncatedToReturn = true
        };
        var svc = new DesktopAwarenessService(uia, new FakeScreenCaptureProvider());
        var opts = new DesktopAwarenessOptions(MaxDepth: 3, MaxElements: 25, IncludeScreenshot: false);

        var snapshot = await svc.CaptureSnapshotAsync(opts);

        Assert.Equal(3, uia.LastMaxDepth);
        Assert.Equal(25, uia.LastMaxElements);
        Assert.True(snapshot.IsPartial);
        Assert.Contains(snapshot.Warnings, w => w.Contains("truncated", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CaptureSnapshotAsync_HandlesEnumerationFailureGracefully()
    {
        var uia = new FakeUiAutomationProvider
        {
            ActiveWindowToReturn = SampleWindow(),
            EnumerateException = new UnauthorizedAccessException("UIPI access denied")
        };
        var cap = new FakeScreenCaptureProvider
        {
            ScreenshotToReturn = new DesktopScreenshot(800, 600, "png", new byte[] { 9, 8 }, DateTime.UtcNow)
        };
        var svc = new DesktopAwarenessService(uia, cap);

        var snapshot = await svc.CaptureSnapshotAsync();

        Assert.True(snapshot.IsPartial);
        Assert.NotNull(snapshot.Screenshot);
        Assert.Contains(snapshot.Warnings, w => w.Contains("UI Automation failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CaptureSnapshotAsync_HandlesScreenshotFailureGracefully()
    {
        var uia = new FakeUiAutomationProvider
        {
            ActiveWindowToReturn = SampleWindow(),
            ElementsToReturn = new[] { SampleElement() }
        };
        var cap = new FakeScreenCaptureProvider
        {
            CaptureException = new InvalidOperationException("GDI handle unavailable")
        };
        var svc = new DesktopAwarenessService(uia, cap);

        var snapshot = await svc.CaptureSnapshotAsync();

        Assert.True(snapshot.IsPartial);
        Assert.Null(snapshot.Screenshot);
        Assert.Single(snapshot.Elements);
        Assert.Contains(snapshot.Warnings, w => w.Contains("Screenshot capture failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CaptureSnapshotAsync_RespectsExternalCancellation()
    {
        var uia = new FakeUiAutomationProvider { ActiveWindowToReturn = SampleWindow(), DelayMs = 500 };
        var svc = new DesktopAwarenessService(uia, new FakeScreenCaptureProvider());
        using var cts = new CancellationTokenSource(30);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.CaptureSnapshotAsync(cancellationToken: cts.Token));
    }

    [Fact]
    public async Task CaptureSnapshotAsync_HandlesInternalTimeoutWithoutThrowing()
    {
        var uia = new FakeUiAutomationProvider { ActiveWindowToReturn = SampleWindow(), DelayMs = 400 };
        var cap = new FakeScreenCaptureProvider
        {
            ScreenshotToReturn = new DesktopScreenshot(640, 480, "png", new byte[] { 1 }, DateTime.UtcNow)
        };
        var svc = new DesktopAwarenessService(uia, cap);
        var opts = new DesktopAwarenessOptions(TimeoutMs: 50, IncludeScreenshot: true);

        var snapshot = await svc.CaptureSnapshotAsync(opts);

        Assert.True(snapshot.IsPartial);
        Assert.Contains(snapshot.Warnings, w => w.Contains("timed out", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DesktopSnapshot_SerializesAndDeserializesCleanly()
    {
        var original = new DesktopSnapshot(
            CapturedAtUtc: new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc),
            ActiveWindow: SampleWindow(),
            FocusedElement: SampleElement("Editor", 2),
            Elements: new[] { SampleElement("Run", 1) },
            Screenshot: new DesktopScreenshot(1280, 720, "png", new byte[] { 0x89, 0x50, 0x4E, 0x47 }, DateTime.UtcNow),
            IsPartial: false,
            Warnings: Array.Empty<string>());

        string json = JsonSerializer.Serialize(original);
        var roundTripped = JsonSerializer.Deserialize<DesktopSnapshot>(json);

        Assert.NotNull(roundTripped);
        Assert.Equal(original.ActiveWindow!.Title, roundTripped!.ActiveWindow!.Title);
        Assert.Equal(original.FocusedElement!.Name, roundTripped.FocusedElement!.Name);
        Assert.Single(roundTripped.Elements);
        Assert.Equal(original.Screenshot!.ImageBytes, roundTripped.Screenshot!.ImageBytes);
    }
}
