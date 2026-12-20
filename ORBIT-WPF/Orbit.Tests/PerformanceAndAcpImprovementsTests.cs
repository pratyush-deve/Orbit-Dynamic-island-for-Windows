using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Persistence;
using Orbit.Services.Ai.Providers;
using Orbit.Services.Commands;
using Orbit.Services.DesktopAwareness;
using Orbit.Services.DesktopInteraction;
using Xunit;

namespace Orbit.Tests;

public sealed class PerformanceAndAcpImprovementsTests
{
    #region Fakes

    private sealed class FakeUiaProvider : IUiAutomationProvider
    {
        public ActiveWindowInfo? ActiveWindowToReturn { get; set; }
        public UIElementInfo? FocusedElementToReturn { get; set; }
        public IReadOnlyList<UIElementInfo> ElementsToReturn { get; set; } = Array.Empty<UIElementInfo>();
        public Exception? ExceptionToThrow { get; set; }

        public ActiveWindowInfo? GetActiveWindow(bool excludeSelfProcess)
        {
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return ActiveWindowToReturn;
        }

        public UIElementInfo? GetFocusedElement(bool excludePasswordFields)
        {
            if (ExceptionToThrow != null) throw ExceptionToThrow;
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
            truncated = false;
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return ElementsToReturn;
        }
    }

    private sealed class FakeScreenCapture : IScreenCaptureProvider
    {
        public DesktopScreenshot? ScreenshotToReturn { get; set; }
        public Exception? ExceptionToThrow { get; set; }

        public DesktopScreenshot? CapturePrimaryScreen(CancellationToken cancellationToken)
        {
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return ScreenshotToReturn;
        }

        public DesktopScreenshot? CaptureScaledVirtualScreenJpeg(int maxDimension, int jpegQuality, CancellationToken cancellationToken)
        {
            if (ExceptionToThrow != null) throw ExceptionToThrow;
            return ScreenshotToReturn;
        }
    }

    private sealed class FakeExecutor : IDesktopActionExecutor
    {
        public event Action<DesktopExecutionStatusUpdate>? StatusChanged;
        public DesktopExecutionStatus CurrentStatus => DesktopExecutionStatus.Idle;
        public string CurrentActivityText => string.Empty;
        public bool IsEmergencyStopped => false;
        public DesktopActionSequence? LastSequence { get; private set; }

        public Task<DesktopExecutionResult> ExecuteSequenceAsync(DesktopActionSequence sequence, CancellationToken cancellationToken = default)
        {
            LastSequence = sequence;
            StatusChanged?.Invoke(new DesktopExecutionStatusUpdate(sequence.SequenceId, DesktopExecutionStatus.Completed, "Done"));
            var results = sequence.Actions
                .Select(a => new DesktopActionResult(a.ActionId, true, "Fake", "ok"))
                .ToList();
            return Task.FromResult(new DesktopExecutionResult(sequence.SequenceId, true, DesktopExecutionStatus.Completed, results, "ok"));
        }

        public void CancelCurrentExecution() { }
        public void TriggerEmergencyStop() { }
        public void ResetEmergencyStop() { }
        public void Dispose() { }
    }

    private sealed class FakeInteractionService : IDesktopInteractionService
    {
        public List<DesktopActionType> ExecutedActions { get; } = new();
        public List<long> RestoredWindowHandles { get; } = new();
        public bool RestoreResult { get; set; } = true;

        public Task<DesktopActionResult> ExecuteActionAsync(DesktopAction action, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add(action.Type);
            return Task.FromResult(new DesktopActionResult(action.ActionId, true, "Fake", $"Executed {action.Type}"));
        }

        public void ReleaseAllInputs() { }

        public bool RestoreWindowFocus(long windowHandle)
        {
            RestoredWindowHandles.Add(windowHandle);
            return RestoreResult;
        }
    }

    private sealed class FakePermissionService : IDesktopPermissionService
    {
        public bool RequireApproval { get; set; }
        public bool Approve { get; set; } = true;
        public int ApprovalRequests { get; private set; }

        public DesktopActionRiskLevel ClassifyRisk(DesktopActionSequence sequence, string? targetWindowTitle = null) =>
            RequireApproval ? DesktopActionRiskLevel.High : DesktopActionRiskLevel.Low;

