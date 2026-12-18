using System.Collections.Concurrent;
using Orbit.Platform.Windows;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Providers;
using Orbit.Services.Commands;
using Orbit.Services.Voice;
using Xunit;

namespace Orbit.Tests;

public sealed class NativeVoiceConversationTests
{
    [Fact]
    public void GlobalHotkeyService_CopilotF23TapToToggle_WorksAndIgnoresWinShiftS()
    {
        using var svc = new GlobalHotkeyService();

        // Ordinary Win+Shift+S must NOT trigger
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLWin, true, 100));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLShift, true, 105));
        Assert.False(svc.ProcessKeyEvent('S', true, 110));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkF23, true, 115)); // disqualified by 'S'
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkF23, false, 120));
        Assert.False(svc.ProcessKeyEvent('S', false, 125));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLShift, false, 130));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLWin, false, 135));

        // Ordinary LWin + LShift alone must NOT trigger
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLWin, true, 500));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLShift, true, 505));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLShift, false, 520));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLWin, false, 525));

        // First real Copilot tap: LWin + LShift + F23
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLWin, true, 1000));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLShift, true, 1005));
        Assert.True(svc.ProcessKeyEvent(GlobalHotkeyService.VkF23, true, 1010));
        // Key-repeat while held must be suppressed
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkF23, true, 1060));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkF23, false, 1100));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLShift, false, 1105));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkLWin, false, 1110));

        // Second tap after release + debounce toggles off
        Assert.True(svc.ProcessKeyEvent(GlobalHotkeyService.VkF23, true, 1500));
        Assert.False(svc.ProcessKeyEvent(GlobalHotkeyService.VkF23, false, 1520));
    }

    [Fact]
    public void VoiceSessionManager_ContinuousMode_EmitsMultipleUtterancesAndSuppressesDuplicates()
    {
        var capture = new StubCaptureService();
        var sherpa = new StubSherpaService();
        using var manager = new VoiceSessionManager(capture, sherpa);

        var finalized = new List<string>();
        manager.ContinuousUtteranceFinalized += (_, text) => finalized.Add(text);

        Assert.True(manager.StartConversationSession());
        Assert.True(manager.IsConversationMode);
        Assert.Equal(VoiceSessionState.Listening, manager.CurrentState);

        // Partial updates must not emit ContinuousUtteranceFinalized
        sherpa.RaisePartial("open note");
        Assert.Empty(finalized);

        // First utterance
        sherpa.RaiseUtteranceFinalized("Open Notepad");
        // Empty and immediate duplicate suppressed
        sherpa.RaiseUtteranceFinalized("   ");
        sherpa.RaiseUtteranceFinalized("Open Notepad");
        // Second distinct utterance while mic remains active
        sherpa.RaiseUtteranceFinalized("Write Hello from ORBIT");

        Assert.Equal(2, finalized.Count);
        Assert.Equal("Open Notepad", finalized[0]);
        Assert.Equal("Write Hello from ORBIT", finalized[1]);
        Assert.Equal(VoiceSessionState.Listening, manager.CurrentState);
        Assert.True(capture.IsCapturing);

        manager.StopConversationSession();
        Assert.False(capture.IsCapturing);
        Assert.False(manager.IsConversationMode);
    }

    [Fact]
    public async Task VoiceConversationCoordinator_SubmitsInOrder_AndStoppingMicDoesNotCancelInFlightAi()
    {
        var capture = new StubCaptureService();
        var sherpa = new StubSherpaService();
        using var manager = new VoiceSessionManager(capture, sherpa);
        var ai = new QueuedFakeAiService();
        using var coordinator = new VoiceConversationCoordinator(manager, ai);

        var micStates = new List<bool>();
        coordinator.MicActiveChanged += active => micStates.Add(active);

        Assert.True(coordinator.ToggleConversation());
        Assert.True(coordinator.IsMicActive);
        Assert.Equal(new[] { true }, micStates);

        // Utterance 1 starts processing (blocks on gate)
        sherpa.RaiseUtteranceFinalized("Open Notepad");
        await ai.FirstStarted.Task;

        // Utterance 2 arrives while Utterance 1 is still running -> queued, not dropped or cancelling #1
        sherpa.RaiseUtteranceFinalized("Write Hello from ORBIT");

        // Stop mic while Utterance 1 is still in-flight -> must NOT cancel AI!
        Assert.False(coordinator.ToggleConversation());
        Assert.False(coordinator.IsMicActive);
        Assert.Equal(new[] { true, false }, micStates);
        Assert.False(ai.FirstTokenWasCancelled);

        // Release gate -> both complete in FIFO order with same conversationId and Desktop origin
        ai.ReleaseGate.SetResult(true);
        await ai.SecondCompleted.Task;

        Assert.Equal(2, ai.SubmittedPrompts.Count);
        Assert.Equal("Open Notepad", ai.SubmittedPrompts[0].Text);
        Assert.Equal("Write Hello from ORBIT", ai.SubmittedPrompts[1].Text);
        Assert.Equal(ai.SubmittedPrompts[0].ConvId, ai.SubmittedPrompts[1].ConvId);
        Assert.All(ai.SubmittedPrompts, p => Assert.Equal("Desktop", p.Origin));
        Assert.All(ai.SubmittedPrompts, p => Assert.Equal(AntigravityAcpBackendProvider.ProviderId, p.BackendId));
    }

    [Fact]
    public void CommandParser_LocalSystemControls_MatchExpectedAndLeaveAppsToAntigravity()
    {
        var parser = new CommandParser(new AppRegistry());

        var vol = parser.Parse("mute");
        Assert.Equal(CommandType.SystemControl, vol.Type);
        Assert.Equal(SystemControlAction.Mute, vol.ControlAction);

        var unmute = parser.Parse("unmute");
        Assert.Equal(CommandType.SystemControl, unmute.Type);
        Assert.Equal(SystemControlAction.Unmute, unmute.ControlAction);

        var bright = parser.Parse("set brightness to 60");
        Assert.Equal(CommandType.SystemControl, bright.Type);
        Assert.Equal(SystemControlAction.SetBrightness, bright.ControlAction);
        Assert.Equal(60, bright.Value);

        var minAll = parser.Parse("minimize all screens");
        Assert.Equal(CommandType.SystemControl, minAll.Type);
        Assert.Equal(SystemControlAction.MinimizeAllWindows, minAll.ControlAction);

        var altTab = parser.Parse("switch screen");
        Assert.Equal(CommandType.SystemControl, altTab.Type);
        Assert.Equal(SystemControlAction.SwitchWindow, altTab.ControlAction);

        // Recognized app launch has high confidence (>= 0.60f) for instant local launch;
        // compound or unknown app commands stay < 0.60f so Antigravity handles them.
        var openApp = parser.Parse("open notepad");
        Assert.Equal(CommandType.LaunchApp, openApp.Type);
        Assert.True(openApp.Confidence >= 0.60f);

        var compound = parser.Parse("open notepad and write hello");
        Assert.False((compound.Type == CommandType.SystemControl || compound.Type == CommandType.LaunchApp) && compound.Confidence >= 0.60f);

        var unknownApp = parser.Parse("open obscureunknownappxyz");
        Assert.False((unknownApp.Type == CommandType.SystemControl || unknownApp.Type == CommandType.LaunchApp) && unknownApp.Confidence >= 0.60f);
    }

    private sealed class StubCaptureService : IAudioCaptureService
    {
        public bool IsCapturing { get; private set; }
        public event EventHandler<float>? AudioLevelUpdated { add { } remove { } }
        public event EventHandler<float[]>? AudioSamplesCaptured { add { } remove { } }
        public event EventHandler<string>? CaptureErrorOccurred { add { } remove { } }
        public bool StartCapture() { IsCapturing = true; return true; }
        public byte[] StopCapture() { IsCapturing = false; return new byte[4000]; }
        public void CancelCapture() { IsCapturing = false; }
        public void Dispose() { }
    }

    private sealed class StubSherpaService : ISherpaTranscriptionService
    {
        public bool IsModelLoaded => true;
        public string LoadedModelName => "stub-sherpa";
        public string CurrentPartialTranscript { get; private set; } = string.Empty;
        public event EventHandler<string>? PartialTranscriptUpdated;
        public event EventHandler<string>? EndpointDetected { add { } remove { } }
        public event EventHandler<string>? UtteranceFinalized;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StartStreamingSessionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StartContinuousStreamingSessionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void EnqueueAudioChunk(float[] samples16kHz) { }
        public Task<string> FinalizeStreamingSessionAsync(CancellationToken ct = default) => Task.FromResult(string.Empty);
        public void CancelStreamingSession() { }
        public void RaisePartial(string text) { CurrentPartialTranscript = text; PartialTranscriptUpdated?.Invoke(this, text); }
        public void RaiseUtteranceFinalized(string text) => UtteranceFinalized?.Invoke(this, text);
        public void Dispose() { }
    }

    private sealed class QueuedFakeAiService : IAiAssistantService
    {
        public readonly TaskCompletionSource<bool> FirstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> ReleaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> SecondCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<(string Text, string? BackendId, string? ConvId, string Origin)> SubmittedPrompts = new();
        public bool FirstTokenWasCancelled { get; private set; }

        public bool IsGenerating => false;
        public IAiBackendRegistry? BackendRegistry => null;
        public IAiBackendProvider ActiveBackend => null!;
        public Orbit.Services.Ai.Persistence.IAiConversationRepository? ConversationRepository => null;
        public string? CurrentConversationId { get; set; }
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
        public Task<string> ProcessVoiceTranscriptionAsync(string t, CancellationToken ct = default) => Task.FromResult("ok");
        public Task<string> ProcessVoiceTranscriptionAsync(string t, string? b, CancellationToken ct = default) => Task.FromResult("ok");
        public Task<string> ProcessVoiceTranscriptionAsync(string t, string? b, string? c, CancellationToken ct = default) => Task.FromResult("ok");

        public async Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, string? conversationId, string origin, CancellationToken ct = default)
        {
            int index;
            lock (SubmittedPrompts)
            {
                SubmittedPrompts.Add((transcription, preferredBackendId, conversationId, origin));
                index = SubmittedPrompts.Count;
            }

            if (index == 1)
            {
                FirstStarted.TrySetResult(true);
                await ReleaseGate.Task.ConfigureAwait(false);
                FirstTokenWasCancelled = ct.IsCancellationRequested;
            }
            else if (index == 2)
            {
                SecondCompleted.TrySetResult(true);
            }

            return $"Done: {transcription}";
        }

        public void CancelActiveGeneration() { }
        public void ResetConversation() { }
        public void Dispose() { }
    }
}
