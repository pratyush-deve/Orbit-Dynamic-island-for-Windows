using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Acp.Models;
using Orbit.Services.Ai.Providers;
using Orbit.Services.Commands;
using Orbit.Services.Mobile.Voice;
using Xunit;

namespace Orbit.Tests;

public sealed class MobileVoiceServiceTests
{
    private sealed class FakeAiAssistantService : IAiAssistantService
    {
        public bool IsGenerating => false;
        public IAiBackendRegistry? BackendRegistry => null;
        public IAiBackendProvider ActiveBackend => null!;
        public Orbit.Services.Ai.Persistence.IAiConversationRepository? ConversationRepository => null;
        public string? CurrentConversationId { get; set; }
        public CommandIntent? PendingClarification => null;

        public int CallCount { get; private set; }
        public string? LastPreferredBackendId { get; private set; }
        public string? LastTranscription { get; private set; }
        public string ResponseToReturn { get; set; } = "You are using Visual Studio Code.";
        public int DelayMs { get; set; }

        public event Action? GenerationStarted;
        public event Action<string>? TokenReceived;
        public event Action<string>? ThoughtTokenReceived;
        public event Action<string>? GenerationCompleted;
        public event Action<string>? GenerationFailed;
        public event Action<CommandIntent>? ClarificationRequested;
        public event Action? ClarificationDismissed;
        public event Action<IAiBackendProvider>? ActiveBackendChanged;
        public event Action<AiToolActivity>? ToolActivityUpdated;
        public event Action<string>? WorkingStateChanged;
        public event Func<AcpPermissionRequest, Task<string>>? PermissionRequested;

        public Task<CommandResult?> ConfirmClarificationAsync() => Task.FromResult<CommandResult?>(null);
        public void RejectClarification() { }
        public void CancelActiveGeneration() { }
        public void ResetConversation() { }
        public void SetActiveConversation(string? conversationId) { }
        public void Dispose() { }

        public Task<string> ProcessVoiceTranscriptionAsync(string transcription, CancellationToken cancellationToken = default)
            => ProcessVoiceTranscriptionAsync(transcription, null, null, cancellationToken);

        public Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, CancellationToken cancellationToken = default)
            => ProcessVoiceTranscriptionAsync(transcription, preferredBackendId, null, cancellationToken);

