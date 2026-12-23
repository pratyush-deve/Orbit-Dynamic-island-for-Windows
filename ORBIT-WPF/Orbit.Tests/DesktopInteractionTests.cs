using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.DesktopAwareness;
using Orbit.Services.DesktopInteraction;
using Xunit;

namespace Orbit.Tests;

public sealed class DesktopInteractionTests
{
    private sealed class FakeInputSimulator : IInputSimulator
    {
        public VirtualScreenBounds Bounds { get; set; } = new(-1920, 0, 3840, 1080);
        public (int X, int Y) Cursor { get; set; } = (500, 500);
        public List<string> Events { get; } = new();
        public HashSet<ushort> HeldKeys { get; } = new();
        public HashSet<DesktopMouseButton> HeldButtons { get; } = new();
        public bool FailNextKeyDown { get; set; }
        public int ReleaseCount { get; private set; }

        public VirtualScreenBounds GetVirtualScreenBounds() => Bounds;
        public (int X, int Y) GetCursorPosition() => Cursor;

        public bool MoveCursorAbsolute(int x, int y)
        {
            Cursor = (x, y);
            Events.Add($"move:{x},{y}");
            return true;
        }

        public bool MoveCursorRelative(int dx, int dy)
        {
            Cursor = (Cursor.X + dx, Cursor.Y + dy);
            Events.Add($"moverel:{dx},{dy}");
            return true;
        }

        public bool MouseButtonDown(DesktopMouseButton button)
        {
            HeldButtons.Add(button);
            Events.Add($"mdown:{button}");
            return true;
        }

        public bool MouseButtonUp(DesktopMouseButton button)
        {
            HeldButtons.Remove(button);
            Events.Add($"mup:{button}");
            return true;
        }

        public bool MouseScroll(int deltaX, int deltaY)
        {
            Events.Add($"scroll:{deltaX},{deltaY}");
            return true;
        }

        public bool KeyDown(ushort virtualKey)
        {
            if (FailNextKeyDown) return false;
            HeldKeys.Add(virtualKey);
            Events.Add($"kdown:{virtualKey}");
            return true;
        }

        public bool KeyUp(ushort virtualKey)
        {
            HeldKeys.Remove(virtualKey);
            Events.Add($"kup:{virtualKey}");
            return true;
        }

        public bool TypeUnicodeChar(char ch)
        {
            Events.Add($"char:{ch}");
            return true;
        }

        public void ReleaseAllHeldInputs()
        {
            ReleaseCount++;
            HeldKeys.Clear();
            HeldButtons.Clear();
            Events.Add("releaseAll");
        }

        public IReadOnlyCollection<ushort> GetCurrentlyHeldVirtualKeys() => new List<ushort>(HeldKeys);
        public IReadOnlyCollection<DesktopMouseButton> GetCurrentlyHeldMouseButtons() => new List<DesktopMouseButton>(HeldButtons);
    }

    private sealed class FakeUiaInteractionProvider : IUiAutomationInteractionProvider
    {
        public bool TargetValid { get; set; } = true;
        public bool FocusedSensitive { get; set; }
        public DesktopActionResult? NextInvokeResult { get; set; }
        public DesktopActionResult? NextSetValueResult { get; set; }
        public DesktopElementTarget? TargetToResolve { get; set; }

        public DesktopElementTarget? ResolveTarget(long windowHandle, string? automationId, string? name, string? controlType)
            => TargetToResolve;

        public bool IsTargetValid(DesktopElementTarget target) => TargetValid && !target.IsExpired(DateTime.UtcNow);
        public bool IsFocusedElementSensitive() => FocusedSensitive;

        public DesktopActionResult InvokeOrToggle(string actionId, DesktopElementTarget target)
            => NextInvokeResult ?? new DesktopActionResult(actionId, true, "UIA", "Invoked");

        public DesktopActionResult SelectItem(string actionId, DesktopElementTarget target)
            => new(actionId, true, "UIA", "Selected");

        public DesktopActionResult ExpandOrCollapse(string actionId, DesktopElementTarget target, bool expand)
            => new(actionId, true, "UIA", expand ? "Expanded" : "Collapsed");

        public DesktopActionResult SetValue(string actionId, DesktopElementTarget target, string value)
            => NextSetValueResult ?? new DesktopActionResult(actionId, true, "UIA", "SetValue");

        public DesktopActionResult ScrollElement(string actionId, DesktopElementTarget target, int deltaX, int deltaY)
            => new(actionId, true, "UIA", "Scrolled");

        public DesktopActionResult FocusElement(string actionId, DesktopElementTarget target)
            => new(actionId, true, "UIA+Focus", "Focused");
    }

