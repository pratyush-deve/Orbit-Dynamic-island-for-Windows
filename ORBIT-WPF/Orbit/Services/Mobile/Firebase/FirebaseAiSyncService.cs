using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Services.Ai.Persistence;

namespace Orbit.Services.Mobile.Firebase;

public interface IFirebaseAiSyncService : IDisposable
{
    void Start(string linkId);
    void Stop();
    Task<(bool Ok, string? Error)> HandleCommandAsync(
        string linkId,
        string commandId,
        string commandType,
        string payloadJson,
        CancellationToken ct = default);
    Task PublishStatusNowAsync(CancellationToken ct = default);
}

/// <summary>
/// Windows-side Firebase RTDB AI synchronization service.
/// Receives validated AI commands from FirebaseRemoteSyncService, dispatches them to
/// IMobileAiService (Antigravity ACP), and publishes status, conversation metadata,
/// and coalesced, sequenced streaming events back to Firebase RTDB.
/// </summary>
public sealed class FirebaseAiSyncService : IFirebaseAiSyncService
{
    private const string LogCategory = "FIREBASE_AI_SYNC";
    private const int MaxChunkBufferChars = 16384;
    private const int DefaultChunkBatchChars = 128;
    private const int MaxSyncMessages = 200;

    private readonly IFirebaseAuthService _authService;
    private readonly IMobileAiService _mobileAiService;
    private readonly HttpClient _httpClient;
    private readonly string _databaseUrl;
    private readonly TimeSpan _chunkFlushInterval;
    private readonly int _chunkBatchThresholdChars;
    private readonly TimeSpan _completedStreamRetention;
    private readonly TimeSpan _statusPublishInterval;
    private readonly string _activeStreamStatePath;
    private readonly object _stateFileLock = new();

    private readonly ConcurrentDictionary<string, ActivePromptRun> _activePrompts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _acceptedPromptKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CompletedStreamRecord> _completedStreams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _syncNodes = new(StringComparer.Ordinal);

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private string? _activeLinkId;
    private string? _lastPublishedStatusKey;
    private bool _disposed;

    private sealed class ActivePromptRun
    {
        public string ConversationId { get; init; } = string.Empty;
        public string AssistantMessageId { get; init; } = string.Empty;
        public CancellationTokenSource Cts { get; init; } = new();
        public Task? ExecutionTask { get; set; }
    }

    private sealed class CompletedStreamRecord
    {
        public string LinkId { get; init; } = string.Empty;
        public string ConversationId { get; init; } = string.Empty;
        public string AssistantMessageId { get; init; } = string.Empty;
        public long CompletedAtMs { get; init; }
    }

    private sealed class DurableActiveStreamEntry
    {
        public string LinkId { get; set; } = string.Empty;
        public string ConversationId { get; set; } = string.Empty;
        public string AssistantMessageId { get; set; } = string.Empty;
        public long StartedAtMs { get; set; }
    }

    public FirebaseAiSyncService(
        IFirebaseAuthService authService,
        IMobileAiService mobileAiService,
        HttpClient? httpClient = null,
        string? databaseUrl = null,
        TimeSpan? chunkFlushInterval = null,
        int chunkBatchThresholdChars = DefaultChunkBatchChars,
        TimeSpan? completedStreamRetention = null,
        TimeSpan? statusPublishInterval = null,
        string? activeStreamStatePath = null)
    {
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _mobileAiService = mobileAiService ?? throw new ArgumentNullException(nameof(mobileAiService));
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _databaseUrl = string.IsNullOrWhiteSpace(databaseUrl) ? FirebaseClientConfig.DatabaseUrl : databaseUrl.TrimEnd('/');
        _chunkFlushInterval = chunkFlushInterval ?? TimeSpan.FromMilliseconds(175);
        _chunkBatchThresholdChars = Math.Max(16, chunkBatchThresholdChars);
        _completedStreamRetention = completedStreamRetention ?? TimeSpan.FromMinutes(7);
        _statusPublishInterval = statusPublishInterval ?? TimeSpan.FromSeconds(30);
        _activeStreamStatePath = string.IsNullOrWhiteSpace(activeStreamStatePath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ORBIT", "firebase_ai_active_streams.json")
            : activeStreamStatePath;
    }

    public void Start(string linkId)
    {
        if (string.IsNullOrWhiteSpace(linkId)) return;

        lock (_lock)
        {
            if (_activeLinkId == linkId && _cts != null && !_cts.IsCancellationRequested)
                return;
        }

        Stop();

        var cts = new CancellationTokenSource();
        lock (_lock)
        {
            _activeLinkId = linkId;
            _cts = cts;
            _lastPublishedStatusKey = null;
        }

        OrbitLogger.Info(LogCategory, $"Starting Firebase AI synchronization for linkId={linkId}.");
        _ = Task.Run(() => InitialSyncAndStatusLoopAsync(linkId, cts.Token), cts.Token);
        _ = Task.Run(() => CleanupLoopAsync(cts.Token), cts.Token);
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            _activeLinkId = null;
            _lastPublishedStatusKey = null;
        }

        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }

