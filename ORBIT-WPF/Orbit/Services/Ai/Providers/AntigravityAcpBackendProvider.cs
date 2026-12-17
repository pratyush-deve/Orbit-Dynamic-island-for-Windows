using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Services.Ai.Acp;
using Orbit.Services.Ai.Acp.Models;
using Orbit.Services.DesktopAwareness;
using Orbit.Services.DesktopInteraction;

namespace Orbit.Services.Ai.Providers;

/// <summary>
/// AI Backend Provider for Google Antigravity via the Agent Client Protocol (ACP) over stdio.
/// Manages persistent ACP daemon lifecycle, session creation, multi-turn prompt streaming,
/// tool status observation, and interactive user permissions.
/// </summary>
public sealed class AntigravityAcpBackendProvider : IAiBackendProvider
{
    private const string LogCategory = "ANTIGRAVITY_ACP";

    public const string ProviderId = "antigravity-acp";

    private readonly AcpProcessManager _processManager;
    private readonly IDesktopAwarenessToolProvider? _desktopToolProvider;
    private readonly IDesktopInteractionToolProvider? _interactionToolProvider;
    private readonly ConcurrentDictionary<string, Channel<AiResponseChunk>> _activeStreams = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _sessionCts = new();
    private readonly ConcurrentDictionary<string, string> _conversationToAcpSession = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _initLock = new();

    private AcpJsonRpcClient? _rpcClient;
    private AiBackendStatus _currentStatus;
    private bool _isInitialized;
    private bool _disposed;

    /// <summary>
    /// Event raised when the backend operational status changes.
    /// </summary>
    public event Action<AiBackendStatus>? StatusChanged;

    /// <summary>
    /// Event invoked when an ACP tool requires user confirmation.
    /// UI layers (AiAgentMonitorView) subscribe to display interactive permission prompts.
    /// Returns the selected optionId.
    /// </summary>
    public event Func<AcpPermissionRequest, Task<string>>? PermissionRequested;

    /// <summary>
    /// Event invoked when an ACP tool requires mobile confirmation or auto-approval.
    /// MobileAiService subscribes to evaluate mobile-originated requests according to its mobile safety profile.
    /// Returns the selected optionId.
    /// </summary>
    public event Func<AcpPermissionRequest, Task<string>>? MobilePermissionRequested;

    private readonly ConcurrentDictionary<string, AcpSessionMetadata> _sessionMetadata = new(StringComparer.OrdinalIgnoreCase);

    public AiBackendInfo Info { get; } = new(
        BackendId: ProviderId,
        DisplayName: "Google Antigravity",
        Description: "Multi-agent coding intelligence running via official Antigravity ACP stdio.",
        SupportsStreaming: true,
        RequiresProject: false
    );

    public AntigravityAcpBackendProvider(
        AcpProcessManager? processManager = null,
        IDesktopAwarenessToolProvider? desktopToolProvider = null,
        IDesktopInteractionToolProvider? interactionToolProvider = null)
    {
        _processManager = processManager ?? new AcpProcessManager();
        _desktopToolProvider = desktopToolProvider;
        _interactionToolProvider = interactionToolProvider;

        _currentStatus = new AiBackendStatus(
            AiBackendState.Uninitialized,
            IsAvailable: false,
            Message: "Antigravity ACP provider created."
        );
    }

    public AiBackendStatus GetStatus()
    {
        lock (_initLock)
        {
            return _currentStatus;
        }
    }

    private void SetStatus(AiBackendStatus status)
    {
        lock (_initLock)
        {
            _currentStatus = status;
        }
        StatusChanged?.Invoke(status);
    }