    private sealed class FakeTakeoverMonitor : IUserTakeoverMonitor
    {
        public event Action<UserTakeoverEvent>? TakeoverDetected;
        public bool IsMonitoring { get; private set; }
        public void StartMonitoring(Func<IReadOnlyCollection<ushort>>? heldKeysProvider = null, Func<IReadOnlyCollection<DesktopMouseButton>>? heldButtonsProvider = null)
            => IsMonitoring = true;
        public void StopMonitoring() => IsMonitoring = false;
        public void RecordInjectedCursorTarget(int x, int y) { }
        public void RecordInjectedInputActivity() { }
        public void SimulateTakeover(string reason = "User moved mouse") => TakeoverDetected?.Invoke(new UserTakeoverEvent(reason, DateTime.UtcNow));
        public void Dispose() { }
    }

    private static DesktopElementTarget SampleTarget(bool expired = false) => new(
        TargetId: "t1",
        WindowHandle: 0x100,
        AutomationId: "btnOk",
        Name: "OK",
        ControlType: "ControlType.Button",
        ClassName: "Button",
        Bounds: new DesktopBoundingRect(100, 100, 80, 30),
        CapturedAtUtc: expired ? DateTime.UtcNow.AddMinutes(-5) : DateTime.UtcNow);

    [Fact]
    public async Task MouseController_ValidatesMultiMonitorBoundsAndClicks()
    {
        var sim = new FakeInputSimulator();
        var mouse = new MouseController(sim);

        // Multi-monitor negative X is valid inside virtual bounds (-1920..1920)
        var okNeg = await mouse.ClickAsync("a1", -500, 300, DesktopMouseButton.Left, 2, CancellationToken.None);
        Assert.True(okNeg.Success);
        Assert.Contains("move:-500,300", sim.Events);

        var outBounds = await mouse.MoveAbsoluteAsync("a2", 5000, 5000, CancellationToken.None);
        Assert.False(outBounds.Success);
        Assert.Equal("OUT_OF_BOUNDS", outBounds.ErrorCode);
    }

    [Fact]
    public async Task KeyboardController_ValidatesKeysAndCleansUpHeldModifiersOnFailure()
    {
        var sim = new FakeInputSimulator();
        var kb = new KeyboardController(sim, new DesktopInteractionOptions(TypingDelayMs: 0));

        var badKey = await kb.ExecuteShortcutAsync("k1", new[] { "ctrl", "unknown_scan_key" }, CancellationToken.None);
        Assert.False(badKey.Success);
        Assert.Equal("UNSUPPORTED_KEY", badKey.ErrorCode);

        var okShortcut = await kb.ExecuteShortcutAsync("k2", new[] { "ctrl", "s" }, CancellationToken.None);
        Assert.True(okShortcut.Success);
        Assert.Empty(sim.HeldKeys);

        var tooLong = await kb.TypeTextAsync("k3", new string('x', 2000), CancellationToken.None);
        Assert.False(tooLong.Success);
        Assert.Equal("TEXT_TOO_LONG", tooLong.ErrorCode);
    }

    [Fact]
    public async Task DesktopInteractionService_PrefersUiaAndBlocksPasswordFields()
    {
        var sim = new FakeInputSimulator();
        var uia = new FakeUiaInteractionProvider();
        var svc = new DesktopInteractionService(sim, uia, new DesktopInteractionOptions(TypingDelayMs: 0));

        // 1. ClickElement uses UIA Invoke first (no coordinate click)
        var clickRes = await svc.ExecuteActionAsync(new DesktopAction("c1", DesktopActionType.ClickElement, Target: SampleTarget()));
        Assert.True(clickRes.Success);
        Assert.Equal("UIA", clickRes.UsedStrategy);
        Assert.Empty(sim.Events);

        // 2. Falls back to coordinates if pattern unsupported and target valid
        uia.NextInvokeResult = new DesktopActionResult("c2", false, "UIA", "Unsupported", "UNSUPPORTED_PATTERN");
        var fallbackRes = await svc.ExecuteActionAsync(new DesktopAction("c2", DesktopActionType.ClickElement, Target: SampleTarget()));
        Assert.True(fallbackRes.Success);
        Assert.Equal("CoordinateFallback", fallbackRes.UsedStrategy);

        // 3. Blocks typing into password fields
        uia.FocusedSensitive = true;
        var pwdRes = await svc.ExecuteActionAsync(new DesktopAction("t1", DesktopActionType.TypeText, Text: "secret"));
        Assert.False(pwdRes.Success);
        Assert.Equal("PROTECTED_FIELD", pwdRes.ErrorCode);
    }