        public async Task<string> ProcessVoiceTranscriptionAsync(
            string transcription,
            string? preferredBackendId,
            string? conversationId,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastTranscription = transcription;
            LastPreferredBackendId = preferredBackendId;
            if (DelayMs > 0)
            {
                await Task.Delay(DelayMs, cancellationToken);
            }
            return ResponseToReturn;
        }
    }

    [Fact]
    public void ProcessEvent_RejectsMalformedInvalidVersionAndOversized()
    {
        using var svc = new MobileVoiceService(new FakeAiAssistantService());

        var badJson = svc.ProcessEvent("{not json", "dev1");
        Assert.False(badJson.Accepted);

        var badVer = svc.ProcessEvent("{\"v\":99,\"type\":\"voice.session.start\",\"sessionId\":\"s1\",\"seq\":1}", "dev1");
        Assert.False(badVer.Accepted);
        Assert.Contains("protocol version", badVer.Error, StringComparison.OrdinalIgnoreCase);

        string big = new string('a', MobileVoiceService.MaxMessageBytes + 10);
        var oversized = svc.ProcessEvent($"{{\"v\":1,\"type\":\"voice.session.start\",\"sessionId\":\"s1\",\"seq\":1,\"text\":\"{big}\"}}", "dev1");
        Assert.False(oversized.Accepted);
    }

    [Fact]
    public void ProcessEvent_PartialAndFinalTranscriptsNeverInvokeAi_AndDuplicatesAreDetected()
    {
        var ai = new FakeAiAssistantService();
        using var svc = new MobileVoiceService(ai);

        string? lastPartial = null;
        svc.PartialTranscriptReceived += text => lastPartial = text;

        var start = svc.ProcessEvent("{\"v\":1,\"type\":\"voice.session.start\",\"sessionId\":\"s1\",\"seq\":1}", "dev1");
        Assert.True(start.Accepted);

        var partial = svc.ProcessEvent("{\"v\":1,\"type\":\"voice.transcript.partial\",\"sessionId\":\"s1\",\"seq\":2,\"text\":\"what app\"}", "dev1");
        Assert.True(partial.Accepted);
        Assert.Equal("what app", lastPartial);

        // Duplicate sequence
        var dup = svc.ProcessEvent("{\"v\":1,\"type\":\"voice.transcript.partial\",\"sessionId\":\"s1\",\"seq\":2,\"text\":\"what app\"}", "dev1");
        Assert.True(dup.Accepted);
        Assert.True(dup.Duplicate);

        var finalSeg = svc.ProcessEvent("{\"v\":1,\"type\":\"voice.transcript.final\",\"sessionId\":\"s1\",\"seq\":3,\"text\":\"What application am I currently using?\"}", "dev1");
        Assert.True(finalSeg.Accepted);
        Assert.Equal(0, ai.CallCount);
    }

    [Fact]
    public void ProcessEvent_EnforcesOwnershipAndIdempotentStop()
    {
        using var svc = new MobileVoiceService(new FakeAiAssistantService());
        svc.ProcessEvent("{\"v\":1,\"type\":\"voice.session.start\",\"sessionId\":\"s1\",\"seq\":1}", "dev1");

        var wrongOwner = svc.ProcessEvent("{\"v\":1,\"type\":\"voice.transcript.partial\",\"sessionId\":\"s1\",\"seq\":2,\"text\":\"hi\"}", "dev2");
        Assert.False(wrongOwner.Accepted);

        var stop1 = svc.ProcessEvent("{\"v\":1,\"type\":\"voice.session.stop\",\"sessionId\":\"s1\",\"seq\":3}", "dev1");
        Assert.True(stop1.Accepted);
        Assert.False(stop1.Duplicate);

        var stop2 = svc.ProcessEvent("{\"v\":1,\"type\":\"voice.session.stop\",\"sessionId\":\"s1\",\"seq\":4}", "dev1");
        Assert.True(stop2.Accepted);
        Assert.True(stop2.Duplicate);

        var afterStop = svc.ProcessEvent("{\"v\":1,\"type\":\"voice.transcript.partial\",\"sessionId\":\"s1\",\"seq\":5,\"text\":\"late\"}", "dev1");
        Assert.False(afterStop.Accepted);
    }

    [Fact]
    public async Task SubmitUtteranceAsync_RoutesExplicitlyToAntigravityAndPreventsDuplicateRequestId()
    {
        var ai = new FakeAiAssistantService { ResponseToReturn = "You are using Code." };
        using var svc = new MobileVoiceService(ai);

        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.OutboundSseEvent += (evt, json) =>
        {
            if (evt == "voice.ai.complete") completed.TrySetResult(json);
            return Task.CompletedTask;
        };

        svc.ProcessEvent("{\"v\":1,\"type\":\"voice.session.start\",\"sessionId\":\"s1\",\"seq\":1}", "dev1");
        var ack1 = await svc.SubmitUtteranceAsync("s1", "dev1", "req-1", "What application am I currently using?");
        Assert.True(ack1.Accepted);
        Assert.False(ack1.Duplicate);

        var ackDup = await svc.SubmitUtteranceAsync("s1", "dev1", "req-1", "What application am I currently using?");
        Assert.True(ackDup.Accepted);
        Assert.True(ackDup.Duplicate);

        string sseJson = await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("You are using Code.", sseJson);
        Assert.Equal(1, ai.CallCount);
        Assert.Equal(AntigravityAcpBackendProvider.ProviderId, ai.LastPreferredBackendId);
    }

    [Fact]
    public async Task CancelAiRequest_CancelsActiveGeneration()
    {
        var ai = new FakeAiAssistantService { DelayMs = 1000 };
        using var svc = new MobileVoiceService(ai);

        var errored = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.OutboundSseEvent += (evt, json) =>
        {
            if (evt == "voice.ai.error") errored.TrySetResult(json);
            return Task.CompletedTask;
        };

        await svc.SubmitUtteranceAsync("s1", "dev1", "req-cancel", "Tell me a long story");
        await Task.Delay(30);
        Assert.True(svc.CancelAiRequest("req-cancel", "dev1"));

        string errJson = await errored.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("\"cancelled\":true", errJson);
    }

    [Fact]
    public async Task SubmitUtteranceAsync_WhenAiUnavailable_ReturnsStructuredError()
    {
        using var svc = new MobileVoiceService(aiAssistantService: null);
        var ack = await svc.SubmitUtteranceAsync("s1", "dev1", "req-no-ai", "Hello");
        Assert.False(ack.Accepted);
        Assert.Contains("unavailable", ack.Error, StringComparison.OrdinalIgnoreCase);
    }
}
