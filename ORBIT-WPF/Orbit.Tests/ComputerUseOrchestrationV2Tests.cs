using System.Text.Json;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Providers;
using Orbit.Services.Commands;
using Orbit.Services.DesktopAwareness;
using Orbit.Services.DesktopInteraction;
using Orbit.Services.Mobile.Voice;
using Xunit;

namespace Orbit.Tests;

public sealed class ComputerUseOrchestrationV2Tests
{
    [Fact]
    public void CoordinateConverter_MultiMonitorNegativeOrigin_MapsAccurately()
    {
        var (px0, py0) = CoordinateConverter.NormalizedToPhysical(0, 0, -1920, 0, 3840, 1080);
        Assert.Equal(-1920, px0);
        Assert.Equal(0, py0);

        var (pxMax, pyMax) = CoordinateConverter.NormalizedToPhysical(1000, 1000, -1920, 0, 3840, 1080);
        Assert.Equal(1919, pxMax);
        Assert.Equal(1079, pyMax);

        var (nx, ny) = CoordinateConverter.PhysicalToNormalized(0, 540, -1920, 0, 3840, 1080);
        Assert.InRange(nx, 499, 501);
        Assert.InRange(ny, 499, 501);
    }

    [Fact]
    public void CoordinateConverter_RejectsNonFiniteAndClampsOutOfRange()
    {
        Assert.Throws<ArgumentException>(() =>
            CoordinateConverter.NormalizedToPhysical(double.NaN, 500, 0, 0, 1920, 1080));
        Assert.Throws<ArgumentException>(() =>
            CoordinateConverter.NormalizedToPhysical(500, double.PositiveInfinity, 0, 0, 1920, 1080));

        var (cx, cy) = CoordinateConverter.NormalizedToPhysical(-50, 1500, 0, 0, 1920, 1080);
        Assert.Equal(0, cx);
        Assert.Equal(1079, cy);
    }

    [Fact]
    public void ComputeScaledDimensions_CapsLongestEdgeAt1440()
    {
        var (w1, h1) = GdiScreenCaptureProvider.ComputeScaledDimensions(3840, 2160, 1440);
        Assert.Equal(1440, w1);
        Assert.Equal(810, h1);

        var (w2, h2) = GdiScreenCaptureProvider.ComputeScaledDimensions(1280, 720, 1440);
        Assert.Equal(1280, w2);
        Assert.Equal(720, h2);
    }

    [Fact]
    public void BuildNormalizedHints_ExcludesOffscreenAndCapsAt60()
    {
        var elements = new List<UIElementInfo>();
        elements.Add(new UIElementInfo("Hidden", "h1", "ControlType.Button", "Btn",
            new DesktopBoundingRect(10, 10, 50, 20), true, IsOffscreen: true, Array.Empty<string>(), 1));
        for (int i = 0; i < 80; i++)
        {
            elements.Add(new UIElementInfo($"Button {i}", $"id-{i}", "ControlType.Button", "Btn",
                new DesktopBoundingRect(100, 100, 100, 40), true, IsOffscreen: false, Array.Empty<string>(), 1));
        }

        var hints = DesktopAwarenessService.BuildNormalizedHints(elements, 0, 0, 1920, 1080);
        Assert.Equal(60, hints.Count);
        Assert.All(hints, h =>
        {
            Assert.Equal("button", h.Role);
            Assert.DoesNotContain("Hidden", h.Name);
            Assert.InRange(h.CenterX, 0, 1000);
            Assert.InRange(h.CenterY, 0, 1000);
        });
    }

    [Fact]
    public async Task CaptureObservationAsync_Uses180msCacheWhenAllowed()
    {
        var uia = new StubUiAutomation();
        var cap = new StubScreenCapture();
        var service = new DesktopAwarenessService(uia, cap);

        var obs1 = await service.CaptureObservationAsync(allowCachedFrame: true);
        var obs2 = await service.CaptureObservationAsync(allowCachedFrame: true);
        var obs3 = await service.CaptureObservationAsync(allowCachedFrame: false);

        Assert.False(obs1.IsCachedFrame);
        Assert.True(obs2.IsCachedFrame);
        Assert.False(obs3.IsCachedFrame);
        Assert.Equal(2, cap.CaptureCount);
    }

    [Fact]
    public void BuildToolResultPromptBlocks_AttachesUniqueJpegAndContinuationPrompt()
    {
        var bytes1 = new byte[] { 1, 2, 3, 4 };
        var bytes2 = new byte[] { 5, 6, 7, 8 };
        var obs1 = new DesktopObservation(DateTime.UtcNow, 1440, 810, 0, 0, 1920, 1080,
            new DesktopScreenshot(1440, 810, "jpeg", bytes1, DateTime.UtcNow),
            null, null, Array.Empty<UiAutomationHint>(), 500, 500);
        var obs2Same = obs1 with { };
        var obs3New = obs1 with { Screenshot = new DesktopScreenshot(1440, 810, "jpeg", bytes2, DateTime.UtcNow) };

        string? lastHash = null;
        var initialBlocks = AntigravityAcpBackendProvider.BuildInitialPromptBlocks("Open Notepad", obs1, ref lastHash);
        Assert.Equal(2, initialBlocks.Length);

        var dupResultBlocks = AntigravityAcpBackendProvider.BuildToolResultPromptBlocks(
            new DesktopAwarenessToolResult("launch_app", true), obs2Same, ref lastHash);
        Assert.Single(dupResultBlocks); // Duplicate screenshot skipped!

        var newResultBlocks = AntigravityAcpBackendProvider.BuildToolResultPromptBlocks(
            new DesktopAwarenessToolResult("type_text", true), obs3New, ref lastHash);
        Assert.Equal(2, newResultBlocks.Length); // Fresh screenshot attached!

        string textJson = JsonSerializer.Serialize(newResultBlocks[0]);
        Assert.DoesNotContain("Now answer the user's request based strictly", textJson);
        Assert.Contains("Your previous action has completed", textJson);
    }