    [Fact]
    public void RiskClassifier_ClassifiesLowModerateAndHighRiskCorrectly()
    {
        var lowSeq = new DesktopActionSequence("s1", new[] { new DesktopAction("1", DesktopActionType.Scroll, ScrollDeltaY: -240) }, "Scroll down");
        Assert.Equal(DesktopActionRiskLevel.Low, DesktopRiskClassifier.Classify(lowSeq));

        var modSeq = new DesktopActionSequence("s2", new[] { new DesktopAction("1", DesktopActionType.ClickElement, Target: SampleTarget()) }, "Click OK");
        Assert.Equal(DesktopActionRiskLevel.Moderate, DesktopRiskClassifier.Classify(modSeq));

        var highSeq = new DesktopActionSequence("s3", new[] { new DesktopAction("1", DesktopActionType.ClickElement, Target: SampleTarget()) }, "Delete all files");
        Assert.Equal(DesktopActionRiskLevel.High, DesktopRiskClassifier.Classify(highSeq));
    }

    [Fact]
    public async Task ActionExecutor_EnforcesApprovalRejectionExpiryAndScopeMismatch()
    {
        var sim = new FakeInputSimulator();
        var uia = new FakeUiaInteractionProvider();
        var svc = new DesktopInteractionService(sim, uia, new DesktopInteractionOptions(TypingDelayMs: 0));
        var takeover = new FakeTakeoverMonitor();

        // 1. Rejected by user -> no execution (High-risk action requires approval)
        var rejectPerm = new DesktopPermissionService(uiPromptHandler: (req, _) =>
            Task.FromResult(new DesktopPermissionDecision(req.RequestId, req.Sequence.SequenceId, Approved: false, Reason: "Denied")));
        var execReject = new DesktopActionExecutor(svc, rejectPerm, takeover, inputSimulator: sim);
        var resReject = await execReject.ExecuteSequenceAsync(new DesktopActionSequence("seq1", new[]
        {
            new DesktopAction("a1", DesktopActionType.ClickCoordinates, X: 100, Y: 100)
        }, "Delete all files"));
        Assert.False(resReject.Success);
        Assert.Equal(DesktopExecutionStatus.Rejected, resReject.FinalStatus);
        Assert.Empty(sim.Events);

        // 2. Scope mismatch -> rejected (High-risk action)
        var mismatchPerm = new DesktopPermissionService(uiPromptHandler: (req, _) =>
            Task.FromResult(new DesktopPermissionDecision(req.RequestId, "wrong-sequence-id", Approved: true)));
        var execMismatch = new DesktopActionExecutor(svc, mismatchPerm, takeover, inputSimulator: sim);
        var resMismatch = await execMismatch.ExecuteSequenceAsync(new DesktopActionSequence("seq2", new[]
        {
            new DesktopAction("a1", DesktopActionType.ClickCoordinates, X: 100, Y: 100)
        }, "Delete user data"));
        Assert.False(resMismatch.Success);
        Assert.Empty(sim.Events);

        // 3. Routine Moderate action executes autonomously without approval prompt
        bool promptCalled = false;
        var autoPerm = new DesktopPermissionService(uiPromptHandler: (req, _) =>
        {
            promptCalled = true;
            return Task.FromResult(new DesktopPermissionDecision(req.RequestId, req.Sequence.SequenceId, Approved: true));
        });
        var execAuto = new DesktopActionExecutor(svc, autoPerm, takeover, inputSimulator: sim);
        var resAuto = await execAuto.ExecuteSequenceAsync(new DesktopActionSequence("seq3", new[]
        {
            new DesktopAction("a1", DesktopActionType.ClickCoordinates, X: 100, Y: 100)
        }, "Click search box"));
        Assert.True(resAuto.Success);
        Assert.False(promptCalled);
    }

