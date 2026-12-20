using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    private readonly IDesktopAwarenessService? _desktopAwarenessService;
    private readonly ConcurrentDictionary<string, Channel<AiResponseChunk>> _activeStreams = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _sessionCts = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _conversationToAcpSession = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _initLock = new();

    private AcpJsonRpcClient? _rpcClient;
    private AiBackendStatus _currentStatus;
    private bool _isInitialized;
    private bool _disposed;
    private bool _stderrSubscribed;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private static readonly Regex LaunchIntentRegex = new(
        @"^(?:(?:hey|hi|orbit|okay|ok|so|just|please|can\s+you|could\s+you|would\s+you)\s+)*(?:open|launch|start|switch\s+to|focus|go\s+to)\s+(?:up\s+)?(?:the\s+|my\s+)?([a-z0-9][a-z0-9\s\.\-]{0,32}?)(?:\s+(?:and|then|to|for|search|find|message|send|type|write|draw|sketch|paint|play|check|call|close|please)\b|[,.!?]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PureTextQuestionRegex = new(
        @"^(?:(?:hey|hi|orbit|okay|ok|please|can\s+you|could\s+you|would\s+you)\s+)*(?:explain\b|what\s+(?:is|are|was|were)\b|define\b|summarize\b|summarise\b|difference\s+between\b|compare\b|how\s+does\b|why\s+(?:does|do|did|is|are|was|were)\b|who\s+(?:is|was|are)\b|when\s+(?:was|did|is)\b|tell\s+me\s+about\b|give\s+me\s+(?:an?\s+)?(?:example|summary|overview|explanation|definition)\b|write\s+(?:a|an|me\s+a)\s+(?:short\s+)?(?:essay|email|letter|poem|story|regex|function|class|script|summary|bio|paragraph)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DesktopOrVisualCueRegex = new(
        @"\b(screen|screenshot|window|desktop|display|monitor|visible|click|tap|press|scroll|swipe|hover|drag|drop|move|cursor|mouse|keyboard|type|write|enter|shortcut|draw|sketch|paint|color|colour|fill|circle|box|line|arrow|highlight|label|annotate|overlay|open|launch|start|run|close|exit|minimize|maximize|switch|focus|whatsapp|chrome|edge|browser|notepad|calculator|camera|settings|folder|explorer|search|find|message|send|chat|reply|post|look\s+at|show\s+me|what'?s\s+on|on\s+my|this\s+(?:screen|page|window|error|button|image|photo|app|dialog|popup|tab|box|chart|code|ui))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, string[]> AppProcessAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vs code"] = new[] { "code", "visual studio code" },
        ["vscode"] = new[] { "code", "visual studio code" },
        ["visual studio code"] = new[] { "code", "visual studio code" },
        ["paint"] = new[] { "mspaint", "paint" },
        ["ms paint"] = new[] { "mspaint", "paint" },
        ["edge"] = new[] { "msedge", "microsoft edge" },
        ["microsoft edge"] = new[] { "msedge", "microsoft edge" },
        ["chrome"] = new[] { "chrome", "google chrome" },
        ["google chrome"] = new[] { "chrome", "google chrome" },
        ["word"] = new[] { "winword", "word" },
        ["excel"] = new[] { "excel" },
        ["powerpoint"] = new[] { "powerpnt", "powerpoint" },
        ["teams"] = new[] { "ms-teams", "teams" },
        ["whatsapp"] = new[] { "whatsapp" },
        ["terminal"] = new[] { "windowsterminal", "wt", "cmd", "powershell" },
        ["file explorer"] = new[] { "explorer" }
    };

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
        IDesktopInteractionToolProvider? interactionToolProvider = null,
        IDesktopAwarenessService? desktopAwarenessService = null)
    {
        _processManager = processManager ?? new AcpProcessManager();
        _desktopToolProvider = desktopToolProvider;
        _interactionToolProvider = interactionToolProvider;
        _desktopAwarenessService = desktopAwarenessService;

        if (!_stderrSubscribed)
        {
            _processManager.StderrLineReceived += OnAcpStderrLineReceived;
            _stderrSubscribed = true;
        }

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
        var sw = Stopwatch.StartNew();
        var resp = await _rpcClient!.SendRequestAsync("session/new", new { cwd }, cancellationToken).ConfigureAwait(false);
        sw.Stop();
        OrbitLogger.Info(LogCategory, $"ACP session/new completed in {sw.ElapsedMilliseconds}ms (Origin: {origin}).");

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
            var sessionLock = _sessionLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
            bool lockAcquired = false;
            try
            {
                await sessionLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                lockAcquired = true;
                _sessionCts[sessionId] = linkedCts;

                const int maxToolRounds = 16;
                bool hasTools = _desktopToolProvider != null || _interactionToolProvider != null;
                var seenRequestIds = new HashSet<string>(StringComparer.Ordinal);
                string? lastImageHash = null;

                DesktopObservation? initialObservation = null;
                bool captureInitialObs = hasTools && _desktopAwarenessService != null &&
                                         ShouldCaptureInitialObservation(promptText, TryGetForegroundWindowDescriptor);

                if (hasTools && _desktopAwarenessService != null && !captureInitialObs)
                {
                    OrbitLogger.Info(LogCategory, "Deferred Round-0 screenshot/UIA observation (pure Q&A or target app not in foreground).");
                }
                else if (captureInitialObs && _desktopAwarenessService != null)
                {
                    try
                    {
                        var obsSw = Stopwatch.StartNew();
                        initialObservation = await _desktopAwarenessService
                            .CaptureObservationAsync(allowCachedFrame: true, linkedCts.Token)
                            .ConfigureAwait(false);
                        obsSw.Stop();
                        double kb = initialObservation.Screenshot != null ? initialObservation.Screenshot.ImageBytes.Length / 1024.0 : 0.0;
                        OrbitLogger.Info(LogCategory, $"Initial observation completed in {obsSw.ElapsedMilliseconds}ms (JPEG={kb:F1}KB).");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        OrbitLogger.Warn(LogCategory, $"Initial desktop observation failed: {ex.Message}");
                    }
                }

                object[] currentPromptBlocks = BuildInitialPromptBlocks(finalPromptPayload, initialObservation, ref lastImageHash);

                for (int round = 0; round <= maxToolRounds; round++)
                {
                    var turnChannel = Channel.CreateUnbounded<AiResponseChunk>(new UnboundedChannelOptions
                    {
                        SingleWriter = false,
                        SingleReader = true
                    });
                    _activeStreams[sessionId] = turnChannel;

                    bool allowToolCapture = hasTools && round < maxToolRounds;
                    var accumulator = allowToolCapture
                        ? new OrbitToolCallStreamAccumulator(seenRequestIds)
                        : null;
                    bool streamErrored = false;

                    var roundSw = Stopwatch.StartNew();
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
                        if (chunk.Kind == AiChunkKind.Error)
                        {
                            streamErrored = true;
                            channel.Writer.TryWrite(chunk);
                            continue;
                        }

                        if (chunk.Kind == AiChunkKind.Text && accumulator != null)
                        {
                            foreach (string safeText in accumulator.AppendDelta(chunk.Content))
                            {
                                channel.Writer.TryWrite(new AiResponseChunk(safeText, AiChunkKind.Text));
                            }
                        }
                        else
                        {
                            channel.Writer.TryWrite(chunk);
                        }
                    }

                    roundSw.Stop();
                    OrbitLogger.Info(LogCategory, $"ACP session/prompt round {round} finished in {roundSw.ElapsedMilliseconds}ms (errored={streamErrored}).");

                    if (accumulator != null)
                    {
                        foreach (string tailText in accumulator.Complete(streamErrored))
                        {
                            channel.Writer.TryWrite(new AiResponseChunk(tailText, AiChunkKind.Text));
                        }

                        var parseResult = accumulator.ParsedResult;
                        if (!streamErrored && parseResult != null)
                        {
                            if (parseResult.Status == OrbitToolCallParseStatus.Parsed && parseResult.Envelope != null)
                            {
                                var envelope = parseResult.Envelope;
                                string toolName = envelope.IsBatch ? "desktop_batch" : envelope.PrimaryToolName;
                                JsonElement? toolArgs = envelope.PrimaryArguments;

                                bool isInteraction = envelope.IsBatch
                                    ? _interactionToolProvider != null && envelope.Steps.Any(s => _interactionToolProvider.IsAllowedTool(s.Action))
                                    : _interactionToolProvider?.IsAllowedTool(toolName) == true;
                                string activityTitle = isInteraction ? "Executing desktop action" : "Inspecting desktop";
                                string toolCallId = envelope.RequestId ?? Guid.NewGuid().ToString("N");
                                string runningDetail = JsonSerializer.Serialize(new
                                {
                                    toolCallId,
                                    toolName,
                                    title = activityTitle,
                                    status = "running",
                                    stepCount = envelope.Steps.Count,
                                    args = toolArgs
                                });
                                channel.Writer.TryWrite(new AiResponseChunk($"⚡ [{activityTitle}] running", AiChunkKind.ToolCall, Detail: runningDetail));

                                DesktopAwarenessToolResult toolResult;
                                var toolExecSw = Stopwatch.StartNew();
                                if (envelope.IsBatch && _interactionToolProvider != null && isInteraction)
                                {
                                    var batchSteps = envelope.Steps
                                        .Select(s => (s.Action, s.Arguments))
                                        .ToList();
                                    toolResult = await _interactionToolProvider
                                        .InvokeBatchAsync(batchSteps, envelope.RequestId, linkedCts.Token)
                                        .ConfigureAwait(false);
                                }
                                else if (isInteraction && _interactionToolProvider != null)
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
                                toolExecSw.Stop();
                                OrbitLogger.Info(
                                    LogCategory,
                                    $"ACP round {round} executed tool '{toolName}' (steps={envelope.Steps.Count}, success={toolResult.Success}) in {toolExecSw.ElapsedMilliseconds}ms.");

                                string doneStatus = toolResult.Success ? "completed" : "failed";
                                string doneDetail = JsonSerializer.Serialize(new
                                {
                                    toolCallId,
                                    toolName,
                                    title = activityTitle,
                                    status = doneStatus
                                });
                                channel.Writer.TryWrite(new AiResponseChunk($"⚡ [{activityTitle}] {doneStatus}", AiChunkKind.ToolCall, Detail: doneDetail));

                                // If the user is in control (physical takeover) or emergency stop is active,
                                // halt automation immediately without sending another continuation turn!
                                if (!toolResult.Success && IsUserControlOrEmergencyHalt(toolResult))
                                {
                                    channel.Writer.TryWrite(new AiResponseChunk(
                                        toolResult.ErrorMessage ?? "Paused: you are in control.",
                                        AiChunkKind.Error));
                                    break;
                                }

                                DesktopObservation? postObservation = null;
                                bool shouldObserve = envelope.IsBatch || IsMutatingDesktopTool(toolName);
                                if (_desktopAwarenessService != null && shouldObserve)
                                {
                                    try
                                    {
                                        var postObsSw = Stopwatch.StartNew();
                                        postObservation = await _desktopAwarenessService
                                            .CaptureObservationAsync(allowCachedFrame: false, linkedCts.Token)
                                            .ConfigureAwait(false);
                                        postObsSw.Stop();
                                        double postKb = postObservation.Screenshot != null ? postObservation.Screenshot.ImageBytes.Length / 1024.0 : 0.0;
                                        OrbitLogger.Info(LogCategory, $"Post-action observation (round {round}, tool='{toolName}') completed in {postObsSw.ElapsedMilliseconds}ms (JPEG={postKb:F1}KB).");
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        throw;
                                    }
                                    catch (Exception ex)
                                    {
                                        OrbitLogger.Warn(LogCategory, $"Post-action desktop observation failed: {ex.Message}");
                                    }
                                }

                                currentPromptBlocks = BuildToolResultPromptBlocks(toolResult, postObservation, ref lastImageHash);
                                continue;
                            }

                            if (parseResult.Status is OrbitToolCallParseStatus.InvalidSchema
                                or OrbitToolCallParseStatus.MalformedJson
                                or OrbitToolCallParseStatus.Oversized)
                            {
                                var errResult = new DesktopAwarenessToolResult(
                                    "orbit_tool_call",
                                    false,
                                    ErrorMessage: parseResult.ErrorMessage ?? "Invalid orbit_tool_call payload.");
                                currentPromptBlocks = BuildToolResultPromptBlocks(errResult, null, ref lastImageHash);
                                continue;
                            }
                        }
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
                if (lockAcquired)
                {
                    try { sessionLock.Release(); } catch { }
                }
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
        var result = OrbitToolCallParser.Parse(rawText);
        if (result.Status == OrbitToolCallParseStatus.Parsed && result.Envelope != null)
        {
            toolName = result.Envelope.PrimaryToolName;
            arguments = result.Envelope.PrimaryArguments;
            return true;
        }

        toolName = string.Empty;
        arguments = null;
        return false;
    }

    internal static bool IsUserControlOrEmergencyHalt(DesktopAwarenessToolResult result)
    {
        if (result.Success) return false;
        string msg = result.ErrorMessage ?? string.Empty;
        if (msg.Contains("took control", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("in control", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("actively using mouse/keyboard", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Emergency Stop", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Emergency stop", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (result.Data != null)
        {
            string dataJson = JsonSerializer.Serialize(result.Data);
            if (dataJson.Contains("USER_TAKEOVER", StringComparison.Ordinal) ||
                dataJson.Contains("EMERGENCY_STOPPED", StringComparison.Ordinal) ||
                dataJson.Contains("InterruptedByUser", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsMutatingDesktopTool(string toolName)
    {
        return !toolName.Equals("get_active_window", StringComparison.OrdinalIgnoreCase)
            && !toolName.Equals("get_focused_element", StringComparison.OrdinalIgnoreCase)
            && !toolName.Equals("inspect_window", StringComparison.OrdinalIgnoreCase)
            && !toolName.Equals("capture_desktop", StringComparison.OrdinalIgnoreCase)
            && !toolName.Equals("get_desktop_snapshot", StringComparison.OrdinalIgnoreCase)
            && !toolName.Equals("list_installed_apps", StringComparison.OrdinalIgnoreCase)
            && !toolName.Equals("list_open_windows", StringComparison.OrdinalIgnoreCase)
            && !toolName.Equals("get_execution_status", StringComparison.OrdinalIgnoreCase);
    }

    internal static object[] BuildInitialPromptBlocks(
        string promptText,
        DesktopObservation? observation,
        ref string? lastImageHash)
    {
        if (observation == null)
        {
            return [new { type = "text", text = promptText }];
        }

        string obsJson = SerializeObservationMetadata(observation);
        var blocks = new List<object>
        {
            new
            {
                type = "text",
                text = $"{promptText}\n\n[ORBIT_INITIAL_OBSERVATION]\n{obsJson}"
            }
        };

        TryAppendUniqueImageBlock(blocks, observation.Screenshot, ref lastImageHash);
        return blocks.ToArray();
    }

    internal static object[] BuildToolResultPromptBlocks(DesktopAwarenessToolResult result)
    {
        string? ignored = null;
        return BuildToolResultPromptBlocks(result, null, ref ignored);
    }

    internal static object[] BuildToolResultPromptBlocks(
        DesktopAwarenessToolResult result,
        DesktopObservation? postObservation,
        ref string? lastImageHash)
    {
        string resultJson = JsonSerializer.Serialize(result);
        string obsSection = postObservation != null
            ? $"\n\n[ORBIT_POST_ACTION_OBSERVATION]\n{SerializeObservationMetadata(postObservation)}"
            : string.Empty;

        var blocks = new List<object>
        {
            new
            {
                type = "text",
                text = $"[ORBIT_TOOL_RESULT:{result.ToolName}]\n{resultJson}{obsSection}\n\n" +
                       "Your previous action has completed. Examine the updated desktop observation and execution result. " +
                       "Decide whether the user's task is complete. If it is not complete, issue the next appropriate action. " +
                       "If it is complete, provide a concise and accurate final response. " +
                       "Never assume an action succeeded without verifying the resulting state."
            }
        };

        var screenshotToAttach = postObservation?.Screenshot ?? (result.Success ? result.Screenshot : null);
        TryAppendUniqueImageBlock(blocks, screenshotToAttach, ref lastImageHash);

        return blocks.ToArray();
    }

    private static string SerializeObservationMetadata(DesktopObservation obs)
    {
        return JsonSerializer.Serialize(new
        {
            capturedAtUtc = obs.CapturedAtUtc,
            coordinateSpace = "0..1000 normalized over virtualScreen",
            virtualScreen = new { left = obs.VirtualLeft, top = obs.VirtualTop, width = obs.VirtualWidth, height = obs.VirtualHeight },
            captureDimensions = new { width = obs.CaptureWidth, height = obs.CaptureHeight },
            cursor = new { x = obs.CursorX, y = obs.CursorY },
            activeWindow = obs.ActiveWindow == null ? null : new
            {
                obs.ActiveWindow.WindowHandle,
                obs.ActiveWindow.Title,
                obs.ActiveWindow.ProcessName,
                obs.ActiveWindow.ProcessId,
                obs.ActiveWindow.IsMinimized
            },
            focusedElement = obs.FocusedElement == null ? null : new
            {
                obs.FocusedElement.Name,
                obs.FocusedElement.ControlType,
                obs.FocusedElement.AutomationId
            },
            uiHints = obs.UiAutomationHints
        });
    }

    private static void TryAppendUniqueImageBlock(
        List<object> blocks,
        DesktopScreenshot? screenshot,
        ref string? lastImageHash)
    {
        if (screenshot == null || screenshot.ImageBytes == null || screenshot.ImageBytes.Length == 0)
        {
            return;
        }

        string hash = Convert.ToHexString(SHA256.HashData(screenshot.ImageBytes));
        if (string.Equals(hash, lastImageHash, StringComparison.Ordinal))
        {
            return;
        }

        lastImageHash = hash;
        string mimeType = screenshot.Format.Equals("jpeg", StringComparison.OrdinalIgnoreCase)
            ? "image/jpeg"
            : "image/png";
        blocks.Add(new
        {
            type = "image",
            data = Convert.ToBase64String(screenshot.ImageBytes),
            mimeType
        });
    }

    /// <summary>
    /// Performs a fast single-shot spelling correction via Antigravity ACP for a spoken Windows app name
    /// (without screenshots or desktop tool overhead). Returns null on timeout or error.
    /// </summary>
    public async Task<string?> CorrectAppSpellingAsync(string rawSpokenApp, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawSpokenApp)) return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(4500));

            await InitializeAsync(timeoutCts.Token).ConfigureAwait(false);
            if (_rpcClient == null) return null;

            string sessionId = await CreateSessionAsync(null, "Desktop", timeoutCts.Token).ConfigureAwait(false);
            var turnChannel = Channel.CreateUnbounded<AiResponseChunk>();
            _activeStreams[sessionId] = turnChannel;

            try
            {
                string prompt =
                    $"Speech-to-text transcribed a Windows application name as: \"{rawSpokenApp.Trim()}\". " +
                    "Fix any spelling/phonetic typo and reply with ONLY the corrected Windows application name " +
                    "(1 to 4 words, no quotes, no punctuation, no explanation).";

                var sb = new System.Text.StringBuilder();
                var reqTask = _rpcClient.SendRequestAsync(
                    "session/prompt",
                    new { sessionId, prompt = new object[] { new { type = "text", text = prompt } } },
                    timeoutCts.Token);

                _ = reqTask.ContinueWith(_ => turnChannel.Writer.TryComplete(), TaskScheduler.Default);

                await foreach (var chunk in turnChannel.Reader.ReadAllAsync(timeoutCts.Token).ConfigureAwait(false))
                {
                    if (chunk.Kind == AiChunkKind.Text)
                    {
                        sb.Append(chunk.Content);
                    }
                }

                string cleaned = sb.ToString()
                    .Replace("\"", string.Empty)
                    .Replace("'", string.Empty)
                    .Replace(".", string.Empty)
                    .Replace('\r', ' ')
                    .Replace('\n', ' ')
                    .Trim();

                if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length > 48 || cleaned.Contains('{'))
                {
                    return null;
                }

                OrbitLogger.Info(LogCategory, $"Antigravity spell-check: '{rawSpokenApp}' -> '{cleaned}'");
                return cleaned;
            }
            finally
            {
                _activeStreams.TryRemove(sessionId, out _);
                _ = CloseSessionAsync(sessionId, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Debug(LogCategory, $"Spell-check skipped for '{rawSpokenApp}': {ex.Message}");
            return null;
        }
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

    private void OnAcpStderrLineReceived(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        string trimmed = line.Trim();
        if (trimmed.Length > 1000) trimmed = trimmed[..1000] + "...";
        OrbitLogger.Warn("ACP_STDERR", trimmed);
    }

    internal static bool ShouldCaptureInitialObservation(
        string? promptText,
        Func<string?>? foregroundDescriptorProvider = null)
    {
        if (string.IsNullOrWhiteSpace(promptText)) return false;

        string trimmed = promptText.Trim();

        // Rule A: Recognizable launch/open/switch intent -> only capture Round-0 screenshot
        // if the requested application is already the active foreground window.
        var launchMatch = LaunchIntentRegex.Match(trimmed);
        if (launchMatch.Success)
        {
            string requestedApp = launchMatch.Groups[1].Value.Trim();
            requestedApp = Regex.Replace(requestedApp, @"\s+(?:app|application|program)$", string.Empty, RegexOptions.IgnoreCase).Trim();

            if (!string.IsNullOrWhiteSpace(requestedApp) &&
                !requestedApp.Equals("this", StringComparison.OrdinalIgnoreCase) &&
                !requestedApp.Equals("that", StringComparison.OrdinalIgnoreCase) &&
                !requestedApp.Equals("it", StringComparison.OrdinalIgnoreCase))
            {
                string? fg = foregroundDescriptorProvider?.Invoke();
                return IsForegroundMatchingApp(fg, requestedApp);
            }
        }

        // Rule B: Only defer Round-0 for CLEAR pure text/knowledge questions without desktop/visual cues.
        // Ambiguous or garbled STT utterances retain the fast (~60-170ms) Round-0 observation
        // so Antigravity doesn't waste a 13-15s cloud round calling capture_desktop.
        if (PureTextQuestionRegex.IsMatch(trimmed) && !DesktopOrVisualCueRegex.IsMatch(trimmed))
        {
            return false;
        }

        return true;
    }

    private static bool IsForegroundMatchingApp(string? foregroundDescriptor, string requestedApp)
    {
        if (string.IsNullOrWhiteSpace(foregroundDescriptor)) return false;

        string fg = foregroundDescriptor.ToLowerInvariant();
        string req = requestedApp.ToLowerInvariant();

        if (fg.Contains(req, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (AppProcessAliases.TryGetValue(req, out var aliases))
        {
            foreach (var alias in aliases)
            {
                if (fg.Contains(alias, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        // Also match if every non-trivial word of the requested app appears in the foreground descriptor
        var words = req.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3)
            .ToArray();
        if (words.Length > 0 && words.All(w => fg.Contains(w, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static string? TryGetForegroundWindowDescriptor()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;

            var sb = new System.Text.StringBuilder(256);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString();

            string procName = string.Empty;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid > 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName;
                }
                catch { }
            }

            return $"{title} {procName}".Trim();
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_stderrSubscribed)
        {
            _processManager.StderrLineReceived -= OnAcpStderrLineReceived;
            _stderrSubscribed = false;
        }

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
