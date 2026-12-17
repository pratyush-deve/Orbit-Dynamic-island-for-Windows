using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.Ai.Acp;
using Orbit.Services.Ai.Providers;
using Orbit.Services.DesktopAwareness;
using Xunit;

namespace Orbit.Tests;

public sealed class DesktopAwarenessToolBridgeTests
{
    private sealed class FakeDesktopAwarenessService : IDesktopAwarenessService
    {
        public ActiveWindowInfo? ActiveWindowToReturn { get; set; }
        public UIElementInfo? FocusedElementToReturn { get; set; }
        public DesktopSnapshot? SnapshotToReturn { get; set; }
        public DesktopScreenshot? ScreenshotToReturn { get; set; }
        public Exception? ExceptionToThrow { get; set; }
        public DesktopAwarenessOptions? LastOptions { get; private set; }
        public int DelayMs { get; set; }

        public async Task<ActiveWindowInfo?> GetActiveWindowAsync(CancellationToken cancellationToken = default)
        {
            if (DelayMs > 0) await Task.Delay(DelayMs, cancellationToken);
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return ActiveWindowToReturn;
        }

        public async Task<UIElementInfo?> GetFocusedElementAsync(CancellationToken cancellationToken = default)
        {
            if (DelayMs > 0) await Task.Delay(DelayMs, cancellationToken);
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return FocusedElementToReturn;
        }

        public async Task<IReadOnlyList<UIElementInfo>> EnumerateActiveWindowElementsAsync(
            DesktopAwarenessOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            if (DelayMs > 0) await Task.Delay(DelayMs, cancellationToken);
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return SnapshotToReturn?.Elements ?? Array.Empty<UIElementInfo>();
        }

        public async Task<DesktopScreenshot?> CaptureScreenshotAsync(CancellationToken cancellationToken = default)
        {
            if (DelayMs > 0) await Task.Delay(DelayMs, cancellationToken);
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return ScreenshotToReturn;
        }

        public async Task<DesktopSnapshot> CaptureSnapshotAsync(
            DesktopAwarenessOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            if (DelayMs > 0) await Task.Delay(DelayMs, cancellationToken);
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return SnapshotToReturn ?? new DesktopSnapshot(
                DateTime.UtcNow,
                ActiveWindowToReturn,
                FocusedElementToReturn,
                Array.Empty<UIElementInfo>(),
                options?.IncludeScreenshot == true ? ScreenshotToReturn : null,
                false,
                Array.Empty<string>());
        }
    }

    private static ActiveWindowInfo SampleWindow() => new(
        WindowHandle: 0x9999,
        Title: "Notepad",
        ProcessId: 1234,
        ProcessName: "notepad",
        ClassName: "Notepad",
        Bounds: new DesktopBoundingRect(10, 20, 800, 600),
        IsVisible: true,
        IsEnabled: true,
        IsMinimized: false);

    private static UIElementInfo SampleElement() => new(
        Name: "Text Editor",
        AutomationId: "15",
        ControlType: "ControlType.Edit",
        ClassName: "Edit",
        BoundingRectangle: new DesktopBoundingRect(12, 50, 780, 520),
        IsEnabled: true,
        IsOffscreen: false,
        SupportedPatterns: new[] { "TextPattern" },
        Depth: 1);

    [Fact]
    public void ToolDiscovery_ExposesOnlyFiveReadOnlyTools()
    {
        var provider = new DesktopAwarenessToolProvider(new FakeDesktopAwarenessService());
        var defs = provider.GetToolDefinitions();

        Assert.Equal(5, defs.Count);
        Assert.True(provider.IsAllowedTool(DesktopAwarenessToolProvider.ToolGetActiveWindow));
        Assert.True(provider.IsAllowedTool(DesktopAwarenessToolProvider.ToolGetFocusedElement));
        Assert.True(provider.IsAllowedTool(DesktopAwarenessToolProvider.ToolInspectWindow));
        Assert.True(provider.IsAllowedTool(DesktopAwarenessToolProvider.ToolCaptureDesktop));
        Assert.True(provider.IsAllowedTool(DesktopAwarenessToolProvider.ToolGetDesktopSnapshot));

        Assert.False(provider.IsAllowedTool("click"));
        Assert.False(provider.IsAllowedTool("type_text"));
        Assert.False(provider.IsAllowedTool("run_shell"));
    }