    [Fact]
    public async Task ActionExecutor_StopsOnTakeoverAndEmergencyStopReleasesInputs()
    {
        var sim = new FakeInputSimulator();
        var uia = new FakeUiaInteractionProvider();
        var svc = new DesktopInteractionService(sim, uia, new DesktopInteractionOptions(TypingDelayMs: 30));
        var takeover = new FakeTakeoverMonitor();
        var approvePerm = new DesktopPermissionService(uiPromptHandler: (req, _) =>
            Task.FromResult(new DesktopPermissionDecision(req.RequestId, req.Sequence.SequenceId, Approved: true)));

        var executor = new DesktopActionExecutor(svc, approvePerm, takeover, inputSimulator: sim);

        // Trigger emergency stop -> blocks execution
        executor.TriggerEmergencyStop();
        Assert.True(executor.IsEmergencyStopped);
        var blocked = await executor.ExecuteSequenceAsync(new DesktopActionSequence("s1", new[]
        {
            new DesktopAction("a1", DesktopActionType.MoveMouse, X: 50, Y: 50)
        }, "Move"));
        Assert.False(blocked.Success);
        Assert.Equal(DesktopExecutionStatus.EmergencyStopped, blocked.FinalStatus);

        executor.ResetEmergencyStop();
        Assert.False(executor.IsEmergencyStopped);

        // Simulate user takeover mid-typing
        var seq = new DesktopActionSequence("s2", new[]
        {
            new DesktopAction("a1", DesktopActionType.TypeText, Text: "Hello world from Orbit")
        }, "Type note");

        var runTask = executor.ExecuteSequenceAsync(seq);
        await Task.Delay(50);
        takeover.SimulateTakeover("Physical mouse moved");
        var res = await runTask;

        Assert.False(res.Success);
        Assert.Equal(DesktopExecutionStatus.InterruptedByUser, res.FinalStatus);
        Assert.True(sim.ReleaseCount >= 1);
    }

    [Fact]
    public void UserTakeoverMonitor_FiltersInjectedInputAndDetectsPhysicalInput()
    {
        using var monitor = new UserTakeoverMonitor();
        monitor.RecordInjectedCursorTarget(500, 500);
        long now = Environment.TickCount64;

        // Within injected grace window (250ms): no takeover
        Assert.Null(monitor.EvaluateSample((500, 500), null, now + 20));
        Assert.Null(monitor.EvaluateSample((600, 600), "Key 0x41", now + 20));

        // Outside grace window: small bumps (<=180px) and a single stray jump are ignored;
        // proper keyboard interruption or 2 consecutive large mouse moves (>180px) trigger takeover
        Assert.NotNull(monitor.EvaluateSample((500, 500), "Key 0x41", now + 400));
        Assert.Null(monitor.EvaluateSample((550, 500), null, now + 400));
        Assert.Null(monitor.EvaluateSample((642, 500), null, now + 400));
        Assert.Null(monitor.EvaluateSample((720, 500), null, now + 400));
        Assert.NotNull(monitor.EvaluateSample((720, 500), null, now + 430));
    }

    [Fact]
    public async Task InteractionToolProvider_ValidatesAllowlistAndDispatchesThroughExecutor()
    {
        var sim = new FakeInputSimulator();
        var uia = new FakeUiaInteractionProvider { TargetToResolve = SampleTarget() };
        var svc = new DesktopInteractionService(sim, uia, new DesktopInteractionOptions(TypingDelayMs: 0));
        var takeover = new FakeTakeoverMonitor();
        var approvePerm = new DesktopPermissionService(uiPromptHandler: (req, _) =>
            Task.FromResult(new DesktopPermissionDecision(req.RequestId, req.Sequence.SequenceId, Approved: true)));
        var executor = new DesktopActionExecutor(svc, approvePerm, takeover, inputSimulator: sim);
        var toolProvider = new DesktopInteractionToolProvider(executor, uia);

        Assert.Equal(28, toolProvider.GetToolDefinitions().Count);
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolMovePath));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolDoubleClick));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolRightClick));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolDrag));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolWait));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolLabel));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolBox));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolCircle));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolLine));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolArrow));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolColorShape));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolDrawPath));
        Assert.True(toolProvider.IsAllowedTool(DesktopInteractionToolProvider.ToolClearOverlay));
        Assert.False(toolProvider.IsAllowedTool("send_input_raw"));

        var bad = await toolProvider.InvokeAsync("send_input_raw");
        Assert.False(bad.Success);

        using var doc = JsonDocument.Parse("{\"x\":200,\"y\":250,\"reason\":\"Click search\"}");
        var ok = await toolProvider.InvokeAsync(DesktopInteractionToolProvider.ToolClickCoordinates, doc.RootElement);
        Assert.True(ok.Success);
        Assert.Contains("move:200,250", sim.Events);

        var status = await toolProvider.InvokeAsync(DesktopInteractionToolProvider.ToolGetExecutionStatus);
        Assert.True(status.Success);
    }

    [Fact]
    public void DesktopAppService_DiscoversBuiltInAppsAndOpenWindows()
    {
        var appSvc = new DesktopAppService();
        var apps = appSvc.ListInstalledApps("notepad", 10);
        Assert.Contains(apps, a => a.Name.Equals("Notepad", StringComparison.OrdinalIgnoreCase));

        var windows = appSvc.ListOpenWindows();
        Assert.NotNull(windows);
    }
}
