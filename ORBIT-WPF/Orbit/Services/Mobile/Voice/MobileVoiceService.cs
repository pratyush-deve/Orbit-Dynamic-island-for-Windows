using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Providers;
using Orbit.Services.DesktopInteraction;

namespace Orbit.Services.Mobile.Voice;

/// <summary>
/// Coordinates authenticated LAN-only mobile voice sessions, sequence validation,
/// rate limiting, explicit utterance submission to Antigravity ACP, and mascot feedback.
/// </summary>
public sealed class MobileVoiceService : IMobileVoiceService
{
    private const string LogCategory = "MOBILE_VOICE";
    public const int SupportedProtocolVersion = 1;
    public const int MaxMessageBytes = 64 * 1024;
    private const int MaxEventsPerSecond = 40;
    private const int MaxUtteranceChars = 8000;

    private sealed class VoiceSessionRecord
    {
        public required string SessionId { get; init; }
        public required string DeviceId { get; init; }
        public long LastSeq { get; set; }
        public bool IsStopped { get; set; }
        public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
        public DateTime RateWindowStartUtc { get; set; } = DateTime.UtcNow;
        public int EventsInWindow { get; set; }
        public List<string> FinalSegments { get; } = new();
        public object SyncRoot { get; } = new();
    }

    private sealed class ActiveAiRequest
    {
        public required string RequestId { get; init; }
        public required string DeviceId { get; init; }
        public required CancellationTokenSource Cts { get; init; }
    }

    private readonly IAiAssistantService? _aiAssistantService;
    private readonly IDesktopActionExecutor? _desktopActionExecutor;
    private readonly ConcurrentDictionary<string, VoiceSessionRecord> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _submittedRequestIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveAiRequest> _activeAiRequests = new(StringComparer.Ordinal);
    private bool _disposed;

    public event Action<bool, string?>? ListeningStateChanged;
    public event Action<string>? PartialTranscriptReceived;
    public event Action<string, string>? AiStateChanged;
    public event Func<string, string, Task>? OutboundSseEvent;

    public MobileVoiceService(
        IAiAssistantService? aiAssistantService = null,
        IDesktopActionExecutor? desktopActionExecutor = null)
    {
        _aiAssistantService = aiAssistantService;
        _desktopActionExecutor = desktopActionExecutor;
        if (_aiAssistantService != null)
        {
            _aiAssistantService.ToolActivityUpdated += OnAiToolActivityUpdated;
        }
        if (_desktopActionExecutor != null)
        {
            _desktopActionExecutor.StatusChanged += OnDesktopExecutionStatusChanged;
        }
    }

    private void OnDesktopExecutionStatusChanged(DesktopExecutionStatusUpdate update)
    {
        if (_activeAiRequests.IsEmpty) return;
        if (update.Status == DesktopExecutionStatus.WaitingForApproval)
        {
            AiStateChanged?.Invoke("Working", "Approval needed on PC");
        }
        EmitSse("voice.execution.status", JsonSerializer.Serialize(new
        {
            v = SupportedProtocolVersion,
            sequenceId = update.SequenceId,
            status = update.Status.ToString(),
            activity = update.ActivityText
        }));
    }

    private void OnAiToolActivityUpdated(AiToolActivity activity)
    {
        if (_activeAiRequests.IsEmpty) return;

        if (activity.Description.Contains("Inspecting desktop", StringComparison.OrdinalIgnoreCase))
        {
            AiStateChanged?.Invoke("Working", "Inspecting desktop");
        }
        else if (activity.Description.Contains("Executing desktop action", StringComparison.OrdinalIgnoreCase))
        {
            AiStateChanged?.Invoke("Working", "Executing desktop action");
        }
    }

    public MobileVoiceEventResponse ProcessEvent(string rawJson, string deviceId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new MobileVoiceEventResponse(false, false, "rejected", Error: "Empty payload.");
        }