    [Fact]
    public async Task InvokeAsync_RejectsUnknownTool()
    {
        var provider = new DesktopAwarenessToolProvider(new FakeDesktopAwarenessService());
        var res = await provider.InvokeAsync("click_button");

        Assert.False(res.Success);
        Assert.Contains("not allowed", res.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvokeAsync_RejectsInvalidArguments()
    {
        var provider = new DesktopAwarenessToolProvider(new FakeDesktopAwarenessService());

        using var arrayDoc = JsonDocument.Parse("[1,2,3]");
        var nonObj = await provider.InvokeAsync(DesktopAwarenessToolProvider.ToolInspectWindow, arrayDoc.RootElement);
        Assert.False(nonObj.Success);

        using var unknownKeyDoc = JsonDocument.Parse("{\"unknownArg\":1}");
        var unknownKey = await provider.InvokeAsync(DesktopAwarenessToolProvider.ToolInspectWindow, unknownKeyDoc.RootElement);
        Assert.False(unknownKey.Success);
        Assert.Contains("Unsupported argument", unknownKey.ErrorMessage);

        using var outOfRangeDoc = JsonDocument.Parse("{\"maxElements\":9999}");
        var outOfRange = await provider.InvokeAsync(DesktopAwarenessToolProvider.ToolInspectWindow, outOfRangeDoc.RootElement);
        Assert.False(outOfRange.Success);
        Assert.Contains("between", outOfRange.ErrorMessage);
    }

    [Fact]
    public async Task InvokeAsync_GetActiveWindowAndFocusedElement_Succeed()
    {
        var svc = new FakeDesktopAwarenessService
        {
            ActiveWindowToReturn = SampleWindow(),
            FocusedElementToReturn = SampleElement()
        };
        var provider = new DesktopAwarenessToolProvider(svc);

        var winRes = await provider.InvokeAsync(DesktopAwarenessToolProvider.ToolGetActiveWindow);
        Assert.True(winRes.Success);
        Assert.IsType<ActiveWindowInfo>(winRes.Data);

        var focusRes = await provider.InvokeAsync(DesktopAwarenessToolProvider.ToolGetFocusedElement);
        Assert.True(focusRes.Success);
        Assert.IsType<UIElementInfo>(focusRes.Data);
    }

    [Fact]
    public async Task InvokeAsync_InspectWindow_EnforcesBoundsAndSensitiveFiltering()
    {
        var svc = new FakeDesktopAwarenessService
        {
            SnapshotToReturn = new DesktopSnapshot(
                DateTime.UtcNow,
                SampleWindow(),
                SampleElement(),
                new[] { SampleElement() },
                null,
                IsPartial: true,
                Warnings: new[] { "Truncated" })
        };
        var provider = new DesktopAwarenessToolProvider(svc);

        using var doc = JsonDocument.Parse("{\"maxDepth\":5,\"maxElements\":40}");
        var res = await provider.InvokeAsync(DesktopAwarenessToolProvider.ToolInspectWindow, doc.RootElement);

        Assert.True(res.Success);
        Assert.True(res.IsTruncated);
        Assert.NotNull(svc.LastOptions);
        Assert.Equal(5, svc.LastOptions!.MaxDepth);
        Assert.Equal(40, svc.LastOptions.MaxElements);
        Assert.True(svc.LastOptions.ExcludePasswordFields);
        Assert.True(svc.LastOptions.ExcludeSelfProcess);
        Assert.False(svc.LastOptions.IncludeScreenshot);
    }

    [Fact]
    public async Task InvokeAsync_CaptureDesktop_ReturnsScreenshotWithoutInventedDescription()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var svc = new FakeDesktopAwarenessService
        {
            ScreenshotToReturn = new DesktopScreenshot(1920, 1080, "png", png, DateTime.UtcNow)
        };
        var provider = new DesktopAwarenessToolProvider(svc);

        var res = await provider.InvokeAsync(DesktopAwarenessToolProvider.ToolCaptureDesktop);

        Assert.True(res.Success);
        Assert.NotNull(res.Screenshot);
        Assert.Equal(png, res.Screenshot!.ImageBytes);

        var blocks = AntigravityAcpBackendProvider.BuildToolResultPromptBlocks(res);
        Assert.Equal(2, blocks.Length);
        string imageBlockJson = JsonSerializer.Serialize(blocks[1]);
        Assert.Contains("\"type\":\"image\"", imageBlockJson);
        Assert.Contains("\"mimeType\":\"image/png\"", imageBlockJson);
        Assert.Contains(Convert.ToBase64String(png), imageBlockJson);
    }

    [Fact]
    public void TryParseOrbitToolCall_ParsesRawAndFencedJson()
    {
        bool okRaw = AntigravityAcpBackendProvider.TryParseOrbitToolCall(
            "{\"orbit_tool_call\":{\"name\":\"get_active_window\",\"arguments\":{}}}",
            out string name1,
            out _);
        Assert.True(okRaw);
        Assert.Equal("get_active_window", name1);

        bool okFenced = AntigravityAcpBackendProvider.TryParseOrbitToolCall(
            "```json\n{\"orbit_tool_call\":{\"name\":\"inspect_window\",\"arguments\":{\"maxDepth\":4}}}\n```",
            out string name2,
            out JsonElement? args2);
        Assert.True(okFenced);
        Assert.Equal("inspect_window", name2);
        Assert.Equal(4, args2!.Value.GetProperty("maxDepth").GetInt32());

        bool notTool = AntigravityAcpBackendProvider.TryParseOrbitToolCall(
            "You are currently using Notepad.",
            out _,
            out _);
        Assert.False(notTool);
    }

    [Fact]
    public async Task InvokeAsync_PropagatesCancellationAndHandlesServiceExceptions()
    {
        var slowSvc = new FakeDesktopAwarenessService { DelayMs = 500 };
        var slowProvider = new DesktopAwarenessToolProvider(slowSvc);
        using var cts = new CancellationTokenSource(25);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            slowProvider.InvokeAsync(DesktopAwarenessToolProvider.ToolGetActiveWindow, cancellationToken: cts.Token));

        var failingSvc = new FakeDesktopAwarenessService { ExceptionToThrow = new InvalidOperationException("UIA crashed") };
        var failingProvider = new DesktopAwarenessToolProvider(failingSvc);
        var errRes = await failingProvider.InvokeAsync(DesktopAwarenessToolProvider.ToolGetActiveWindow);
        Assert.False(errRes.Success);
        Assert.Contains("UIA crashed", errRes.ErrorMessage);
    }

    [Fact]
    public async Task AcpJsonRpcClient_ProcessTerminationDuringRequest_CompletesPendingWithIOException()
    {
        var outStream = new MemoryStream();
        var writer = new StreamWriter(outStream) { AutoFlush = true };
        using var serverPipe = new AnonymousPipeServerStream(PipeDirection.Out);
        using var clientPipe = new AnonymousPipeClientStream(PipeDirection.In, serverPipe.ClientSafePipeHandle);
        var reader = new StreamReader(clientPipe);

        using var rpc = new AcpJsonRpcClient(writer, reader);
        var requestTask = rpc.SendRequestAsync("session/prompt", new { sessionId = "s1" });

        // Simulate agy.exe terminating mid-request by closing the stdout pipe
        await Task.Delay(30);
        serverPipe.Dispose();

        await Assert.ThrowsAsync<IOException>(() => requestTask);
    }
}