    [Fact]
    public async Task InvokeBatchAsync_RoutesLaunchAppThroughExecutor_AndBlocksOnEmergencyStop()
    {
        var sim = new StubInputSimulator();
        var uia = new StubUiaInteraction();
        var appSvc = new StubAppService();
        var interaction = new DesktopInteractionService(sim, uia, appService: appSvc);
        var perms = new DesktopPermissionService(uiPromptHandler: (req, _) => Task.FromResult(new DesktopPermissionDecision(req.RequestId, req.Sequence.SequenceId, true)));
        var takeover = new StubTakeoverMonitor();
        var executor = new DesktopActionExecutor(interaction, perms, takeover, inputSimulator: sim);
        var provider = new DesktopInteractionToolProvider(executor, uia, appSvc);

        using var doc = JsonDocument.Parse("{\"app\":\"notepad\"}");
        using var clickDoc = JsonDocument.Parse("{\"x\":500,\"y\":500}");
        var batch = await provider.InvokeBatchAsync(new[]
        {
            ("launch_app", (JsonElement?)doc.RootElement.Clone()),
            ("click_coordinates", (JsonElement?)clickDoc.RootElement.Clone())
        }, "req-batch-1");

        Assert.True(batch.Success);
        Assert.Equal("notepad", appSvc.LastLaunchedApp);
        // 500, 500 normalized on 1920x1080 -> ~960, ~540
        Assert.InRange(sim.LastMoveX, 958, 962);
        Assert.InRange(sim.LastMoveY, 538, 542);

        executor.TriggerEmergencyStop();
        var blocked = await provider.InvokeAsync("launch_app", doc.RootElement);
        Assert.False(blocked.Success);
        Assert.Contains("emergency stop", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MobileVoiceService_PropagatesAndroidOrigin()
    {
        var fakeAi = new OriginCapturingAiService();
        var voice = new MobileVoiceService(fakeAi);

        var startResp = voice.ProcessEvent("{\"v\":1,\"type\":\"voice.session.start\",\"sessionId\":\"s1\",\"seq\":1}", "dev-1");
        Assert.True(startResp.Accepted);

        var submitResp = await voice.SubmitUtteranceAsync("s1", "dev-1", "req-origin-1", "Open Notepad");
        Assert.True(submitResp.Accepted);

        await Task.Delay(50);
        Assert.Equal("Android", fakeAi.LastOrigin);
    }

    [Fact]
    public void DynamicAppRegistry_RecognizesCatalogAndCamera_WhileBypassingCompoundCommands()
    {
        var catalogStub = new StubCatalogAppService();
        var registry = new AppRegistry(catalogStub);
        var parser = new CommandParser(registry);

        var cam = parser.Parse("open camera");
        Assert.Equal(CommandType.LaunchApp, cam.Type);
        Assert.True(cam.Confidence >= 0.90f);
        Assert.Equal("microsoft.windows.camera:", registry.ResolveApp("camera")?.ExecutableOrUri);

        // STT leading filler ("The open gamera") parses as LaunchApp with typo confidence (<0.90f)
        // so AiAssistantService runs Antigravity 1-shot spelling check + highest-similarity actual app match!
        var theGamera = parser.Parse("The open gamera");
        Assert.Equal("gamera", AiAssistantService.ExtractSpokenAppQuery("The open gamera"));
        Assert.True(theGamera.Type is CommandType.LaunchApp or CommandType.Clarification);
        Assert.True(theGamera.Confidence < 0.90f);

        // Highest-similarity actual app scoring & strict website exclusion
        Assert.True(DesktopAppService.IsWebsiteOrUninstaller("Google", "https://www.google.com"));
        Assert.False(DesktopAppService.IsWebsiteOrUninstaller("Camera", "microsoft.windows.camera:"));
        Assert.True(DesktopAppService.ComputeSimilarity("camera", "camera") > DesktopAppService.ComputeSimilarity("gamera", "calculator"));

        // User-in-control / takeover immediately halts ACP tool continuation
        var takeoverResult = new DesktopAwarenessToolResult(
            "desktop_batch",
            false,
            Data: new { status = "InterruptedByUser", errorCode = "USER_TAKEOVER" },
            ErrorMessage: "Paused: you are actively using mouse/keyboard");
        Assert.True(AntigravityAcpBackendProvider.IsUserControlOrEmergencyHalt(takeoverResult));

        var dynamicVlc = parser.Parse("open vlc media player");
        Assert.Equal(CommandType.LaunchApp, dynamicVlc.Type);
        Assert.True(dynamicVlc.Confidence >= 0.90f);
        Assert.Equal(@"C:\Program Files\VideoLAN\VLC\vlc.exe", registry.ResolveApp("vlc media player")?.ExecutableOrUri);

        // Compound command must NOT stop at single-shot local launch; goes to Antigravity!
        var compound = parser.Parse("open chrome and search orbit");
        Assert.False(compound.Type == CommandType.LaunchApp && compound.Confidence >= 0.60f);
    }

    [Fact]
    public async Task LiveOverlayAndSmoothCursorGlide_ExecuteThroughBatchExecutor()
    {
        var fastOpts = new DesktopInteractionOptions(
            MinCursorGlideDurationMs: 30,
            MaxCursorGlideDurationMs: 60,
            CursorGlideFrameMs: 0,
            ColoringFrameMs: 0);
        var sim = new StubGlideInputSimulator();
        var uia = new StubUiaInteraction();
        var overlay = new StubVisualOverlay();
        var cursorOverlay = new StubCursorOverlay();
        var interaction = new DesktopInteractionService(sim, uia, fastOpts, cursorOverlay: cursorOverlay, visualOverlay: overlay, isPaintCanvasActive: () => false);
        var perms = new DesktopPermissionService(uiPromptHandler: (req, _) =>
            Task.FromResult(new DesktopPermissionDecision(req.RequestId, req.Sequence.SequenceId, true)));
        var executor = new DesktopActionExecutor(interaction, perms, new StubTakeoverMonitor(), inputSimulator: sim, cursorOverlay: cursorOverlay);
        var provider = new DesktopInteractionToolProvider(executor, uia);

        using var moveDoc = JsonDocument.Parse("{\"x\":500,\"y\":500}");
        using var labelDoc = JsonDocument.Parse("{\"x\":500,\"y\":220,\"text\":\"Human\",\"color\":\"cyan\"}");
        using var boxDoc = JsonDocument.Parse("{\"x\":420,\"y\":250,\"width\":160,\"height\":220,\"text\":\"Face\"}");
        using var circleDoc = JsonDocument.Parse("{\"x\":300,\"y\":300,\"width\":120,\"height\":120,\"text\":\"Target\",\"color\":\"green\"}");
        using var arrowDoc = JsonDocument.Parse("{\"x\":100,\"y\":100,\"endX\":300,\"endY\":300,\"text\":\"Look here\",\"color\":\"#EF4444\"}");

        var res = await provider.InvokeBatchAsync(new[]
        {
            ("move_mouse", (JsonElement?)moveDoc.RootElement.Clone()),
            ("label", (JsonElement?)labelDoc.RootElement.Clone()),
            ("box", (JsonElement?)boxDoc.RootElement.Clone()),
            ("circle", (JsonElement?)circleDoc.RootElement.Clone()),
            ("arrow", (JsonElement?)arrowDoc.RootElement.Clone())
        }, "overlay-batch-1");

        Assert.True(res.Success);
        Assert.True(sim.MoveCount >= 12); // Smooth live cursor glide + live simulated outline drawing!
        Assert.Equal(0, sim.MouseDownCount); // Simulated screen overlay drawing NEVER holds real mouse button down!
        Assert.Contains("label:500,220:Human:cyan", overlay.Events);
        Assert.Contains("beginPath:Face:", overlay.Events);
        Assert.Contains("beginPath:Target:green", overlay.Events);
        Assert.Contains("beginPath:Look here:#EF4444", overlay.Events);
        Assert.Contains("completePath:arrow=True", overlay.Events);
        Assert.Contains("coloring:True:green", cursorOverlay.Events);
    }

    [Fact]
    public async Task DrawPath_SimulatesOverlayNormally_AndHoldsMouseOnlyInMsPaint()
    {
        var fastOpts = new DesktopInteractionOptions(
            MinCursorGlideDurationMs: 20,
            MaxCursorGlideDurationMs: 40,
            CursorGlideFrameMs: 0,
            ColoringFrameMs: 0);

        // 1. Normal mode (not MS Paint): simulates curve drawing on screen overlay without holding mouse down
        var simNormal = new StubGlideInputSimulator();
        var uia = new StubUiaInteraction();
        var overlay = new StubVisualOverlay();
        var cursorNormal = new StubCursorOverlay();
        var svcNormal = new DesktopInteractionService(simNormal, uia, fastOpts, cursorOverlay: cursorNormal, visualOverlay: overlay, isPaintCanvasActive: () => false);
        var perms = new DesktopPermissionService(uiPromptHandler: (req, _) =>
            Task.FromResult(new DesktopPermissionDecision(req.RequestId, req.Sequence.SequenceId, true)));
        var execNormal = new DesktopActionExecutor(svcNormal, perms, new StubTakeoverMonitor(), inputSimulator: simNormal, cursorOverlay: cursorNormal);
        var provNormal = new DesktopInteractionToolProvider(execNormal, uia);

        using var smileDoc = JsonDocument.Parse("{\"preset\":\"smile\",\"x\":380,\"y\":420,\"width\":240,\"height\":140,\"color\":\"yellow\",\"text\":\"Smile\"}");
        var normalRes = await provNormal.InvokeBatchAsync(new[] { ("draw_path", (JsonElement?)smileDoc.RootElement.Clone()) }, "smile-overlay");
        Assert.True(normalRes.Success);
        Assert.Equal(0, simNormal.MouseDownCount);
        Assert.True(overlay.AnimatedPathSegmentCount >= 18);
        Assert.Contains("coloring:True:yellow", cursorNormal.Events);

        // 2. MS Paint mode: holds left mouse button down, traces smooth Catmull-Rom curve, then releases cleanly
        var simPaint = new StubGlideInputSimulator();
        var cursorPaint = new StubCursorOverlay();
        var svcPaint = new DesktopInteractionService(simPaint, uia, fastOpts, cursorOverlay: cursorPaint, visualOverlay: overlay, isPaintCanvasActive: () => true);
        var execPaint = new DesktopActionExecutor(svcPaint, perms, new StubTakeoverMonitor(), inputSimulator: simPaint, cursorOverlay: cursorPaint);
        var provPaint = new DesktopInteractionToolProvider(execPaint, uia);

        using var curveDoc = JsonDocument.Parse("{\"points\":[{\"x\":300,\"y\":500},{\"x\":400,\"y\":600},{\"x\":500,\"y\":500}],\"smooth\":true}");
        var paintRes = await provPaint.InvokeBatchAsync(new[] { ("draw_path", (JsonElement?)curveDoc.RootElement.Clone()) }, "paint-curve");
        Assert.True(paintRes.Success);
        Assert.Equal(1, simPaint.MouseDownCount);
        Assert.Equal(1, simPaint.MouseUpCount);
        Assert.Contains("coloring:True:", cursorPaint.Events);
        Assert.Contains("coloring:False:", cursorPaint.Events);
    }

    [Fact]
    public async Task ColorInsideShape_AnimatesCursorStrokesStrictlyInsideCircleAndRestoresOnTakeover()
    {
        // 1. Verify all generated circle-coloring waypoints lie strictly inside the ellipse boundary
        var circleWaypoints = MouseController.BuildDiagonalColoringWaypoints("circle", 300, 200, 200, 160);
        Assert.True(circleWaypoints.Count >= 16);
        double cx = 400.0, cy = 280.0, rx = 100.0, ry = 80.0;
        foreach (var (nx, ny) in circleWaypoints)
        {
            double normEllipse = (((nx - cx) / rx) * ((nx - cx) / rx)) + (((ny - cy) / ry) * ((ny - cy) / ry));
            Assert.True(normEllipse <= 1.0, $"Waypoint ({nx},{ny}) fell outside circle (ellipseValue={normEllipse:F3})");
        }

        // 1b. Verify arbitrary polygon scanline waypoints sweep edge-to-edge inside a triangle
        var triWaypoints = MouseController.BuildPolygonScanlineWaypoints([(500, 200), (700, 600), (300, 600)]);
        Assert.True(triWaypoints.Count >= 18);
        foreach (var (tx, ty) in triWaypoints)
        {
            Assert.InRange(ty, 200, 600);
            double halfSpan = (ty - 200) * 0.5; // Triangle widens linearly from x=500 at y=200 to [300..700] at y=600
            Assert.InRange(tx, 500 - halfSpan - 2, 500 + halfSpan + 2);
        }

        // 2. Verify color_shape executes progressive cursor brush strokes and coloring aura lifecycle
        var fastOpts = new DesktopInteractionOptions(
            MinCursorGlideDurationMs: 30,
            MaxCursorGlideDurationMs: 60,
            CursorGlideFrameMs: 0,
            ColoringFrameMs: 0);
        var sim = new StubGlideInputSimulator();
        var uia = new StubUiaInteraction();
        var overlay = new StubVisualOverlay();
        var cursorOverlay = new StubCursorOverlay();
        var interaction = new DesktopInteractionService(sim, uia, fastOpts, cursorOverlay: cursorOverlay, visualOverlay: overlay);
        var perms = new DesktopPermissionService(uiPromptHandler: (req, _) =>
            Task.FromResult(new DesktopPermissionDecision(req.RequestId, req.Sequence.SequenceId, true)));
        var executor = new DesktopActionExecutor(interaction, perms, new StubTakeoverMonitor(), inputSimulator: sim, cursorOverlay: cursorOverlay);
        var provider = new DesktopInteractionToolProvider(executor, uia);

        using var colorDoc = JsonDocument.Parse("{\"shape\":\"circle\",\"x\":300,\"y\":200,\"width\":200,\"height\":160,\"color\":\"purple\",\"text\":\"Shaded\"}");
        var res = await provider.InvokeBatchAsync(new[]
        {
            ("color_shape", (JsonElement?)colorDoc.RootElement.Clone())
        }, "color-batch-1");

        Assert.True(res.Success);
        Assert.True(overlay.BrushStrokeCount >= 15);
        Assert.Contains("begin:circle:300,200,200,160:Shaded:purple", overlay.Events);
        Assert.Contains("complete:shape-1", overlay.Events);
        Assert.Contains("coloring:True:purple", cursorOverlay.Events);
        Assert.Contains("coloring:False:", cursorOverlay.Events);

        // 3. Verify mid-coloring physical mouse nudge immediately aborts with USER_TAKEOVER and calls HideImmediate()
        sim.SimulateUserNudgeOnMoveNumber = sim.MoveCount + 6;
        var interrupted = await provider.InvokeBatchAsync(new[]
        {
            ("color_shape", (JsonElement?)colorDoc.RootElement.Clone())
        }, "color-batch-2");

        Assert.False(interrupted.Success);
        Assert.True(AntigravityAcpBackendProvider.IsUserControlOrEmergencyHalt(interrupted));
        Assert.True(cursorOverlay.ImmediateHideCount >= 1);
    }

    [Fact]
    public void SpokenOpenUpCamera_ExtractsCleanAppName()
    {
        var registry = new AppRegistry(new StubCatalogAppService());
        var parser = new CommandParser(registry);
        var intent = parser.Parse("Open up camera");
        Assert.Equal(CommandType.LaunchApp, intent.Type);
        Assert.True(intent.Confidence >= 0.90f);
        Assert.Equal("camera", intent.Target, ignoreCase: true);
        Assert.Equal("camera", AiAssistantService.ExtractSpokenAppQuery("Open up camera"), ignoreCase: true);
    }

    [Fact]
    public void AcpPermissionPopupWindow_FindSafeDenyOptionId_NeverSelectsAllowOption()
    {
        var withDeny = new Orbit.Services.Ai.Acp.Models.AcpPermissionRequest(
            "1", "s1", "tc1", "run_command", default, "Run command",
            new List<Orbit.Services.Ai.Acp.Models.AcpPermissionOption>
            {
                new("allow-once", "Allow once", "allow_once"),
                new("reject-once", "Deny", "reject_once")
            });
        Assert.Equal("reject-once", Orbit.UI.AcpPermissionPopupWindow.FindSafeDenyOptionId(withDeny));

        var allowOnly = new Orbit.Services.Ai.Acp.Models.AcpPermissionRequest(
            "2", "s1", "tc2", "run_command", default, "Run command",
            new List<Orbit.Services.Ai.Acp.Models.AcpPermissionOption>
            {
                new("allow-once", "Allow once", "allow_once")
            });
        Assert.Equal(string.Empty, Orbit.UI.AcpPermissionPopupWindow.FindSafeDenyOptionId(allowOnly));
    }

    [Fact]
    public async Task LaunchApp_UsesLaunchBestActualAppAsync_AndReturnsAppNotFoundWhenMissing()
    {
        var appSvc = new StubBestAppService();
        var sim = new StubGlideInputSimulator();
        var uia = new StubUiaInteraction();
        var svc = new DesktopInteractionService(sim, uia, appService: appSvc);

        var res = await svc.ExecuteActionAsync(new DesktopAction("a1", DesktopActionType.LaunchApp, AppQuery: "nonexistentapp"));

        Assert.True(appSvc.BestAppCalled);
        Assert.False(res.Success);
        Assert.Equal("APP_NOT_FOUND", res.ErrorCode);
        Assert.Contains("doesn't exist", res.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DesktopAppService_DoesNotFuzzyMatchBlenderToCalendar()
    {
        double score = DesktopAppService.ComputeSimilarity("blender", "calendar");
        Assert.True(score < 0.75, $"Expected 'blender' vs 'calendar' similarity ({score:F3}) to stay below launch threshold 0.75.");
    }

    [Fact]
    public void MainWindow_FormatVoiceReplyForMascotToast_ExtractsYesNoFirstSentenceAndStripsMarkdown()
    {
        string raw = "No, **Blender** is not installed on this PC. Checking the installed apps list shows it goes directly from **BleachBit** to **Calculator** and **Calendar**.";
        string toast = Orbit.MainWindow.FormatVoiceReplyForMascotToast(raw);
        Assert.Equal("No, Blender is not installed on this PC.", toast);

        string yesRaw = "**Yes**, Chrome is already open on your desktop.";
        Assert.Equal("Yes, Chrome is already open on your desktop.", Orbit.MainWindow.FormatVoiceReplyForMascotToast(yesRaw));
    }

    private sealed class StubBestAppService : IDesktopAppService
    {
        public bool BestAppCalled { get; private set; }
        public IReadOnlyList<InstalledAppInfo> ListInstalledApps(string? query = null, int limit = 30) => Array.Empty<InstalledAppInfo>();
        public IReadOnlyList<OpenWindowInfo> ListOpenWindows(bool includeMinimized = true, bool excludeSelfProcess = true) => Array.Empty<OpenWindowInfo>();
        public Task<LaunchAppResult> LaunchAppAsync(string appNameOrId, CancellationToken ct = default) =>
            Task.FromResult(new LaunchAppResult(false, appNameOrId, 0, 0, "", false, "should use LaunchBestActualAppAsync"));
        public Task<LaunchAppResult> LaunchBestActualAppAsync(string primaryQuery, string? fallbackQuery = null, CancellationToken ct = default)
        {
            BestAppCalled = true;
            return Task.FromResult(new LaunchAppResult(false, primaryQuery, 0, 0, "", false, $"App '{primaryQuery}' doesn't exist."));
        }
        public FocusWindowResult FocusWindow(long? windowHandle = null, string? titleOrProcessQuery = null) =>
            new(false, 0, "", "", "none");
    }

    [Fact]
    public void AiCursorOverlayService_KeepsWorkingHighlightThroughHide_AndClearsOnStopOrTakeover()
    {
        using var service = new AiCursorOverlayService();
        Assert.False(service.IsWorkingHighlightActive);

        service.SetWorkingHighlight(true);
        Assert.True(service.IsWorkingHighlightActive);

        // Normal per-batch Hide() must not drop the highlight while AI is still working.
        service.Hide();
        Assert.True(service.IsWorkingHighlightActive);

        // Ending the AI working state restores cleanly.
        service.SetWorkingHighlight(false);
        Assert.False(service.IsWorkingHighlightActive);

        // Emergency stop / user takeover (HideImmediate) overrides working highlight immediately.
        service.SetWorkingHighlight(true);
        Assert.True(service.IsWorkingHighlightActive);
        service.HideImmediate();
        Assert.False(service.IsWorkingHighlightActive);
    }

    [Fact]
    public async Task MovePath_MovesCursorSmoothlyInContinuousCircleLoopsWithoutClickingOrDrawing()
    {
        var fastOpts = new DesktopInteractionOptions(
            MinCursorGlideDurationMs: 20,
            MaxCursorGlideDurationMs: 40,
            CursorGlideFrameMs: 0,
            ColoringFrameMs: 0);
        var sim = new StubGlideInputSimulator();
        var uia = new StubUiaInteraction();
        var overlay = new StubVisualOverlay();
        var cursorOverlay = new StubCursorOverlay();
        var interaction = new DesktopInteractionService(sim, uia, fastOpts, cursorOverlay: cursorOverlay, visualOverlay: overlay, isPaintCanvasActive: () => true);
        var perms = new DesktopPermissionService(uiPromptHandler: (req, _) =>
            Task.FromResult(new DesktopPermissionDecision(req.RequestId, req.Sequence.SequenceId, true)));
        var executor = new DesktopActionExecutor(interaction, perms, new StubTakeoverMonitor(), inputSimulator: sim, cursorOverlay: cursorOverlay);
        var provider = new DesktopInteractionToolProvider(executor, uia);

        using var circleDoc = JsonDocument.Parse("{\"preset\":\"circle\",\"x\":410,\"y\":340,\"width\":180,\"height\":320,\"loops\":3}");
        var res = await provider.InvokeBatchAsync(new[] { ("move_path", (JsonElement?)circleDoc.RootElement.Clone()) }, "spin-circle");

        Assert.True(res.Success);
        Assert.True(sim.MoveCount >= 140); // Initial glide + 3 seamless 48-segment loops
        Assert.Equal(0, sim.MouseDownCount); // Never clicks even when MS Paint is foreground!
        Assert.Equal(0, sim.MouseUpCount);
        Assert.Empty(overlay.Events); // Never draws on visual overlay!
        Assert.Equal(0, overlay.AnimatedPathSegmentCount);
        Assert.DoesNotContain(cursorOverlay.Events, e => e.StartsWith("coloring:", StringComparison.Ordinal));

        // Verify mid-path user takeover immediately aborts with USER_TAKEOVER and calls HideImmediate()
        sim.SimulateUserNudgeOnMoveNumber = sim.MoveCount + 12;
        var interrupted = await provider.InvokeBatchAsync(new[] { ("move_path", (JsonElement?)circleDoc.RootElement.Clone()) }, "spin-takeover");
        Assert.False(interrupted.Success);
        Assert.True(AntigravityAcpBackendProvider.IsUserControlOrEmergencyHalt(interrupted));
        Assert.True(cursorOverlay.ImmediateHideCount >= 1);
    }

    private sealed class StubCatalogAppService : IDesktopAppService
    {
        public IReadOnlyList<InstalledAppInfo> ListInstalledApps(string? query = null, int limit = 30) =>
            new[] { new InstalledAppInfo("vlc-media-player", "VLC media player", @"C:\Program Files\VideoLAN\VLC\vlc.exe", "StartMenu") };
        public IReadOnlyList<OpenWindowInfo> ListOpenWindows(bool includeMinimized = true, bool excludeSelfProcess = true) => Array.Empty<OpenWindowInfo>();
        public Task<LaunchAppResult> LaunchAppAsync(string appNameOrId, CancellationToken ct = default) =>
            Task.FromResult(new LaunchAppResult(true, appNameOrId, 1, 1, appNameOrId, false, "ok"));
        public FocusWindowResult FocusWindow(long? windowHandle = null, string? titleOrProcessQuery = null) =>
            new(true, 1, "win", "proc", "ok");
    }

    private sealed class StubGlideInputSimulator : IInputSimulator
    {
        public int LastX { get; private set; } = 10;
        public int LastY { get; private set; } = 10;
        public int MoveCount { get; private set; }
        private int _readsSinceMove;
        public int MouseDownCount { get; private set; }
        public int MouseUpCount { get; private set; }
        public int SimulateUserNudgeOnMoveNumber { get; set; } = -1;
        public VirtualScreenBounds GetVirtualScreenBounds() => new(0, 0, 1920, 1080);
        public (int X, int Y) GetCursorPosition()
        {
            _readsSinceMove++;
            return (SimulateUserNudgeOnMoveNumber > 0 && MoveCount >= SimulateUserNudgeOnMoveNumber && _readsSinceMove >= 2)
                ? (LastX + 200, LastY + 150)
                : (LastX, LastY);
        }
        public bool MoveCursorAbsolute(int x, int y) { LastX = x; LastY = y; MoveCount++; _readsSinceMove = 0; return true; }
        public bool MoveCursorRelative(int dx, int dy) => true;
        public bool MouseButtonDown(DesktopMouseButton button) { MouseDownCount++; return true; }
        public bool MouseButtonUp(DesktopMouseButton button) { MouseUpCount++; return true; }
        public bool MouseScroll(int deltaX, int deltaY) => true;
        public bool KeyDown(ushort vk) => true;
        public bool KeyUp(ushort vk) => true;
        public bool TypeUnicodeChar(char ch) => true;
        public void ReleaseAllHeldInputs() { }
        public IReadOnlyCollection<ushort> GetCurrentlyHeldVirtualKeys() => Array.Empty<ushort>();
        public IReadOnlyCollection<DesktopMouseButton> GetCurrentlyHeldMouseButtons() => Array.Empty<DesktopMouseButton>();
    }

    private sealed class StubCursorOverlay : IAiCursorOverlayService
    {
        public List<string> Events { get; } = new();
        public int ImmediateHideCount { get; private set; }
        public void ShowMove(int physicalX, int physicalY) { }
        public void ShowClick(int physicalX, int physicalY, DesktopMouseButton button) => Events.Add($"click:{physicalX},{physicalY}");
        public void SetColoringMode(bool active, string? color = null) => Events.Add($"coloring:{active}:{color}");
        public void Hide() => Events.Add("hide");
        public void HideImmediate() { ImmediateHideCount++; Events.Add("hideImmediate"); }
    }

    private sealed class StubVisualOverlay : IDesktopVisualOverlayService
    {
        public List<string> Events { get; } = new();
        public int BrushStrokeCount { get; private set; }
        public int AnimatedPathSegmentCount { get; private set; }
        public void ShowLabel(int normX, int normY, string text, string? color = null) =>
            Events.Add($"label:{normX},{normY}:{text}:{color}");
        public void ShowBox(int normX, int normY, int normWidth, int normHeight, string? text = null, string? color = null) =>
            Events.Add($"box:{normX},{normY},{normWidth},{normHeight}:{text}:{color}");
        public void ShowCircle(int normX, int normY, int normWidth, int normHeight, string? text = null, string? color = null) =>
            Events.Add($"circle:{normX},{normY},{normWidth},{normHeight}:{text}:{color}");
        public void ShowLine(int normX1, int normY1, int normX2, int normY2, string? text = null, string? color = null) =>
            Events.Add($"line:{normX1},{normY1},{normX2},{normY2}:{text}:{color}");
        public void ShowArrow(int normX1, int normY1, int normX2, int normY2, string? text = null, string? color = null) =>
            Events.Add($"arrow:{normX1},{normY1}->{normX2},{normY2}:{text}:{color}");
        public string BeginColorableShape(
            string shapeKind,
            int normX,
            int normY,
            int normWidth,
            int normHeight,
            string? text = null,
            string? color = null,
            IReadOnlyList<(int NormX, int NormY)>? polygonPoints = null,
            bool drawOutline = false)
        {
            Events.Add($"begin:{shapeKind}:{normX},{normY},{normWidth},{normHeight}:{text}:{color}");
            return "shape-1";
        }
        public void AddColoringBrushStroke(string shapeId, int fromNormX, int fromNormY, int toNormX, int toNormY, string? color = null)
            => BrushStrokeCount++;
        public void CompleteColorableShape(string shapeId) => Events.Add($"complete:{shapeId}");
        public string BeginAnimatedPath(string? text = null, string? color = null, double thickness = 4.0)
        {
            Events.Add($"beginPath:{text}:{color}");
            return "path-1";
        }
        public void AddAnimatedPathSegment(string pathId, int fromNormX, int fromNormY, int toNormX, int toNormY, string? color = null, double thickness = 4.0)
            => AnimatedPathSegmentCount++;
        public void CompleteAnimatedPath(string pathId, bool withArrowHead = false, int tailNormX = 0, int tailNormY = 0, int tipNormX = 0, int tipNormY = 0)
            => Events.Add($"completePath:arrow={withArrowHead}");
        public void Clear() => Events.Add("clear");
    }

    private sealed class StubUiAutomation : IUiAutomationProvider
    {
        public ActiveWindowInfo? GetActiveWindow(bool excludeSelfProcess) =>
            new(100, "Untitled - Notepad", 1234, "notepad", "Notepad", new DesktopBoundingRect(0, 0, 800, 600), true, true, false);
        public UIElementInfo? GetFocusedElement(bool excludePasswordFields) => null;
        public IReadOnlyList<UIElementInfo> EnumerateElements(long windowHandle, int maxDepth, int maxElements, bool excludePasswordFields, CancellationToken ct, out bool truncated)
        {
            truncated = false;
            return Array.Empty<UIElementInfo>();
        }
    }

    private sealed class StubScreenCapture : IScreenCaptureProvider
    {
        public int CaptureCount { get; private set; }
        public DesktopScreenshot? CapturePrimaryScreen(CancellationToken ct) => null;
        public DesktopScreenshot? CaptureScaledVirtualScreenJpeg(int maxDimension = 1440, int quality = 78, CancellationToken ct = default)
        {
            CaptureCount++;
            return new DesktopScreenshot(1440, 810, "jpeg", new byte[] { 1, 2, 3 }, DateTime.UtcNow);
        }
    }

    private sealed class StubInputSimulator : IInputSimulator
    {
        public int LastMoveX { get; private set; }
        public int LastMoveY { get; private set; }
        public VirtualScreenBounds GetVirtualScreenBounds() => new(0, 0, 1920, 1080);
        public (int X, int Y) GetCursorPosition() => (LastMoveX, LastMoveY);
        public bool MoveCursorAbsolute(int x, int y) { LastMoveX = x; LastMoveY = y; return true; }
        public bool MoveCursorRelative(int dx, int dy) => true;
        public bool MouseButtonDown(DesktopMouseButton button) => true;
        public bool MouseButtonUp(DesktopMouseButton button) => true;
        public bool MouseScroll(int deltaX, int deltaY) => true;
        public bool KeyDown(ushort vk) => true;
        public bool KeyUp(ushort vk) => true;
        public bool TypeUnicodeChar(char ch) => true;
        public void ReleaseAllHeldInputs() { }
        public IReadOnlyCollection<ushort> GetCurrentlyHeldVirtualKeys() => Array.Empty<ushort>();
        public IReadOnlyCollection<DesktopMouseButton> GetCurrentlyHeldMouseButtons() => Array.Empty<DesktopMouseButton>();
    }

    private sealed class StubUiaInteraction : IUiAutomationInteractionProvider
    {
        public DesktopElementTarget? ResolveTarget(long windowHandle, string? automationId, string? name, string? controlType) => null;
        public bool IsTargetValid(DesktopElementTarget target) => true;
        public bool RevalidateTarget(DesktopElementTarget target, out DesktopBoundingRect currentBounds) { currentBounds = target.Bounds; return true; }
        public DesktopActionResult InvokeOrToggle(string actionId, DesktopElementTarget target) => new(actionId, true, "UIA", "ok");
        public DesktopActionResult SelectItem(string actionId, DesktopElementTarget target) => new(actionId, true, "UIA", "ok");
        public DesktopActionResult ExpandOrCollapse(string actionId, DesktopElementTarget target, bool expand) => new(actionId, true, "UIA", "ok");
        public DesktopActionResult SetValue(string actionId, DesktopElementTarget target, string value) => new(actionId, true, "UIA", "ok");
        public DesktopActionResult ScrollElement(string actionId, DesktopElementTarget target, int deltaX, int deltaY) => new(actionId, true, "UIA", "ok");
        public DesktopActionResult FocusElement(string actionId, DesktopElementTarget target) => new(actionId, true, "UIA", "ok");
        public bool IsFocusedElementSensitive() => false;
    }

    private sealed class StubAppService : IDesktopAppService
    {
        public string? LastLaunchedApp { get; private set; }
        public IReadOnlyList<InstalledAppInfo> ListInstalledApps(string? query = null, int limit = 30) => Array.Empty<InstalledAppInfo>();
        public IReadOnlyList<OpenWindowInfo> ListOpenWindows(bool includeMinimized = true, bool excludeSelfProcess = true) => Array.Empty<OpenWindowInfo>();
        public Task<LaunchAppResult> LaunchAppAsync(string appNameOrId, CancellationToken cancellationToken = default)
        {
            LastLaunchedApp = appNameOrId;
            return Task.FromResult(new LaunchAppResult(true, appNameOrId, 1234, 100, "Untitled - Notepad", false, "Launched"));
        }
        public FocusWindowResult FocusWindow(long? windowHandle = null, string? titleOrProcessQuery = null) =>
            new(true, 100, "Untitled - Notepad", "notepad", "Focused");
    }

    private sealed class StubTakeoverMonitor : IUserTakeoverMonitor
    {
        public event Action<UserTakeoverEvent>? TakeoverDetected { add { } remove { } }
        public bool IsMonitoring => false;
        public void StartMonitoring(Func<IReadOnlyCollection<ushort>>? heldKeysProvider = null, Func<IReadOnlyCollection<DesktopMouseButton>>? heldButtonsProvider = null) { }
        public void StopMonitoring() { }
        public void RecordInjectedCursorTarget(int x, int y) { }
        public void RecordInjectedInputActivity() { }
        public void Dispose() { }
    }

    private sealed class OriginCapturingAiService : IAiAssistantService
    {
        public string? LastOrigin { get; private set; }
        public bool IsGenerating => false;
        public IAiBackendRegistry? BackendRegistry => null;
        public IAiBackendProvider ActiveBackend => null!;
        public Orbit.Services.Ai.Persistence.IAiConversationRepository? ConversationRepository => null;
        public string? CurrentConversationId { get; set; } = "c1";
        public void SetActiveConversation(string? conversationId) => CurrentConversationId = conversationId;
        public CommandIntent? PendingClarification => null;
        public event Action? GenerationStarted { add { } remove { } }
        public event Action<string>? TokenReceived { add { } remove { } }
        public event Action<string>? GenerationCompleted { add { } remove { } }
        public event Action<string>? GenerationFailed { add { } remove { } }
        public event Action<CommandIntent>? ClarificationRequested { add { } remove { } }
        public event Action? ClarificationDismissed { add { } remove { } }
        public event Action<IAiBackendProvider>? ActiveBackendChanged { add { } remove { } }
        public event Action<AiToolActivity>? ToolActivityUpdated { add { } remove { } }
        public event Action<string>? WorkingStateChanged { add { } remove { } }
        public event Func<Orbit.Services.Ai.Acp.Models.AcpPermissionRequest, Task<string>>? PermissionRequested { add { } remove { } }
        public Task<CommandResult?> ConfirmClarificationAsync() => Task.FromResult<CommandResult?>(null);
        public void RejectClarification() { }
        public Task<string> ProcessVoiceTranscriptionAsync(string transcription, CancellationToken ct = default) => Task.FromResult("ok");
        public Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, CancellationToken ct = default) => Task.FromResult("ok");
        public Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, string? conversationId, CancellationToken ct = default) => Task.FromResult("ok");
        public Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, string? conversationId, string origin, CancellationToken ct = default)
        {
            LastOrigin = origin;
            return Task.FromResult("ok");
        }
        public void CancelActiveGeneration() { }
        public void ResetConversation() { }
        public void Dispose() { }
    }
}