    public async Task<AiBackendStatus> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        string? exe = _processManager.CliPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            var offlineStatus = new AiBackendStatus(
                AiBackendState.Offline,
                IsAvailable: false,
                Message: "Antigravity CLI (agy.exe) not found. Run 'agy acp --login' to configure."
            );
            SetStatus(offlineStatus);
            return offlineStatus;
        }

        if (_isInitialized && _processManager.IsRunning && _rpcClient != null)
        {
            return GetStatus();
        }

        try
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var errStatus = new AiBackendStatus(
                AiBackendState.Error,
                IsAvailable: false,
                Message: $"Antigravity initialization failed: {ex.Message}"
            );
            SetStatus(errStatus);
            return errStatus;
        }

        return GetStatus();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_isInitialized && _processManager.IsRunning && _rpcClient != null)
        {
            return;
        }

        SetStatus(new AiBackendStatus(AiBackendState.Initializing, false, "Connecting to Antigravity ACP..."));

        await Task.Run(async () =>
        {
            lock (_initLock)
            {
                if (_isInitialized && _processManager.IsRunning && _rpcClient != null) return;

                var (stdIn, stdOut, _) = _processManager.StartProcess();
                _rpcClient?.Dispose();
                _rpcClient = new AcpJsonRpcClient(stdIn, stdOut);
                _rpcClient.NotificationReceived += OnAcpNotificationReceived;
                _rpcClient.PermissionRequested += OnAcpPermissionRequested;
                _rpcClient.TransportError += OnAcpTransportError;
            }

            // Perform ACP Handshake
            var initResp = await _rpcClient!.SendRequestAsync("initialize", new { protocolVersion = 1 }, cancellationToken).ConfigureAwait(false);
            if (initResp.Error != null)
            {
                throw new InvalidOperationException($"ACP initialize failed: {initResp.Error.Message}");
            }

            await _rpcClient.SendNotificationAsync("initialized", null, cancellationToken).ConfigureAwait(false);

            lock (_initLock)
            {
                _isInitialized = true;
            }

            SetStatus(new AiBackendStatus(
                AiBackendState.Ready,
                IsAvailable: true,
                Message: "Connected to Antigravity ACP."
            ));

            OrbitLogger.Info(LogCategory, "Antigravity ACP Handshake successfully established.");
        }, cancellationToken).ConfigureAwait(false);
    }

    private void OnAcpNotificationReceived(string method, JsonElement @params)
    {
        if (!method.Equals("session/update", StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            string sessionId = @params.TryGetProperty("sessionId", out var sId) ? sId.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(sessionId) || !_activeStreams.TryGetValue(sessionId, out var channel))
            {
                return;
            }

            if (!@params.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string updateType = update.TryGetProperty("sessionUpdate", out var su) ? su.GetString() ?? "" : "";

            switch (updateType)
            {
                case "agent_message_chunk":
                    if (update.TryGetProperty("content", out var cObj) && cObj.TryGetProperty("text", out var tProp))
                    {
                        string text = tProp.GetString() ?? "";
                        channel.Writer.TryWrite(new AiResponseChunk(text, AiChunkKind.Text));
                    }
                    break;

                case "agent_thought_chunk":
                    if (update.TryGetProperty("content", out var thObj) && thObj.TryGetProperty("text", out var thProp))
                    {
                        string thought = thProp.GetString() ?? "";
                        channel.Writer.TryWrite(new AiResponseChunk(thought, AiChunkKind.Thought));
                    }
                    break;

                case "tool_call":
                case "tool_call_update":
                    string toolName = update.TryGetProperty("toolName", out var tn) ? tn.GetString() ?? "Tool" : "Tool";
                    string status = update.TryGetProperty("status", out var st) ? st.GetString() ?? "running" : "running";
                    channel.Writer.TryWrite(new AiResponseChunk($"⚡ [{toolName}] {status}", AiChunkKind.ToolCall, Detail: update.ToString()));
                    break;

                case "session_info_update":
                case "available_commands_update":
                case "usage_update":
                    // Informational events - do not clutter text stream
                    break;
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error dispatching ACP notification: {ex.Message}");
        }
    }

    private async Task<string> OnAcpPermissionRequested(AcpPermissionRequest request)
    {
        string origin = "Desktop";
        if (!string.IsNullOrEmpty(request.SessionId) &&
            _sessionMetadata.TryGetValue(request.SessionId, out var meta) &&
            !string.IsNullOrEmpty(meta.Origin))
        {
            origin = meta.Origin;
        }

        if (origin.Equals("Mobile", StringComparison.OrdinalIgnoreCase))
        {
            if (MobilePermissionRequested != null)
            {
                try
                {
                    return await MobilePermissionRequested.Invoke(request).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OrbitLogger.Warn(LogCategory, $"Mobile permission delegate threw exception: {ex.Message}");
                }
            }
        }
        else
        {
            // Desktop session: only invoke Desktop UI handler
            if (PermissionRequested != null)
            {
                try
                {
                    return await PermissionRequested.Invoke(request).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OrbitLogger.Warn(LogCategory, $"Desktop UI permission delegate threw exception: {ex.Message}");
                }
            }
        }

        // Safe rejection fallback: find explicit deny option
        return FindDenyOption(request);
    }

    private static string FindDenyOption(AcpPermissionRequest request)
    {
        foreach (var opt in request.Options)
        {
            if (opt.OptionId.Equals("deny", StringComparison.OrdinalIgnoreCase) ||
                (opt.Kind != null && (opt.Kind.Contains("reject") || opt.Kind.Contains("deny") || opt.Kind.Contains("cancel"))))
            {
                return opt.OptionId;
            }
        }

        return string.Empty;
    }

    private void OnAcpTransportError(Exception ex)
    {
        lock (_initLock)
        {
            _isInitialized = false;
        }
        SetStatus(new AiBackendStatus(
            AiBackendState.Error,
            IsAvailable: false,
            Message: $"ACP connection lost: {ex.Message}"
        ));

        foreach (var kvp in _activeStreams)
        {
            kvp.Value.Writer.TryComplete(ex);
        }
    }

    /// <summary>
    /// Creates a new ACP session with optional workspace directory and caller origin.
    /// </summary>
    public async Task<string> CreateSessionAsync(string? workspacePath = null, string origin = "Desktop", CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        string cwd = workspacePath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var resp = await _rpcClient!.SendRequestAsync("session/new", new { cwd }, cancellationToken).ConfigureAwait(false);

        if (resp.Error != null)
        {
            throw new InvalidOperationException($"ACP session/new failed: {resp.Error.Message}");
        }

        if (resp.Result.HasValue && resp.Result.Value.TryGetProperty("sessionId", out var sidProp))
        {
            string sid = sidProp.GetString() ?? throw new InvalidOperationException("Session ID was null in ACP response.");
            _sessionMetadata[sid] = new AcpSessionMetadata(sid, null, origin);
            return sid;
        }

        throw new InvalidOperationException("Session creation returned unexpected schema.");
    }

    /// <summary>
    /// Closes an ACP session cleanly without terminating the background ACP process.
    /// </summary>
    public async Task CloseSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(sessionId) || _rpcClient == null) return;

        try
        {
            CancelSession(sessionId);
            await _rpcClient.SendRequestAsync("session/close", new { sessionId }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error closing ACP session {sessionId}: {ex.Message}");
        }
        finally
        {
            _activeStreams.TryRemove(sessionId, out _);
            _sessionCts.TryRemove(sessionId, out _);
            _sessionMetadata.TryRemove(sessionId, out _);
        }
    }

    public async IAsyncEnumerable<AiResponseChunk> StreamChatAsync(
        IEnumerable<AiChatMessage> messages,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var chunk in StreamChatAsync(messages, origin: "Desktop", cancellationToken).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    public async IAsyncEnumerable<AiResponseChunk> StreamChatAsync(
        IEnumerable<AiChatMessage> messages,
        string origin,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var messageList = messages.ToList();
        if (messageList.Count == 0) yield break;

        // Extract conversation ID if present
        string? conversationId = messageList.FirstOrDefault(m => !string.IsNullOrEmpty(m.ConversationId))?.ConversationId;

        // Find the latest user prompt
        int lastUserIndex = -1;
        for (int i = messageList.Count - 1; i >= 0; i--)
        {
            if (messageList[i].Role.Equals("user", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(messageList[i].Content))
            {
                lastUserIndex = i;
                break;
            }
        }

        if (lastUserIndex < 0) yield break;

        string promptText = messageList[lastUserIndex].Content;

        // Extract prior turns for hydration if starting a new ACP session
        var priorMessages = new List<AiChatMessage>();
        for (int i = 0; i < lastUserIndex; i++)
        {
            if (!string.IsNullOrWhiteSpace(messageList[i].Content) &&
                !messageList[i].Role.Equals("system", StringComparison.OrdinalIgnoreCase))
            {
                priorMessages.Add(messageList[i]);
            }
        }

        // Determine ACP session: reuse live session if available; otherwise create new session
        string sessionId;
        bool isReusingLiveSession = false;

        if (!string.IsNullOrEmpty(conversationId) &&
            _conversationToAcpSession.TryGetValue(conversationId, out var existingSessionId) &&
            _processManager.IsRunning)
        {
            sessionId = existingSessionId;
            isReusingLiveSession = true;
            _sessionMetadata[sessionId] = new AcpSessionMetadata(sessionId, conversationId, origin);
            OrbitLogger.Info(LogCategory, $"Reusing live ACP session '{sessionId}' for conversation '{conversationId}' (Origin: {origin}).");
        }
        else
        {
            sessionId = await CreateSessionAsync(null, origin, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(conversationId))
            {
                _conversationToAcpSession[conversationId] = sessionId;
            }
            _sessionMetadata[sessionId] = new AcpSessionMetadata(sessionId, conversationId, origin);
            OrbitLogger.Info(LogCategory, $"Created new ACP session '{sessionId}' for conversation '{conversationId ?? "ephemeral"}' (Origin: {origin}).");
        }

        // Construct prompt payload: if new session and prior history exists, format structured hydration preamble
        string finalPromptPayload = promptText;
        if (!isReusingLiveSession && priorMessages.Count > 0)
        {
            finalPromptPayload = FormatHydratedPrompt(priorMessages, promptText);
            OrbitLogger.Info(LogCategory, $"Hydrated new ACP session with {priorMessages.Count} prior turn(s).");
        }

        if (!isReusingLiveSession && (_desktopToolProvider != null || _interactionToolProvider != null))
        {
            var sb = new System.Text.StringBuilder();
            if (_desktopToolProvider != null) sb.AppendLine(_desktopToolProvider.BuildSystemPromptInstruction());
            if (_interactionToolProvider != null) sb.AppendLine(_interactionToolProvider.BuildSystemPromptInstruction());
            sb.Append(finalPromptPayload);
            finalPromptPayload = sb.ToString();
        }

        var channel = Channel.CreateUnbounded<AiResponseChunk>(new UnboundedChannelOptions
        {
            SingleWriter = false,
            SingleReader = true
        });

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _sessionCts[sessionId] = linkedCts;

        _ = Task.Run(async () =>
        {
            try
            {
                const int maxToolRounds = 8;
                bool hasTools = _desktopToolProvider != null || _interactionToolProvider != null;
                object[] currentPromptBlocks = [new { type = "text", text = finalPromptPayload }];

                for (int round = 0; round <= maxToolRounds; round++)
                {
                    var turnChannel = Channel.CreateUnbounded<AiResponseChunk>(new UnboundedChannelOptions
                    {
                        SingleWriter = false,
                        SingleReader = true
                    });
                    _activeStreams[sessionId] = turnChannel;

                    var turnText = new System.Text.StringBuilder();
                    bool decidedPassthrough = !hasTools || round == maxToolRounds;
                    var bufferedTextChunks = new List<AiResponseChunk>();

                    var promptTask = _rpcClient!.SendRequestAsync(
                        "session/prompt",
                        new { sessionId, prompt = currentPromptBlocks },
                        linkedCts.Token);

                    _ = promptTask.ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            turnChannel.Writer.TryComplete(t.Exception?.GetBaseException());
                        }
                        else if (t.IsCanceled)
                        {
                            turnChannel.Writer.TryComplete();
                        }
                        else
                        {
                            var resp = t.Result;
                            if (resp.Error != null)
                            {
                                turnChannel.Writer.TryWrite(new AiResponseChunk(resp.Error.Message, AiChunkKind.Error));
                            }
                            turnChannel.Writer.TryComplete();
                        }
                    }, TaskScheduler.Default);

                    await foreach (var chunk in turnChannel.Reader.ReadAllAsync(linkedCts.Token).ConfigureAwait(false))
                    {
                        if (chunk.Kind == AiChunkKind.Text && !decidedPassthrough)
                        {
                            turnText.Append(chunk.Content);
                            bufferedTextChunks.Add(chunk);

                            string trimmed = turnText.ToString().TrimStart();
                            if (trimmed.Length > 0 && !trimmed.StartsWith('{'))
                            {
                                decidedPassthrough = true;
                                foreach (var buffered in bufferedTextChunks)
                                {
                                    channel.Writer.TryWrite(buffered);
                                }
                                bufferedTextChunks.Clear();
                            }
                        }
                        else
                        {
                            channel.Writer.TryWrite(chunk);
                        }
                    }

                    if (!decidedPassthrough &&
                        hasTools &&
                        TryParseOrbitToolCall(turnText.ToString(), out string toolName, out JsonElement? toolArgs))
                    {
                        bool isInteraction = _interactionToolProvider?.IsAllowedTool(toolName) == true;
                        string activityTitle = isInteraction ? "Executing desktop action" : "Inspecting desktop";
                        string toolCallId = Guid.NewGuid().ToString("N");
                        string runningDetail = JsonSerializer.Serialize(new
                        {
                            toolCallId,
                            toolName,
                            title = activityTitle,
                            status = "running",
                            args = toolArgs
                        });
                        channel.Writer.TryWrite(new AiResponseChunk($"⚡ [{activityTitle}] running", AiChunkKind.ToolCall, Detail: runningDetail));

                        DesktopAwarenessToolResult toolResult;
                        if (isInteraction && _interactionToolProvider != null)
                        {
                            toolResult = await _interactionToolProvider.InvokeAsync(toolName, toolArgs, linkedCts.Token).ConfigureAwait(false);
                        }
                        else if (_desktopToolProvider != null)
                        {
                            toolResult = await _desktopToolProvider.InvokeAsync(toolName, toolArgs, linkedCts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            toolResult = new DesktopAwarenessToolResult(toolName, false, ErrorMessage: "Tool provider unavailable.");
                        }

                        string doneStatus = toolResult.Success ? "completed" : "failed";
                        string doneDetail = JsonSerializer.Serialize(new
                        {
                            toolCallId,
                            toolName,
                            title = activityTitle,
                            status = doneStatus
                        });
                        channel.Writer.TryWrite(new AiResponseChunk($"⚡ [{activityTitle}] {doneStatus}", AiChunkKind.ToolCall, Detail: doneDetail));

                        currentPromptBlocks = BuildToolResultPromptBlocks(toolResult);
                        continue;
                    }

                    // Not a tool call (or max rounds reached): flush any buffered text and finish.
                    foreach (var buffered in bufferedTextChunks)
                    {
                        channel.Writer.TryWrite(buffered);
                    }
                    break;
                }

                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryWrite(new AiResponseChunk(ex.Message, AiChunkKind.Error));
                channel.Writer.TryComplete(ex);
            }
            finally
            {
                _activeStreams.TryRemove(sessionId, out _);
                _sessionCts.TryRemove(sessionId, out _);
                linkedCts.Dispose();
            }
        }, linkedCts.Token);

        while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (channel.Reader.TryRead(out var chunk))
            {
                yield return chunk;
            }
        }
    }

    internal static bool TryParseOrbitToolCall(string rawText, out string toolName, out JsonElement? arguments)
    {
        toolName = string.Empty;
        arguments = null;
        if (string.IsNullOrWhiteSpace(rawText)) return false;

        string trimmed = rawText.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = trimmed.IndexOf('\n');
            int lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline > 0 && lastFence > firstNewline)
            {
                trimmed = trimmed.Substring(firstNewline + 1, lastFence - firstNewline - 1).Trim();
            }
        }

        if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}')) return false;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (!doc.RootElement.TryGetProperty("orbit_tool_call", out var callObj) ||
                callObj.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!callObj.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            toolName = nameProp.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(toolName)) return false;

            if (callObj.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.Object)
            {
                arguments = argsProp.Clone();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static object[] BuildToolResultPromptBlocks(DesktopAwarenessToolResult result)
    {
        string resultJson = JsonSerializer.Serialize(result);
        var blocks = new List<object>
        {
            new
            {
                type = "text",
                text = $"[ORBIT_TOOL_RESULT:{result.ToolName}]\n{resultJson}\nNow answer the user's request based strictly on this observed desktop information."
            }
        };

        if (result.Success && result.Screenshot != null && result.Screenshot.ImageBytes.Length > 0)
        {
            string mimeType = result.Screenshot.Format.Equals("jpeg", StringComparison.OrdinalIgnoreCase)
                ? "image/jpeg"
                : "image/png";
            blocks.Add(new
            {
                type = "image",
                data = Convert.ToBase64String(result.Screenshot.ImageBytes),
                mimeType
            });
        }

        return blocks.ToArray();
    }

    public void CancelActiveGeneration()
    {
        foreach (var kvp in _sessionCts)
        {
            try { kvp.Value.Cancel(); } catch { }
        }
    }

    public void CancelConversation(string conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return;
        if (_conversationToAcpSession.TryGetValue(conversationId, out var sessionId))
        {
            CancelSession(sessionId);
        }
    }

    public void CancelSession(string sessionId)
    {
        if (_sessionCts.TryGetValue(sessionId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
    }

    public bool HasActiveSession(string conversationId)
    {
        return !string.IsNullOrEmpty(conversationId) && _conversationToAcpSession.ContainsKey(conversationId);
    }

    public string? GetAcpSessionId(string conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return null;
        return _conversationToAcpSession.TryGetValue(conversationId, out var sId) ? sId : null;
    }

    public async Task CloseConversationSessionAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(conversationId)) return;
        if (_conversationToAcpSession.TryRemove(conversationId, out var sessionId))
        {
            await CloseSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
    }

    public static string FormatHydratedPrompt(IReadOnlyList<AiChatMessage> priorMessages, string promptText)
    {
        if (priorMessages == null || priorMessages.Count == 0) return promptText;
        int skipCount = Math.Max(0, priorMessages.Count - 10);
        var contextSlice = priorMessages.Skip(skipCount).ToList();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[Prior Conversation Context]");
        foreach (var pm in contextSlice)
        {
            string sender = pm.Role.Equals("user", StringComparison.OrdinalIgnoreCase) ? "User" : "Assistant";
            sb.AppendLine($"{sender}: {pm.Content}");
        }
        sb.AppendLine("[Current User Request]");
        sb.Append(promptText);
        return sb.ToString();
    }

    public static string FormatHydratedPrompt(IReadOnlyList<Orbit.Services.Ai.Persistence.AiMessageEntity> priorMessages, string promptText)
    {
        if (priorMessages == null || priorMessages.Count == 0) return promptText;
        int skipCount = Math.Max(0, priorMessages.Count - 10);
        var contextSlice = priorMessages.Skip(skipCount).ToList();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[Prior Conversation Context]");
        foreach (var pm in contextSlice)
        {
            string sender = pm.Role.Equals("user", StringComparison.OrdinalIgnoreCase) ? "User" : "Assistant";
            sb.AppendLine($"{sender}: {pm.Content}");
        }
        sb.AppendLine("[Current User Request]");
        sb.Append(promptText);
        return sb.ToString();
    }

    public void SetSessionForConversation(string conversationId, string sessionId)
    {
        _conversationToAcpSession[conversationId] = sessionId;
    }

    public string? GetSessionForConversation(string conversationId)
    {
        _conversationToAcpSession.TryGetValue(conversationId, out var sid);
        return sid;
    }

    public AcpSessionMetadata? GetSessionMetadata(string sessionId)
    {
        return _sessionMetadata.TryGetValue(sessionId, out var meta) ? meta : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelActiveGeneration();
        _rpcClient?.Dispose();
        _processManager.Dispose();
    }
}

/// <summary>
/// Origin and conversation tracking metadata for ACP sessions.
/// Guarantees strict isolation between Windows Desktop and Mobile sessions and permissions.
/// </summary>
public sealed record AcpSessionMetadata(string SessionId, string? ConversationId, string Origin);
