using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.Mobile.Voice;

public sealed record MobileVoiceEventResponse(
    bool Accepted,
    bool Duplicate,
    string Status,
    string? SessionId = null,
    long LastSeq = 0,
    string? Error = null);

public sealed record MobileVoiceSubmitAck(
    bool Accepted,
    bool Duplicate,
    string RequestId,
    string? Error = null);

public interface IMobileVoiceService : IDisposable
{
    event Action<bool, string?>? ListeningStateChanged;
    event Action<string>? PartialTranscriptReceived;
    event Action<string, string>? AiStateChanged;
    event Func<string, string, Task>? OutboundSseEvent;

    MobileVoiceEventResponse ProcessEvent(string rawJson, string deviceId);

    Task<MobileVoiceSubmitAck> SubmitUtteranceAsync(
        string sessionId,
        string deviceId,
        string requestId,
        string utteranceText,
        CancellationToken cancellationToken = default);

    bool CancelAiRequest(string requestId, string deviceId);
    void HandleDeviceDisconnected(string deviceId);
}