        public bool RequiresApproval(DesktopActionSequence sequence, DesktopActionRiskLevel riskLevel) =>
            RequireApproval;

        public Task<DesktopPermissionDecision> RequestApprovalAsync(
            DesktopActionSequence sequence,
            DesktopActionRiskLevel riskLevel,
            string targetWindowTitle,
            CancellationToken cancellationToken = default)
        {
            ApprovalRequests++;
            return Task.FromResult(new DesktopPermissionDecision("req-1", sequence.SequenceId, Approve));
        }
    }

    private sealed class FakeTakeoverMonitor : IUserTakeoverMonitor
    {
        public event Action<UserTakeoverEvent>? TakeoverDetected;
        public bool IsMonitoring => false;

        public bool IsUserCurrentlyInControl(out string? reason)
        {
            reason = null;
            return false;
        }

        public void StartMonitoring(Func<IReadOnlyCollection<ushort>>? heldKeysProvider = null, Func<IReadOnlyCollection<DesktopMouseButton>>? heldButtonsProvider = null)
        {
            _ = TakeoverDetected;
        }

        public void RecordInjectedCursorTarget(int physicalX, int physicalY) { }
        public void RecordInjectedInputActivity() { }
        public void StopMonitoring() { }
        public void Dispose() { }
    }

    private sealed class FakeAwarenessService : IDesktopAwarenessService
    {
        public ActiveWindowInfo? ActiveWindowToReturn { get; set; }
        public Queue<ActiveWindowInfo?> ActiveWindowSequence { get; } = new();

        public Task<ActiveWindowInfo?> GetActiveWindowAsync(CancellationToken cancellationToken = default)
        {
            if (ActiveWindowSequence.Count > 0)
                return Task.FromResult(ActiveWindowSequence.Dequeue());
            return Task.FromResult(ActiveWindowToReturn);
        }

        public Task<UIElementInfo?> GetFocusedElementAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<UIElementInfo?>(null);