        if (System.Text.Encoding.UTF8.GetByteCount(rawJson) > MaxMessageBytes)
        {
            return new MobileVoiceEventResponse(false, false, "rejected", Error: $"Payload exceeds {MaxMessageBytes} bytes.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
        }
        catch (JsonException)
        {
            return new MobileVoiceEventResponse(false, false, "rejected", Error: "Malformed JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new MobileVoiceEventResponse(false, false, "rejected", Error: "Expected JSON object.");
            }

            if (!root.TryGetProperty("v", out var vProp) || vProp.ValueKind != JsonValueKind.Number || !vProp.TryGetInt32(out int version) || version != SupportedProtocolVersion)
            {
                return new MobileVoiceEventResponse(false, false, "rejected", Error: $"Unsupported protocol version. Expected v={SupportedProtocolVersion}.");
            }

            string type = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() ?? "" : "";
            string sessionId = root.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(sessionId))
            {
                return new MobileVoiceEventResponse(false, false, "rejected", Error: "Missing type or sessionId.");
            }

            if (!root.TryGetProperty("seq", out var seqProp) || seqProp.ValueKind != JsonValueKind.Number || !seqProp.TryGetInt64(out long seq) || seq <= 0)
            {
                return new MobileVoiceEventResponse(false, false, "rejected", sessionId, Error: "Invalid sequence number.");
            }

            if (type == "voice.session.start")
            {
                // Supersede any older active sessions for this device cleanly
                foreach (var existing in _sessions.Values.Where(s => s.DeviceId == deviceId && !s.IsStopped && s.SessionId != sessionId))
                {
                    lock (existing.SyncRoot)
                    {
                        existing.IsStopped = true;
                    }
                }

                var record = new VoiceSessionRecord
                {
                    SessionId = sessionId,
                    DeviceId = deviceId,
                    LastSeq = seq
                };
                _sessions[sessionId] = record;

                OrbitLogger.Info(LogCategory, $"Mobile voice session started (session={sessionId}, device={deviceId}).");
                ListeningStateChanged?.Invoke(true, "Listening via Android");
                EmitSse("voice.session.status", JsonSerializer.Serialize(new
                {
                    v = SupportedProtocolVersion,
                    type = "voice.session.status",
                    sessionId,
                    seq,
                    status = "listening"
                }));

                return new MobileVoiceEventResponse(true, false, "listening", sessionId, seq);
            }

            if (!_sessions.TryGetValue(sessionId, out var session))
            {
                return new MobileVoiceEventResponse(false, false, "rejected", sessionId, Error: "Unknown or expired voice session.");
            }

            lock (session.SyncRoot)
            {
                if (!string.Equals(session.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    return new MobileVoiceEventResponse(false, false, "rejected", sessionId, Error: "Session ownership mismatch.");
                }

                // Rate limit check
                var now = DateTime.UtcNow;
                if ((now - session.RateWindowStartUtc).TotalSeconds >= 1.0)
                {
                    session.RateWindowStartUtc = now;
                    session.EventsInWindow = 0;
                }
                session.EventsInWindow++;
                if (session.EventsInWindow > MaxEventsPerSecond)
                {
                    return new MobileVoiceEventResponse(false, false, "rate_limited", sessionId, session.LastSeq, "Rate limit exceeded.");
                }

                if (type == "voice.session.stop")
                {
                    if (session.IsStopped)
                    {
                        return new MobileVoiceEventResponse(true, true, "stopped", sessionId, session.LastSeq);
                    }
                    session.IsStopped = true;
                    if (seq > session.LastSeq) session.LastSeq = seq;
                    OrbitLogger.Info(LogCategory, $"Mobile voice session stopped (session={sessionId}).");
                    ListeningStateChanged?.Invoke(false, null);
                    EmitSse("voice.session.status", JsonSerializer.Serialize(new
                    {
                        v = SupportedProtocolVersion,
                        type = "voice.session.status",
                        sessionId,
                        seq = session.LastSeq,
                        status = "stopped"
                    }));
                    return new MobileVoiceEventResponse(true, false, "stopped", sessionId, session.LastSeq);
                }

                if (session.IsStopped)
                {
                    return new MobileVoiceEventResponse(false, false, "rejected", sessionId, session.LastSeq, "Session already stopped.");
                }

                if (seq <= session.LastSeq)
                {
                    return new MobileVoiceEventResponse(true, true, "duplicate", sessionId, session.LastSeq);
                }
                session.LastSeq = seq;

                switch (type)
                {
                    case "voice.transcript.partial":
                    {
                        // Live display ONLY — NEVER trigger AI from partial transcripts.
                        string text = root.TryGetProperty("text", out var tProp) ? tProp.GetString() ?? "" : "";
                        PartialTranscriptReceived?.Invoke(text);
                        return new MobileVoiceEventResponse(true, false, "partial_received", sessionId, seq);
                    }

                    case "voice.transcript.final":
                    {
                        // Accumulate finalized segment only; AI submission requires explicit submit.
                        string text = root.TryGetProperty("text", out var tProp) ? (tProp.GetString() ?? "").Trim() : "";
                        if (!string.IsNullOrEmpty(text))
                        {
                            session.FinalSegments.Add(text);
                        }
                        PartialTranscriptReceived?.Invoke(string.Empty);
                        return new MobileVoiceEventResponse(true, false, "final_accumulated", sessionId, seq);
                    }

                    case "voice.session.status":
                    {
                        return new MobileVoiceEventResponse(true, false, "ack", sessionId, seq);
                    }

                    default:
                        return new MobileVoiceEventResponse(false, false, "rejected", sessionId, seq, $"Unknown voice event type '{type}'.");
                }
            }
        }
    }