        foreach (var (_, run) in _activePrompts)
        {
            try { run.Cts.Cancel(); } catch { }
        }
    }

    public async Task PublishStatusNowAsync(CancellationToken ct = default)
    {
        string? linkId;
        lock (_lock) linkId = _activeLinkId;
        if (string.IsNullOrWhiteSpace(linkId)) return;
        await PublishStatusIfChangedAsync(linkId, force: true, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string? Error)> HandleCommandAsync(
        string linkId,
        string commandId,
        string commandType,
        string payloadJson,
        CancellationToken ct = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
            var root = doc.RootElement;

            switch (commandType)
            {
                case "ai.conversation.create":
                    return await HandleCreateConversationAsync(linkId, root, ct).ConfigureAwait(false);

                case "ai.conversation.rename":
                    return await HandleRenameConversationAsync(linkId, root, ct).ConfigureAwait(false);

                case "ai.conversation.delete":
                    return await HandleDeleteConversationAsync(linkId, root, ct).ConfigureAwait(false);

                case "ai.conversation.fetch":
                    return await HandleFetchConversationAsync(linkId, commandId, root, ct).ConfigureAwait(false);

                case "ai.prompt.start":
                    return await HandlePromptStartAsync(linkId, root, ct).ConfigureAwait(false);

                case "ai.prompt.cancel":
                    return HandlePromptCancel(root);

                case "ai.permission.resolve":
                    return await HandlePermissionResolveAsync(root).ConfigureAwait(false);

                case "ai.policy.set":
                    return await HandleSetPolicyAsync(linkId, root, ct).ConfigureAwait(false);

                default:
                    return (false, $"Unsupported AI command type: {commandType}");
            }
        }
        catch (JsonException ex)
        {
            return (false, $"Invalid AI command payload JSON: {ex.Message}");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"AI command '{commandType}' failed: {ex.Message}");
            return (false, ex.Message);
        }
    }

    private async Task<(bool Ok, string? Error)> HandleCreateConversationAsync(
        string linkId,
        JsonElement root,
        CancellationToken ct)
    {
        string? title = root.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
            ? tProp.GetString()
            : null;
        string? convId = null;
        if (root.TryGetProperty("conversationId", out var cProp) && cProp.ValueKind == JsonValueKind.String)
            convId = cProp.GetString();
        else if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
            convId = idProp.GetString();

        var conv = await _mobileAiService.CreateConversationAsync(title, origin: "Mobile", conversationId: convId, ct).ConfigureAwait(false);
        await PublishConversationMetadataAsync(linkId, conv, isDeleted: false, ct).ConfigureAwait(false);
        return (true, null);
    }

    private async Task<(bool Ok, string? Error)> HandleRenameConversationAsync(
        string linkId,
        JsonElement root,
        CancellationToken ct)
    {
        string convId = root.TryGetProperty("conversationId", out var cProp) ? cProp.GetString() ?? "" : "";
        string title = root.TryGetProperty("title", out var tProp) ? tProp.GetString() ?? "" : "";

        if (string.IsNullOrWhiteSpace(convId) || string.IsNullOrWhiteSpace(title))
            return (false, "Missing conversationId or title.");

        var updated = await _mobileAiService.RenameConversationAsync(convId, title, ct).ConfigureAwait(false);
        if (updated == null)
            return (false, "Conversation not found.");

        await PublishConversationMetadataAsync(linkId, updated, isDeleted: false, ct).ConfigureAwait(false);
        return (true, null);
    }

    private async Task<(bool Ok, string? Error)> HandleDeleteConversationAsync(
        string linkId,
        JsonElement root,
        CancellationToken ct)
    {
        string convId = root.TryGetProperty("conversationId", out var cProp) ? cProp.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(convId))
            return (false, "Missing conversationId.");

        CancelActiveRunsForConversation(convId);
        await _mobileAiService.SoftDeleteConversationAsync(convId, ct).ConfigureAwait(false);

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var tombstone = new
        {
            id = convId,
            isDeleted = true,
            updatedAtUtcMs = nowMs
        };
        await PutJsonAsync($"{_databaseUrl}/links/{linkId}/ai/conversations/{Uri.EscapeDataString(convId)}.json", tombstone, ct).ConfigureAwait(false);
        return (true, null);
    }

    private async Task<(bool Ok, string? Error)> HandleFetchConversationAsync(
        string linkId,
        string commandId,
        JsonElement root,
        CancellationToken ct)
    {
        string convId = root.TryGetProperty("conversationId", out var cProp) ? cProp.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(convId))
            return (false, "Missing conversationId.");

        string requestId = root.TryGetProperty("requestId", out var rProp) && rProp.ValueKind == JsonValueKind.String
            ? (rProp.GetString() ?? commandId)
            : commandId;
        if (string.IsNullOrWhiteSpace(requestId))
            requestId = Guid.NewGuid().ToString("N");

        int limit = root.TryGetProperty("limit", out var lProp) && lProp.TryGetInt32(out int parsedLimit)
            ? Math.Clamp(parsedLimit, 1, MaxSyncMessages)
            : 100;

        var conv = await _mobileAiService.GetConversationAsync(convId, ct).ConfigureAwait(false);
        if (conv == null)
            return (false, "Conversation not found.");

        var allMessages = await _mobileAiService.GetMessagesAsync(convId, ct).ConfigureAwait(false);
        bool hasMore = allMessages.Count > limit;
        var pageMessages = hasMore ? allMessages.Skip(allMessages.Count - limit).ToList() : allMessages;

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long expiresAtMs = nowMs + 120_000;

        var syncPayload = new
        {
            requestId,
            conversationId = convId,
            hasMore,
            totalCount = allMessages.Count,
            conversation = MapConversationPayload(conv, isDeleted: false),
            messages = pageMessages.Select(m => new
            {
                id = m.Id,
                conversationId = m.ConversationId,
                role = m.Role,
                content = m.Content,
                timestampUtcMs = new DateTimeOffset(DateTime.SpecifyKind(m.TimestampUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                generationStatus = m.GenerationStatus,
                toolActivities = m.ToolActivities?.Select(t => new
                {
                    id = t.Id,
                    messageId = t.MessageId,
                    toolCallId = t.ToolCallId,
                    toolName = t.ToolName,
                    status = t.Status,
                    detail = t.ArgumentsSummary,
                    timestampUtcMs = new DateTimeOffset(DateTime.SpecifyKind(t.TimestampUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
                })
            }),
            createdAtMs = nowMs,
            expiresAtMs
        };

        await PutJsonAsync($"{_databaseUrl}/links/{linkId}/ai/sync/{Uri.EscapeDataString(requestId)}.json", syncPayload, ct).ConfigureAwait(false);
        _syncNodes[BuildSyncNodeKey(linkId, requestId)] = expiresAtMs;
        return (true, null);
    }

    private async Task<(bool Ok, string? Error)> HandlePromptStartAsync(
        string linkId,
        JsonElement root,
        CancellationToken ct)
    {
        string convId = root.TryGetProperty("conversationId", out var cProp) ? cProp.GetString() ?? "" : "";
        string prompt = root.TryGetProperty("prompt", out var pProp) ? pProp.GetString() ?? "" : "";
        string userMsgId = root.TryGetProperty("userMessageId", out var uProp) && uProp.ValueKind == JsonValueKind.String
            ? (uProp.GetString() ?? "")
            : "";
        string assistantMsgId = root.TryGetProperty("assistantMessageId", out var aProp) && aProp.ValueKind == JsonValueKind.String
            ? (aProp.GetString() ?? "")
            : "";

        if (string.IsNullOrWhiteSpace(convId))
            return (false, "Missing conversationId.");
        if (string.IsNullOrWhiteSpace(prompt))
            return (false, "Prompt cannot be empty.");

        if (string.IsNullOrWhiteSpace(userMsgId))
            userMsgId = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(assistantMsgId))
            assistantMsgId = Guid.NewGuid().ToString("N");

        string promptKey = $"{convId}:{assistantMsgId}";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Durable idempotency across Windows restarts: check if assistantMessageId already exists in SQLite
        var existingMessages = await _mobileAiService.GetMessagesAsync(convId, ct).ConfigureAwait(false);
        if (existingMessages.Any(m => string.Equals(m.Id, assistantMsgId, StringComparison.OrdinalIgnoreCase)))
        {
            OrbitLogger.Info(LogCategory, $"Duplicate ai.prompt.start ignored durably via SQLite for '{promptKey}'.");
            return (true, null);
        }

        // Idempotent duplicate prevention: if already active or previously accepted, ack without re-running
        if (!_acceptedPromptKeys.TryAdd(promptKey, nowMs) || _activePrompts.ContainsKey(promptKey))
        {
            OrbitLogger.Info(LogCategory, $"Duplicate ai.prompt.start ignored idempotently for '{promptKey}'.");
            return (true, null);
        }

        PruneOldAcceptedPromptKeys(nowMs);

        // Ensure conversation exists in authoritative Windows SQLite before acknowledging
        var existingConv = await _mobileAiService.GetConversationAsync(convId, ct).ConfigureAwait(false);
        if (existingConv == null)
        {
            string titleSnippet = prompt.Length > 36 ? prompt.Substring(0, 36).Trim() + "..." : prompt.Trim();
            var created = await _mobileAiService.CreateConversationAsync(titleSnippet, origin: "Mobile", conversationId: convId, ct).ConfigureAwait(false);
            await PublishConversationMetadataAsync(linkId, created, isDeleted: false, ct).ConfigureAwait(false);
        }

        CancellationToken serviceToken;
        lock (_lock)
        {
            serviceToken = _cts?.Token ?? CancellationToken.None;
        }

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
        var run = new ActivePromptRun
        {
            ConversationId = convId,
            AssistantMessageId = assistantMsgId,
            Cts = linkedCts
        };

        if (!_activePrompts.TryAdd(promptKey, run))
        {
            linkedCts.Dispose();
            return (true, null);
        }

        // Initialize stream header in Firebase before returning immediate acceptance ack
        await InitializeStreamHeaderAsync(linkId, convId, assistantMsgId, nowMs, ct).ConfigureAwait(false);
        RecordDurableActiveStream(linkId, convId, assistantMsgId, nowMs);

        run.ExecutionTask = Task.Run(() => ExecutePromptStreamAsync(linkId, promptKey, convId, prompt, userMsgId, assistantMsgId, run), CancellationToken.None);
        return (true, null);
    }

    private (bool Ok, string? Error) HandlePromptCancel(JsonElement root)
    {
        string convId = root.TryGetProperty("conversationId", out var cProp) ? cProp.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(convId))
            return (false, "Missing conversationId.");

        CancelActiveRunsForConversation(convId);
        _mobileAiService.CancelActiveGeneration(convId);
        return (true, null);
    }

    private async Task<(bool Ok, string? Error)> HandlePermissionResolveAsync(JsonElement root)
    {
        string requestId = root.TryGetProperty("requestId", out var rProp) ? rProp.GetString() ?? "" : "";
        string optionId = root.TryGetProperty("optionId", out var oProp) ? oProp.GetString() ?? "" : "";

        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(optionId))
            return (false, "Missing requestId or optionId.");

        bool resolved = await _mobileAiService.ResolvePermissionAsync(requestId, optionId).ConfigureAwait(false);
        return resolved ? (true, null) : (false, "Permission request not found or already resolved.");
    }

    private async Task<(bool Ok, string? Error)> HandleSetPolicyAsync(
        string linkId,
        JsonElement root,
        CancellationToken ct)
    {
        string policyStr = root.TryGetProperty("policy", out var pProp) ? pProp.GetString() ?? "" : "";
        if (!Enum.TryParse<MobilePermissionMode>(policyStr, ignoreCase: true, out var mode))
            return (false, "Invalid policy mode.");

        _mobileAiService.PermissionMode = mode;
        await PublishStatusIfChangedAsync(linkId, force: true, ct).ConfigureAwait(false);
        return (true, null);
    }

    private void CancelActiveRunsForConversation(string conversationId)
    {
        foreach (var (_, run) in _activePrompts)
        {
            if (string.Equals(run.ConversationId, conversationId, StringComparison.OrdinalIgnoreCase))
            {
                try { run.Cts.Cancel(); } catch { }
            }
        }
    }

    private async Task ExecutePromptStreamAsync(
        string linkId,
        string promptKey,
        string conversationId,
        string prompt,
        string userMessageId,
        string assistantMessageId,
        ActivePromptRun run)
    {
        string streamBaseUrl = $"{_databaseUrl}/links/{linkId}/ai/streams/{Uri.EscapeDataString(conversationId)}/{Uri.EscapeDataString(assistantMessageId)}";
        long seq = 0;
        string finalState = "completed";

        var chunkBuffer = new StringBuilder();
        var thoughtBuffer = new StringBuilder();
        DateTime? chunkBufferStartUtc = null;
        DateTime? thoughtBufferStartUtc = null;
        var bufferLock = new SemaphoreSlim(1, 1);
        using var flushCts = CancellationTokenSource.CreateLinkedTokenSource(run.Cts.Token);

        async Task WriteEventLockedAsync(MobileAiEvent ev, CancellationToken writeCt)
        {
            seq++;
            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string seqKey = seq.ToString("D6");

            var eventPayload = new
            {
                seq,
                type = ev.Type,
                conversationId = ev.ConversationId,
                messageId = ev.MessageId,
                text = ev.Text,
                toolCallId = ev.ToolCallId,
                toolTitle = ev.ToolTitle,
                toolName = ev.ToolName,
                toolStatus = ev.ToolStatus,
                toolDetail = ev.ToolDetail,
                requestId = ev.RequestId?.ToString(),
                description = ev.Description,
                options = ev.Options?.Select(o => new { optionId = o.OptionId, name = o.Name, kind = o.Kind }),
                error = ev.Error,
                timestampMs = ts
            };

            await PutJsonAsync($"{streamBaseUrl}/events/{seqKey}.json", eventPayload, writeCt).ConfigureAwait(false);
            await PatchJsonAsync($"{streamBaseUrl}.json", new { lastSeq = seq, updatedAtMs = ts }, writeCt).ConfigureAwait(false);
        }

        async Task FlushChunksLockedAsync(CancellationToken writeCt)
        {
            if (chunkBuffer.Length > 0)
            {
                string text = chunkBuffer.ToString();
                chunkBuffer.Clear();
                chunkBufferStartUtc = null;
                await WriteEventLockedAsync(new MobileAiEvent(
                    Type: "chunk",
                    ConversationId: conversationId,
                    MessageId: assistantMessageId,
                    Text: text
                ), writeCt).ConfigureAwait(false);
            }
        }

        async Task FlushThoughtsLockedAsync(CancellationToken writeCt)
        {
            if (thoughtBuffer.Length > 0)
            {
                string text = thoughtBuffer.ToString();
                thoughtBuffer.Clear();
                thoughtBufferStartUtc = null;
                await WriteEventLockedAsync(new MobileAiEvent(
                    Type: "thought",
                    ConversationId: conversationId,
                    MessageId: assistantMessageId,
                    Text: text
                ), writeCt).ConfigureAwait(false);
            }
        }

        // Background timer flushes buffered chunks within _chunkFlushInterval (~175ms)
        var timerTask = Task.Run(async () =>
        {
            while (!flushCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_chunkFlushInterval, flushCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                await bufferLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    var now = DateTime.UtcNow;
                    if (thoughtBuffer.Length > 0 && thoughtBufferStartUtc.HasValue && (now - thoughtBufferStartUtc.Value) >= _chunkFlushInterval)
                    {
                        await FlushThoughtsLockedAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    if (chunkBuffer.Length > 0 && chunkBufferStartUtc.HasValue && (now - chunkBufferStartUtc.Value) >= _chunkFlushInterval)
                    {
                        await FlushChunksLockedAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    OrbitLogger.Warn(LogCategory, $"Periodic chunk flush error: {ex.Message}");
                }
                finally
                {
                    bufferLock.Release();
                }
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var aiEvent in _mobileAiService.StreamPromptAsync(
                conversationId, prompt, userMessageId, assistantMessageId, run.Cts.Token).ConfigureAwait(false))
            {
                await bufferLock.WaitAsync(run.Cts.Token).ConfigureAwait(false);
                try
                {
                    switch (aiEvent.Type)
                    {
                        case "chunk":
                            if (!string.IsNullOrEmpty(aiEvent.Text))
                            {
                                await FlushThoughtsLockedAsync(run.Cts.Token).ConfigureAwait(false);
                                if (chunkBuffer.Length == 0) chunkBufferStartUtc = DateTime.UtcNow;
                                chunkBuffer.Append(aiEvent.Text);

                                if (chunkBuffer.Length >= _chunkBatchThresholdChars ||
                                    chunkBuffer.Length >= MaxChunkBufferChars ||
                                    (chunkBufferStartUtc.HasValue && (DateTime.UtcNow - chunkBufferStartUtc.Value) >= _chunkFlushInterval))
                                {
                                    await FlushChunksLockedAsync(run.Cts.Token).ConfigureAwait(false);
                                }
                            }
                            break;

                        case "thought":
                            if (!string.IsNullOrEmpty(aiEvent.Text))
                            {
                                await FlushChunksLockedAsync(run.Cts.Token).ConfigureAwait(false);
                                if (thoughtBuffer.Length == 0) thoughtBufferStartUtc = DateTime.UtcNow;
                                thoughtBuffer.Append(aiEvent.Text);

                                if (thoughtBuffer.Length >= _chunkBatchThresholdChars ||
                                    thoughtBuffer.Length >= MaxChunkBufferChars ||
                                    (thoughtBufferStartUtc.HasValue && (DateTime.UtcNow - thoughtBufferStartUtc.Value) >= _chunkFlushInterval))
                                {
                                    await FlushThoughtsLockedAsync(run.Cts.Token).ConfigureAwait(false);
                                }
                            }
                            break;

                        default:
                            // Preserve strict ordering: flush any buffered text/thought before emitting structural/terminal events
                            await FlushThoughtsLockedAsync(run.Cts.Token).ConfigureAwait(false);
                            await FlushChunksLockedAsync(run.Cts.Token).ConfigureAwait(false);
                            await WriteEventLockedAsync(aiEvent, run.Cts.Token).ConfigureAwait(false);

                            if (aiEvent.Type == "error") finalState = "failed";
                            else if (aiEvent.Type == "cancelled") finalState = "cancelled";
                            else if (aiEvent.Type == "complete") finalState = "completed";
                            break;
                    }
                }
                finally
                {
                    bufferLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            finalState = "cancelled";
            await bufferLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await FlushThoughtsLockedAsync(CancellationToken.None).ConfigureAwait(false);
                await FlushChunksLockedAsync(CancellationToken.None).ConfigureAwait(false);
                await WriteEventLockedAsync(new MobileAiEvent(
                    Type: "cancelled",
                    ConversationId: conversationId,
                    MessageId: assistantMessageId
                ), CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                bufferLock.Release();
            }
        }
        catch (Exception ex)
        {
            finalState = "failed";
            OrbitLogger.Warn(LogCategory, $"Remote AI stream failed for '{promptKey}': {ex.Message}");
            await bufferLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await FlushThoughtsLockedAsync(CancellationToken.None).ConfigureAwait(false);
                await FlushChunksLockedAsync(CancellationToken.None).ConfigureAwait(false);
                await WriteEventLockedAsync(new MobileAiEvent(
                    Type: "error",
                    ConversationId: conversationId,
                    MessageId: assistantMessageId,
                    Error: ex.Message
                ), CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                bufferLock.Release();
            }
        }
        finally
        {
            flushCts.Cancel();
            try { await timerTask.ConfigureAwait(false); } catch { }

            // Final flush guarantee if stream ended without explicit terminal event
            await bufferLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await FlushThoughtsLockedAsync(CancellationToken.None).ConfigureAwait(false);
                await FlushChunksLockedAsync(CancellationToken.None).ConfigureAwait(false);

                long doneMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await PatchJsonAsync($"{streamBaseUrl}.json", new
                {
                    state = finalState,
                    lastSeq = seq,
                    updatedAtMs = doneMs
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                bufferLock.Release();
            }

            // Refresh conversation metadata (captures auto-title & updated timestamp)
            try
            {
                var conv = await _mobileAiService.GetConversationAsync(conversationId, CancellationToken.None).ConfigureAwait(false);
                if (conv != null)
                {
                    await PublishConversationMetadataAsync(linkId, conv, isDeleted: false, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch { }

            _activePrompts.TryRemove(promptKey, out _);
            RemoveDurableActiveStream(conversationId, assistantMessageId);
            _completedStreams[promptKey] = new CompletedStreamRecord
            {
                LinkId = linkId,
                ConversationId = conversationId,
                AssistantMessageId = assistantMessageId,
                CompletedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };

            run.Cts.Dispose();
            bufferLock.Dispose();
        }
    }

    private async Task InitializeStreamHeaderAsync(
        string linkId,
        string conversationId,
        string assistantMessageId,
        long nowMs,
        CancellationToken ct)
    {
        var header = new
        {
            state = "streaming",
            createdAtMs = nowMs,
            updatedAtMs = nowMs,
            lastSeq = 0L
        };
        string url = $"{_databaseUrl}/links/{linkId}/ai/streams/{Uri.EscapeDataString(conversationId)}/{Uri.EscapeDataString(assistantMessageId)}.json";
        await PutJsonAsync(url, header, ct).ConfigureAwait(false);
    }

    private async Task InitialSyncAndStatusLoopAsync(string linkId, CancellationToken ct)
    {
        try
        {
            await ReconcileStaleStreamsAsync(linkId, ct).ConfigureAwait(false);
            await PublishStatusIfChangedAsync(linkId, force: true, ct).ConfigureAwait(false);

            var conversations = await _mobileAiService.GetConversationsAsync("Mobile", ct).ConfigureAwait(false);
            foreach (var conv in conversations.Take(50))
            {
                if (ct.IsCancellationRequested) break;
                await PublishConversationMetadataAsync(linkId, conv, isDeleted: false, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Initial AI sync error: {ex.Message}");
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_statusPublishInterval, ct).ConfigureAwait(false);
                await PublishStatusIfChangedAsync(linkId, force: false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Periodic AI status publish error: {ex.Message}");
            }
        }
    }

    private async Task PublishStatusIfChangedAsync(string linkId, bool force, CancellationToken ct)
    {
        var status = await _mobileAiService.GetStatusAsync(ct).ConfigureAwait(false);
        string statusKey = $"{status.IsAvailable}|{status.State}|{status.Backend}|{status.PermissionMode}";

        if (!force && string.Equals(_lastPublishedStatusKey, statusKey, StringComparison.Ordinal))
        {
            return;
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var payload = new
        {
            isAvailable = status.IsAvailable,
            state = status.State,
            backend = status.Backend,
            message = status.Message,
            permissionMode = status.PermissionMode,
            updatedAtMs = nowMs
        };

        await PutJsonAsync($"{_databaseUrl}/links/{linkId}/ai/status.json", payload, ct).ConfigureAwait(false);
        _lastPublishedStatusKey = statusKey;
    }

    private async Task PublishConversationMetadataAsync(
        string linkId,
        MobileAiConversation conv,
        bool isDeleted,
        CancellationToken ct)
    {
        string url = $"{_databaseUrl}/links/{linkId}/ai/conversations/{Uri.EscapeDataString(conv.Id)}.json";
        await PutJsonAsync(url, MapConversationPayload(conv, isDeleted), ct).ConfigureAwait(false);
    }

    private static object MapConversationPayload(MobileAiConversation conv, bool isDeleted) => new
    {
        id = conv.Id,
        title = conv.Title,
        backendId = conv.BackendId,
        workspacePath = conv.WorkspacePath,
        createdAtUtcMs = new DateTimeOffset(DateTime.SpecifyKind(conv.CreatedAtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
        updatedAtUtcMs = new DateTimeOffset(DateTime.SpecifyKind(conv.UpdatedAtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
        isPinned = conv.IsPinned,
        isArchived = conv.IsArchived,
        isDeleted,
        origin = conv.Origin
    };

    private async Task CleanupLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                await CleanupExpiredNodesAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"AI stream cleanup error: {ex.Message}");
            }
        }
    }

    internal async Task CleanupExpiredNodesAsync(CancellationToken ct = default)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long retentionMs = (long)_completedStreamRetention.TotalMilliseconds;

        foreach (var (key, rec) in _completedStreams)
        {
            // Never remove if an active run exists for this key
            if (_activePrompts.ContainsKey(key)) continue;

            if (nowMs - rec.CompletedAtMs >= retentionMs)
            {
                string url = $"{_databaseUrl}/links/{rec.LinkId}/ai/streams/{Uri.EscapeDataString(rec.ConversationId)}/{Uri.EscapeDataString(rec.AssistantMessageId)}.json";
                await DeleteAsync(url, ct).ConfigureAwait(false);
                _completedStreams.TryRemove(key, out _);
            }
        }

        foreach (var (syncKey, expiresAtMs) in _syncNodes)
        {
            if (nowMs >= expiresAtMs)
            {
                int sep = syncKey.IndexOf(':');
                if (sep > 0)
                {
                    string linkId = syncKey[..sep];
                    string reqId = syncKey[(sep + 1)..];
                    string url = $"{_databaseUrl}/links/{linkId}/ai/sync/{Uri.EscapeDataString(reqId)}.json";
                    await DeleteAsync(url, ct).ConfigureAwait(false);
                }
                _syncNodes.TryRemove(syncKey, out _);
            }
        }
    }

    internal async Task ReconcileStaleStreamsAsync(string linkId, CancellationToken ct = default)
    {
        var entries = LoadDurableActiveStreams();
        if (entries.Count == 0) return;

        foreach (var entry in entries.Where(e => string.Equals(e.LinkId, linkId, StringComparison.Ordinal)).ToList())
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var msgs = await _mobileAiService.GetMessagesAsync(entry.ConversationId, ct).ConfigureAwait(false);
                var target = msgs.FirstOrDefault(m => string.Equals(m.Id, entry.AssistantMessageId, StringComparison.OrdinalIgnoreCase));

                string resolvedState = string.Equals(target?.GenerationStatus, AiGenerationStatus.Completed, StringComparison.OrdinalIgnoreCase)
                    ? "completed"
                    : "failed";

                string streamUrl = $"{_databaseUrl}/links/{linkId}/ai/streams/{Uri.EscapeDataString(entry.ConversationId)}/{Uri.EscapeDataString(entry.AssistantMessageId)}.json";
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await PatchJsonAsync(streamUrl, new { state = resolvedState, updatedAtMs = nowMs }, ct).ConfigureAwait(false);
                RemoveDurableActiveStream(entry.ConversationId, entry.AssistantMessageId);
                OrbitLogger.Info(LogCategory, $"Reconciled stale stream '{entry.ConversationId}:{entry.AssistantMessageId}' -> '{resolvedState}'.");
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Failed reconciling stale stream '{entry.ConversationId}:{entry.AssistantMessageId}': {ex.Message}");
            }
        }
    }

    private List<DurableActiveStreamEntry> LoadDurableActiveStreams()
    {
        lock (_stateFileLock)
        {
            try
            {
                if (!File.Exists(_activeStreamStatePath)) return new List<DurableActiveStreamEntry>();
                string json = File.ReadAllText(_activeStreamStatePath);
                return JsonSerializer.Deserialize<List<DurableActiveStreamEntry>>(json) ?? new List<DurableActiveStreamEntry>();
            }
            catch
            {
                return new List<DurableActiveStreamEntry>();
            }
        }
    }

    private void RecordDurableActiveStream(string linkId, string conversationId, string assistantMessageId, long startedAtMs)
    {
        lock (_stateFileLock)
        {
            try
            {
                var list = LoadDurableActiveStreams();
                if (!list.Any(e => e.ConversationId == conversationId && e.AssistantMessageId == assistantMessageId))
                {
                    list.Add(new DurableActiveStreamEntry
                    {
                        LinkId = linkId,
                        ConversationId = conversationId,
                        AssistantMessageId = assistantMessageId,
                        StartedAtMs = startedAtMs
                    });
                    SaveDurableActiveStreamsLocked(list);
                }
            }
            catch { }
        }
    }

    private void RemoveDurableActiveStream(string conversationId, string assistantMessageId)
    {
        lock (_stateFileLock)
        {
            try
            {
                var list = LoadDurableActiveStreams();
                int removed = list.RemoveAll(e => e.ConversationId == conversationId && e.AssistantMessageId == assistantMessageId);
                if (removed > 0)
                {
                    SaveDurableActiveStreamsLocked(list);
                }
            }
            catch { }
        }
    }

    private void SaveDurableActiveStreamsLocked(List<DurableActiveStreamEntry> list)
    {
        string? dir = Path.GetDirectoryName(_activeStreamStatePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_activeStreamStatePath, JsonSerializer.Serialize(list));
    }

    private void PruneOldAcceptedPromptKeys(long nowMs)
    {
        if (_acceptedPromptKeys.Count < 512) return;
        foreach (var (k, ts) in _acceptedPromptKeys)
        {
            if (nowMs - ts > 300_000 && !_activePrompts.ContainsKey(k))
            {
                _acceptedPromptKeys.TryRemove(k, out _);
            }
        }
    }

    private static string BuildSyncNodeKey(string linkId, string requestId) => $"{linkId}:{requestId}";

    private async Task PutJsonAsync(string baseUrl, object payload, CancellationToken ct)
    {
        string? idToken = await _authService.GetValidIdTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(idToken)) return;

        string url = $"{baseUrl}?auth={Uri.EscapeDataString(idToken)}";
        using var req = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            OrbitLogger.Warn(LogCategory, $"Firebase PUT failed ({baseUrl}): HTTP {(int)resp.StatusCode}");
        }
    }

    private async Task PatchJsonAsync(string baseUrl, object payload, CancellationToken ct)
    {
        string? idToken = await _authService.GetValidIdTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(idToken)) return;

        string url = $"{baseUrl}?auth={Uri.EscapeDataString(idToken)}";
        using var req = new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            OrbitLogger.Warn(LogCategory, $"Firebase PATCH failed ({baseUrl}): HTTP {(int)resp.StatusCode}");
        }
    }

    private async Task DeleteAsync(string baseUrl, CancellationToken ct)
    {
        string? idToken = await _authService.GetValidIdTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(idToken)) return;

        string url = $"{baseUrl}?auth={Uri.EscapeDataString(idToken)}";
        using var req = new HttpRequestMessage(HttpMethod.Delete, url);
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            OrbitLogger.Warn(LogCategory, $"Firebase DELETE failed ({baseUrl}): HTTP {(int)resp.StatusCode}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