        public Task<DesktopSnapshot> CaptureSnapshotAsync(DesktopAwarenessOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<DesktopScreenshot?> CaptureScreenshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DesktopScreenshot?>(null);

        public Task<DesktopObservation> CaptureObservationAsync(bool allowCachedFrame = true, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<UIElementInfo>> EnumerateActiveWindowElementsAsync(DesktopAwarenessOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UIElementInfo>>(Array.Empty<UIElementInfo>());
    }

    private sealed class FakeBackendProvider : IAiBackendProvider
    {
        public event Action<AiBackendStatus>? StatusChanged;
        public AiBackendInfo Info { get; }
        public int StreamCallCount { get; private set; }
        public string ResponseText { get; set; } = "ACP reply";

        public FakeBackendProvider(string backendId)
        {
            Info = new AiBackendInfo(backendId, backendId, "Fake", true, false);
        }

        public AiBackendStatus GetStatus()
        {
            _ = StatusChanged;
            return new AiBackendStatus(AiBackendState.Ready, true, "Ready");
        }

        public Task<AiBackendStatus> CheckHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(GetStatus());

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<AiResponseChunk> StreamChatAsync(
            IEnumerable<AiChatMessage> messages,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamCallCount++;
            await Task.Yield();
            yield return new AiResponseChunk(ResponseText, AiChunkKind.Text);
        }

        public void CancelActiveGeneration() { }
        public void Dispose() { }
    }

    private sealed class FakeCommandParser : ICommandParser
    {
        private readonly CommandIntent _intent;
        public FakeCommandParser(CommandIntent intent) => _intent = intent;
        public CommandIntent Parse(string rawText) => _intent;
    }

    private sealed class FakeCommandExecutor : IVoiceCommandExecutor
    {
        public List<CommandIntent> Executed { get; } = new();

        public Task<CommandResult> ExecuteAsync(CommandIntent intent, CancellationToken cancellationToken = default)
        {
            Executed.Add(intent);
            return Task.FromResult(new CommandResult(true, $"Executed {intent.Type}", intent));
        }
    }

    private sealed class FakeDesktopAppService : IDesktopAppService
    {
        public int LaunchBestActualAppCalls { get; private set; }
        public IReadOnlyList<InstalledAppInfo> ListInstalledApps(string? query = null, int limit = 50) => Array.Empty<InstalledAppInfo>();
        public IReadOnlyList<OpenWindowInfo> ListOpenWindows(bool includeMinimized = true, bool excludeSelfProcess = true) => Array.Empty<OpenWindowInfo>();
        public Task<LaunchAppResult> LaunchAppAsync(string appNameOrId, CancellationToken cancellationToken = default)
        {
            LaunchBestActualAppCalls++;
            return Task.FromResult(new LaunchAppResult(true, appNameOrId, 1, 1, appNameOrId, false, "Launched"));
        }
        public FocusWindowResult FocusWindow(long? windowHandle = null, string? titleOrProcessQuery = null) =>
            new(true, windowHandle ?? 1, "Win", "app", "Focused");
    }

    #endregion

    // 1. 21-50-step batches accepted; 51 rejected (matching OrbitToolCallParser.MaxStepsPerBatch)
    [Theory]
    [InlineData(21, true)]
    [InlineData(50, true)]
    [InlineData(51, false)]
    public async Task InvokeBatchAsync_EnforcesParserMaxStepsPerBatch(int stepCount, bool expectSuccess)
    {
        var executor = new FakeExecutor();
        var provider = new DesktopInteractionToolProvider(executor, new FakeUiAutomationInteractionProvider());
        var args = JsonDocument.Parse("{\"ms\":10}").RootElement;
        var steps = Enumerable.Repeat(("wait", (JsonElement?)args), stepCount).ToList();

        var result = await provider.InvokeBatchAsync(steps, "req-batch");

        Assert.Equal(expectSuccess, result.Success);
        if (expectSuccess)
        {
            Assert.NotNull(executor.LastSequence);
            Assert.Equal(stepCount, executor.LastSequence!.Actions.Count);
        }
        else
        {
            Assert.Contains(OrbitToolCallParser.MaxStepsPerBatch.ToString(), result.ErrorMessage);
        }
    }

    private sealed class FakeUiAutomationInteractionProvider : IUiAutomationInteractionProvider
    {
        public DesktopElementTarget? ResolveTarget(long windowHandle, string? automationId, string? name, string? controlType) => null;
        public bool IsTargetValid(DesktopElementTarget target) => false;
        public DesktopActionResult InvokeOrToggle(string actionId, DesktopElementTarget target) => new(actionId, false, "UIA", "nope");
        public DesktopActionResult SelectItem(string actionId, DesktopElementTarget target) => new(actionId, false, "UIA", "nope");
        public DesktopActionResult ExpandOrCollapse(string actionId, DesktopElementTarget target, bool expand) => new(actionId, false, "UIA", "nope");
        public DesktopActionResult SetValue(string actionId, DesktopElementTarget target, string text) => new(actionId, false, "UIA", "nope");
        public DesktopActionResult ScrollElement(string actionId, DesktopElementTarget target, int deltaX, int deltaY) => new(actionId, false, "UIA", "nope");
        public DesktopActionResult FocusElement(string actionId, DesktopElementTarget target) => new(actionId, false, "UIA", "nope");
        public bool IsFocusedElementSensitive() => false;
    }

    // 2. UIA failure does NOT discard successfully captured screenshot
    [Fact]
    public async Task CaptureObservationAsync_UiaFailure_PreservesScreenshot()
    {
        var uia = new FakeUiaProvider { ExceptionToThrow = new TimeoutException("UIA timed out") };
        var shot = new DesktopScreenshot(1280, 720, "jpeg", new byte[] { 10, 20, 30 }, DateTime.UtcNow);
        var cap = new FakeScreenCapture { ScreenshotToReturn = shot };
        var svc = new DesktopAwarenessService(uia, cap);

        var obs = await svc.CaptureObservationAsync(allowCachedFrame: false);

        Assert.NotNull(obs.Screenshot);
        Assert.Equal(shot.ImageBytes, obs.Screenshot!.ImageBytes);
        Assert.Null(obs.ActiveWindow);
        Assert.Empty(obs.UiAutomationHints);
    }

    // 3. Screenshot failure does NOT discard successful UIA observation
    [Fact]
    public async Task CaptureObservationAsync_ScreenshotFailure_PreservesUiaObservation()
    {
        var win = new ActiveWindowInfo(0x111, "Chrome", 100, "chrome", "Chrome_WidgetWin_1",
            new DesktopBoundingRect(0, 0, 1920, 1080), true, true, false, false);
        var el = new UIElementInfo("Search", "s1", "ControlType.Edit", "Edit",
            new DesktopBoundingRect(100, 100, 200, 40), true, false, Array.Empty<string>(), 1);
        var uia = new FakeUiaProvider
        {
            ActiveWindowToReturn = win,
            ElementsToReturn = new[] { el }
        };
        var cap = new FakeScreenCapture { ExceptionToThrow = new InvalidOperationException("GDI failed") };
        var svc = new DesktopAwarenessService(uia, cap);

        var obs = await svc.CaptureObservationAsync(allowCachedFrame: false);

        Assert.Null(obs.Screenshot);
        Assert.NotNull(obs.ActiveWindow);
        Assert.Equal("Chrome", obs.ActiveWindow!.Title);
        Assert.Single(obs.UiAutomationHints);
        Assert.Equal("Search", obs.UiAutomationHints[0].Name);
    }

    // 4. Local deterministic handlers execute under ACP; compound screenshot goes through ACP
    [Theory]
    [InlineData(CommandType.ActivateWorkspace, "activate my workspace")]
    [InlineData(CommandType.SystemMetrics, "check cpu usage")]
    [InlineData(CommandType.TakeNote, "take a note hello")]
    [InlineData(CommandType.FileSearch, "find file report.pdf")]
    [InlineData(CommandType.WebsiteSearch, "search youtube for lofi")]
    [InlineData(CommandType.WebSearch, "google dotnet 10")]
    [InlineData(CommandType.Screenshot, "take a screenshot")]
    public async Task AiAssistantService_SafeLocalIntents_ExecuteLocallyUnderAntigravity(CommandType type, string prompt)
    {
        var acp = new FakeBackendProvider(AntigravityAcpBackendProvider.ProviderId);
        var registry = new AiBackendRegistry();
        registry.RegisterProvider(acp);

        var parser = new FakeCommandParser(new CommandIntent(type, prompt, 0.90f, Target: "test"));
        var executor = new FakeCommandExecutor();
        using var svc = new AiAssistantService(registry, new AppRegistry(), parser, executor);

        string result = await svc.ProcessVoiceTranscriptionAsync(prompt, preferredBackendId: AntigravityAcpBackendProvider.ProviderId);

        Assert.Single(executor.Executed);
        Assert.Equal(type, executor.Executed[0].Type);
        Assert.Equal(0, acp.StreamCallCount);
        Assert.Contains(type.ToString(), result);
    }

    [Fact]
    public async Task AiAssistantService_CompoundScreenshotRequest_RoutesToAntigravity()
    {
        var acp = new FakeBackendProvider(AntigravityAcpBackendProvider.ProviderId);
        var registry = new AiBackendRegistry();
        registry.RegisterProvider(acp);

        var parser = new FakeCommandParser(new CommandIntent(CommandType.Screenshot, "Take a screenshot and explain what's wrong", 0.90f));
        var executor = new FakeCommandExecutor();
        using var svc = new AiAssistantService(registry, new AppRegistry(), parser, executor);

        await svc.ProcessVoiceTranscriptionAsync(
            "Take a screenshot and explain what's wrong",
            preferredBackendId: AntigravityAcpBackendProvider.ProviderId);

        Assert.Empty(executor.Executed);
        Assert.Equal(1, acp.StreamCallCount);
    }

    // 5. Low-confidence app-launch requests fall through to ACP
    [Fact]
    public async Task AiAssistantService_LowConfidenceLaunchApp_FallsThroughToAntigravity()
    {
        var acp = new FakeBackendProvider(AntigravityAcpBackendProvider.ProviderId);
        var registry = new AiBackendRegistry();
        registry.RegisterProvider(acp);

        var parser = new FakeCommandParser(new CommandIntent(CommandType.LaunchApp, "open my workspace without Android Studio", 0.40f, Target: "my workspace without Android Studio"));
        var executor = new FakeCommandExecutor();
        var appService = new FakeDesktopAppService();
        using var svc = new AiAssistantService(
            registry,
            new AppRegistry(),
            parser,
            executor,
            desktopAppService: appService);

        string result = await svc.ProcessVoiceTranscriptionAsync(
            "open my workspace without Android Studio",
            preferredBackendId: AntigravityAcpBackendProvider.ProviderId);

        Assert.Empty(executor.Executed);
        Assert.Equal(0, appService.LaunchBestActualAppCalls);
        Assert.Equal(1, acp.StreamCallCount);
        Assert.Equal("ACP reply", result);
    }

    // 6. Invalid ACP statuses normalized before SQLite writes
    [Theory]
    [InlineData("in_progress", "running")]
    [InlineData("started", "running")]
    [InlineData("executing", "running")]
    [InlineData("done", "completed")]
    [InlineData("success", "completed")]
    [InlineData("succeeded", "completed")]
    [InlineData("error", "failed")]
    [InlineData("cancelled", "failed")]
    [InlineData("canceled", "failed")]
    [InlineData("unknown_acp_state", "running")]
    [InlineData(null, "running")]
    public void NormalizeToolActivityStatus_MapsToValidSqliteValues(string? raw, string expected)
    {
        Assert.Equal(expected, SqliteAiConversationRepository.NormalizeToolActivityStatus(raw));
    }

    [Fact]
    public async Task SqliteRepository_AcceptsNonStandardToolActivityStatusesWithoutConstraintError()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"orbit_test_{Guid.NewGuid():N}.db");
        try
        {
            using var repo = new SqliteAiConversationRepository(dbPath);
            await repo.InitializeAsync();
            await repo.CreateConversationAsync(new AiConversationEntity(
                "conv-1", "Test", "antigravity-acp", null, DateTime.UtcNow, DateTime.UtcNow));
            await repo.AddMessageAsync(new AiMessageEntity(
                "msg-1", "conv-1", "assistant", "hi", DateTime.UtcNow, AiGenerationStatus.Streaming));

            await repo.AddToolActivityAsync(new AiToolActivityEntity(
                "act-1", "msg-1", "tc-1", "desktop_batch", "Running", "in_progress", "{}", null, DateTime.UtcNow));
            await repo.UpdateToolActivityStatusAsync("act-1", "succeeded", null, "done");

            var activities = await repo.GetToolActivitiesAsync("msg-1");
            Assert.Single(activities);
            Assert.Equal("completed", activities[0].Status);
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    // 7. Fire-and-forget exceptions observed via ObserveBackgroundTask
    [Fact]
    public async Task ObserveBackgroundTask_ObservesFaultedTaskWithoutUnobservedException()
    {
        bool unobservedRaised = false;
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            unobservedRaised = true;
            e.SetObserved();
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            static async Task ThrowAsync()
            {
                await Task.Yield();
                throw new InvalidOperationException("Simulated SQLite write error");
            }

            AiAssistantService.ObserveBackgroundTask(ThrowAsync(), "unit-test-op");
            await Task.Delay(50);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(unobservedRaised);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    // 8. Pure text questions skip Round-0 screenshots; garbled/ambiguous STT retains Round-0
    [Theory]
    [InlineData("Explain dependency injection")]
    [InlineData("What is a TCP handshake?")]
    [InlineData("Summarize this concept")]
    public void ShouldCaptureInitialObservation_PureTextQuestions_ReturnsFalse(string prompt)
    {
        Assert.False(AntigravityAcpBackendProvider.ShouldCaptureInitialObservation(prompt, () => "Code Visual Studio Code"));
    }

    [Theory]
    [InlineData("Wrong large pretty city with three point perspective")]
    [InlineData("What do you have my lover abyss")]
    public void ShouldCaptureInitialObservation_AmbiguousOrGarbledStt_RetainsRound0Observation(string prompt)
    {
        Assert.True(AntigravityAcpBackendProvider.ShouldCaptureInitialObservation(prompt, () => "Code Visual Studio Code"));
    }

    // 9. App-launch when different app is foreground skips Round-0 SS; launch_app triggers post-launch SS & cold-start settle
    [Fact]
    public void ShouldCaptureInitialObservation_LaunchDifferentApp_ReturnsFalse_AndTriggersPostLaunchObservation()
    {
        Assert.False(AntigravityAcpBackendProvider.ShouldCaptureInitialObservation(
            "Open WhatsApp and search for Rahul",
            () => "Program.cs - Orbit - Visual Studio Code Code"));
        Assert.False(AntigravityAcpBackendProvider.ShouldCaptureInitialObservation(
            "Open Paint and draw Marine Drive Mumbai",
            () => "ChatGPT - Google Chrome chrome"));

        Assert.True(AntigravityAcpBackendProvider.IsMutatingDesktopTool("launch_app"));
        Assert.True(DesktopAppService.ShouldApplyColdStartSettleDelay("WhatsApp", @"shell:AppsFolder\5319275A.WhatsAppDesktop"));
        Assert.False(DesktopAppService.ShouldApplyColdStartSettleDelay("Notepad", @"C:\Windows\System32\notepad.exe", "Notepad"));
    }

    // 10. Already-foreground app retains Round-0 observation
    [Theory]
    [InlineData("Open WhatsApp and search for Rahul", "WhatsApp WhatsApp")]
    [InlineData("Switch to VS Code", "main.cs - Visual Studio Code Code")]
    [InlineData("Launch Paint", "Untitled - Paint mspaint")]
    public void ShouldCaptureInitialObservation_AlreadyForegroundApp_ReturnsTrue(string prompt, string foreground)
    {
        Assert.True(AntigravityAcpBackendProvider.ShouldCaptureInitialObservation(prompt, () => foreground));
    }

    // 11. WhatsApp keyboard-search fallback when target app isn't focused after LaunchApp
    [Fact]
    public async Task DesktopActionExecutor_KeyboardSearchWithoutForegroundMatch_ReturnsFallbackError()
    {
        var interaction = new FakeInteractionService();
        var perms = new FakePermissionService { RequireApproval = false };
        var takeover = new FakeTakeoverMonitor();
        var awareness = new FakeAwarenessService();
        awareness.ActiveWindowSequence.Enqueue(new ActiveWindowInfo(0x1, "Code", 10, "Code", "Chrome_WidgetWin_1",
            new DesktopBoundingRect(0, 0, 1920, 1080), true, true, false, false));
        awareness.ActiveWindowSequence.Enqueue(new ActiveWindowInfo(0x1, "Code", 10, "Code", "Chrome_WidgetWin_1",
            new DesktopBoundingRect(0, 0, 1920, 1080), true, true, false, false));

        using var executor = new DesktopActionExecutor(interaction, perms, takeover, awareness);
        var seq = new DesktopActionSequence("wa-1", new[]
        {
            new DesktopAction("a1", DesktopActionType.LaunchApp, AppQuery: "WhatsApp"),
            new DesktopAction("a2", DesktopActionType.KeyboardShortcut, Keys: new[] { "ctrl", "f" }),
            new DesktopAction("a3", DesktopActionType.TypeText, Text: "Rahul")
        }, "Open WhatsApp and search Rahul");

        var res = await executor.ExecuteSequenceAsync(seq);

        Assert.False(res.Success);
        Assert.Equal("KEYBOARD_SEARCH_FALLBACK_REQUIRED", res.ErrorCode);
        Assert.Single(interaction.ExecutedActions); // Only LaunchApp ran; Ctrl+F & TypeText did NOT fire!
        Assert.Equal(DesktopActionType.LaunchApp, interaction.ExecutedActions[0]);
    }

    // 12. Approval-dialog focus restoration
    [Fact]
    public async Task DesktopActionExecutor_AfterApproval_RestoresTargetWindowFocus()
    {
        const long targetHwnd = 0xABCDE;
        var interaction = new FakeInteractionService { RestoreResult = true };
        var perms = new FakePermissionService { RequireApproval = true, Approve = true };
        var takeover = new FakeTakeoverMonitor();
        var awareness = new FakeAwarenessService
        {
            ActiveWindowToReturn = new ActiveWindowInfo(targetHwnd, "WhatsApp", 200, "WhatsApp", "WinUIDesktopWin32WindowClass",
                new DesktopBoundingRect(0, 0, 1200, 800), true, true, false, false)
        };

        using var executor = new DesktopActionExecutor(interaction, perms, takeover, awareness);
        var seq = new DesktopActionSequence("send-1", new[]
        {
            new DesktopAction("a1", DesktopActionType.TypeText, Text: "Hello")
        }, "Send message in WhatsApp");

        var res = await executor.ExecuteSequenceAsync(seq);

        Assert.True(res.Success);
        Assert.Equal(1, perms.ApprovalRequests);
        Assert.Single(interaction.RestoredWindowHandles);
        Assert.Equal(targetHwnd, interaction.RestoredWindowHandles[0]);
        Assert.Contains(DesktopActionType.TypeText, interaction.ExecutedActions);
    }
}