    public Task<MobileVoiceSubmitAck> SubmitUtteranceAsync(
        string sessionId,
        string deviceId,
        string requestId,
        string utteranceText,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(utteranceText))
        {
            return Task.FromResult(new MobileVoiceSubmitAck(false, false, requestId ?? string.Empty, "Missing requestId or utteranceText."));
        }

        string trimmed = utteranceText.Trim();
        if (trimmed.Length > MaxUtteranceChars)
        {
            return Task.FromResult(new MobileVoiceSubmitAck(false, false, requestId, $"Utterance exceeds {MaxUtteranceChars} characters."));
        }

        if (!string.IsNullOrWhiteSpace(sessionId) && _sessions.TryGetValue(sessionId, out var session))
        {
            if (!string.Equals(session.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new MobileVoiceSubmitAck(false, false, requestId, "Session ownership mismatch."));
            }
        }

        if (!_submittedRequestIds.TryAdd(requestId, 0))
        {
            return Task.FromResult(new MobileVoiceSubmitAck(true, true, requestId));
        }

        if (_aiAssistantService == null)
        {
            AiStateChanged?.Invoke("Error", "AI assistant unavailable");
            return Task.FromResult(new MobileVoiceSubmitAck(false, false, requestId, "AI assistant service is unavailable."));
        }

        var aiCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var activeReq = new ActiveAiRequest
        {
            RequestId = requestId,
            DeviceId = deviceId,
            Cts = aiCts
        };
        _activeAiRequests[requestId] = activeReq;

        _ = Task.Run(async () =>
        {
            try
            {
                AiStateChanged?.Invoke("Working", "Thinking with Antigravity...");
                EmitSse("voice.ai.status", JsonSerializer.Serialize(new
                {
                    v = SupportedProtocolVersion,
                    requestId,
                    sessionId,
                    status = "working"
                }));

                string convId = string.IsNullOrWhiteSpace(sessionId)
                    ? $"mobile-voice-{deviceId}"
                    : $"mobile-voice-{sessionId}";

                // Route explicitly to Antigravity ACP with Android origin — never fall back to Qwen.
                string response = await _aiAssistantService.ProcessVoiceTranscriptionAsync(
                    transcription: trimmed,
                    preferredBackendId: AntigravityAcpBackendProvider.ProviderId,
                    conversationId: convId,
                    origin: "Android",
                    cancellationToken: aiCts.Token).ConfigureAwait(false);

                AiStateChanged?.Invoke("Completed", "Done");
                EmitSse("voice.ai.complete", JsonSerializer.Serialize(new
                {
                    v = SupportedProtocolVersion,
                    requestId,
                    sessionId,
                    responseText = response
                }));
            }
            catch (OperationCanceledException)
            {
                AiStateChanged?.Invoke("Idle", string.Empty);
                EmitSse("voice.ai.error", JsonSerializer.Serialize(new
                {
                    v = SupportedProtocolVersion,
                    requestId,
                    sessionId,
                    cancelled = true,
                    error = "Request cancelled."
                }));
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Mobile voice AI request '{requestId}' failed: {ex.Message}");
                AiStateChanged?.Invoke("Error", ex.Message);
                EmitSse("voice.ai.error", JsonSerializer.Serialize(new
                {
                    v = SupportedProtocolVersion,
                    requestId,
                    sessionId,
                    cancelled = false,
                    error = ex.Message
                }));
            }
            finally
            {
                _activeAiRequests.TryRemove(requestId, out _);
                aiCts.Dispose();
            }
        });

        return Task.FromResult(new MobileVoiceSubmitAck(true, false, requestId));
    }

    public bool CancelAiRequest(string requestId, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return false;
        if (_activeAiRequests.TryGetValue(requestId, out var req) &&
            string.Equals(req.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            try { req.Cts.Cancel(); } catch { }
            return true;
        }
        return false;
    }

    public void HandleDeviceDisconnected(string deviceId)
    {
        foreach (var session in _sessions.Values.Where(s => s.DeviceId == deviceId && !s.IsStopped))
        {
            lock (session.SyncRoot)
            {
                session.IsStopped = true;
            }
        }
        ListeningStateChanged?.Invoke(false, null);
    }

    private void EmitSse(string eventName, string dataJson)
    {
        var handler = OutboundSseEvent;
        if (handler != null)
        {
            _ = Task.Run(async () =>
            {
                try { await handler.Invoke(eventName, dataJson).ConfigureAwait(false); }
                catch { }
            });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_aiAssistantService != null)
        {
            _aiAssistantService.ToolActivityUpdated -= OnAiToolActivityUpdated;
        }
        if (_desktopActionExecutor != null)
        {
            _desktopActionExecutor.StatusChanged -= OnDesktopExecutionStatusChanged;
        }
        foreach (var req in _activeAiRequests.Values)
        {
            try { req.Cts.Cancel(); } catch { }
        }
        _activeAiRequests.Clear();
    }
}
