using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Core;
using Orbit.Services.CodeGeneration;
using Orbit.Services.Commands;
using Orbit.Services.FileSystem;

namespace Orbit.Services.Ai;

public record AiToolActivity(
    string ToolCallId,
    string ToolName,
    string Description,
    string Status,
    string? ArgumentsSummary = null,
    string? ResultSummary = null
);

public interface IAiAssistantService : IDisposable
{
    bool IsGenerating { get; }
    IAiBackendRegistry? BackendRegistry { get; }
    IAiBackendProvider ActiveBackend { get; }
    Orbit.Services.Ai.Persistence.IAiConversationRepository? ConversationRepository { get; }
    string? CurrentConversationId { get; set; }
    void SetActiveConversation(string? conversationId);

    event Action? GenerationStarted;
    event Action<string>? TokenReceived;
    event Action<string>? GenerationCompleted;
    event Action<string>? GenerationFailed;
    event Action<CommandIntent>? ClarificationRequested;
    event Action? ClarificationDismissed;
    event Action<IAiBackendProvider>? ActiveBackendChanged;
    event Action<AiToolActivity>? ToolActivityUpdated;
    event Action<string>? WorkingStateChanged;
    event Func<Orbit.Services.Ai.Acp.Models.AcpPermissionRequest, Task<string>>? PermissionRequested;

    CommandIntent? PendingClarification { get; }
    Task<CommandResult?> ConfirmClarificationAsync();
    void RejectClarification();

    Task<string> ProcessVoiceTranscriptionAsync(string transcription, CancellationToken cancellationToken = default);
    Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, CancellationToken cancellationToken = default);
    Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, string? conversationId, CancellationToken cancellationToken = default);
    Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, string? conversationId, string origin, CancellationToken cancellationToken = default)
        => ProcessVoiceTranscriptionAsync(transcription, preferredBackendId, conversationId, cancellationToken);
    void CancelActiveGeneration();
    void ResetConversation();
}

public sealed class AiAssistantService : IAiAssistantService
{
    private const string LogCategory = "AI_ASSISTANT";

    private readonly IAiBackendRegistry _backendRegistry;
    private readonly IOllamaClient? _legacyOllamaClient;
    private readonly IModelLifecycleManager? _legacyLifecycleManager;
    private readonly AppRegistry _appRegistry;
    private readonly ICommandParser? _commandParser;
    private readonly IVoiceCommandExecutor? _commandExecutor;
    private readonly Orbit.Services.SystemMonitor.ISystemMonitorService? _systemMonitorService;
    private readonly ICodeGenerationService _codeGenService;
    private readonly IOllamaServerManager? _legacyOllamaServerManager;
    private readonly IFileSystemService _fileSystemService;
    private readonly Orbit.Services.Ai.Persistence.IAiConversationRepository? _conversationRepository;
    private readonly Orbit.Services.DesktopInteraction.IDesktopAppService? _desktopAppService;
    private readonly object _stateLock = new();
    private readonly List<AiChatMessage> _conversationHistory = new();

    private CancellationTokenSource? _currentCts;
    private bool _isGenerating;
    private bool _disposed;
    private CommandIntent? _pendingClarification;

    public IAiBackendRegistry? BackendRegistry => _backendRegistry;
    public IAiBackendProvider ActiveBackend => _backendRegistry.ActiveProvider;
    public Orbit.Services.Ai.Persistence.IAiConversationRepository? ConversationRepository => _conversationRepository;

    public string? CurrentConversationId { get; set; }

    public void SetActiveConversation(string? conversationId)
    {
        lock (_stateLock)
        {
            CurrentConversationId = conversationId;
            _pendingClarification = null;
        }
    }

    public bool IsGenerating
    {
        get
        {
            lock (_stateLock) return _isGenerating;
        }
        private set
        {
            lock (_stateLock) _isGenerating = value;
        }
    }

    public CommandIntent? PendingClarification
    {
        get
        {
            lock (_stateLock) return _pendingClarification;
        }
        private set
        {
            lock (_stateLock) _pendingClarification = value;
        }
    }

    public event Action? GenerationStarted;
    public event Action<string>? TokenReceived;
    public event Action<string>? GenerationCompleted;
    public event Action<string>? GenerationFailed;
    public event Action<CommandIntent>? ClarificationRequested;
    public event Action? ClarificationDismissed;
    public event Action<IAiBackendProvider>? ActiveBackendChanged;
    public event Action<AiToolActivity>? ToolActivityUpdated;
    public event Action<string>? WorkingStateChanged;
    public event Func<Orbit.Services.Ai.Acp.Models.AcpPermissionRequest, Task<string>>? PermissionRequested;

    /// <summary>
    /// Primary constructor using the new AI backend registry and SQLite persistence repository.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public AiAssistantService(
        IAiBackendRegistry backendRegistry,
        AppRegistry appRegistry,
        ICommandParser? commandParser = null,
        IVoiceCommandExecutor? commandExecutor = null,
        Orbit.Services.SystemMonitor.ISystemMonitorService? systemMonitorService = null,
        ICodeGenerationService? codeGenService = null,
        IFileSystemService? fileSystemService = null,
        IOllamaClient? ollamaClient = null,
        IModelLifecycleManager? lifecycleManager = null,
        Orbit.Services.Ai.Persistence.IAiConversationRepository? conversationRepository = null,
        Orbit.Services.DesktopInteraction.IDesktopAppService? desktopAppService = null)
    {
        _backendRegistry = backendRegistry ?? throw new ArgumentNullException(nameof(backendRegistry));
        _appRegistry = appRegistry ?? throw new ArgumentNullException(nameof(appRegistry));
        _commandParser = commandParser;
        _commandExecutor = commandExecutor;
        _systemMonitorService = systemMonitorService;
        _codeGenService = codeGenService ?? new CodeGenerationService();
        _fileSystemService = fileSystemService ?? new FileSystemService();
        _legacyOllamaClient = ollamaClient;
        _legacyLifecycleManager = lifecycleManager;
        _conversationRepository = conversationRepository;
        _desktopAppService = desktopAppService;

        // Automatically recover any interrupted messages left in streaming state on startup
        if (_conversationRepository != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _conversationRepository.RecoverInterruptedMessagesAsync().ConfigureAwait(false);
                }
                catch { }
            });
        }

        _backendRegistry.ActiveBackendChanged += provider => ActiveBackendChanged?.Invoke(provider);
        WireAcpPermissions();
    }

    private void WireAcpPermissions()
    {
        if (_backendRegistry?.GetProvider("antigravity-acp") is Orbit.Services.Ai.Providers.AntigravityAcpBackendProvider acp)
        {
            acp.PermissionRequested += async req =>
            {
                if (PermissionRequested != null)
                {
                    return await PermissionRequested.Invoke(req).ConfigureAwait(false);
                }
                return string.Empty;
            };
        }
    }

    /// <summary>
    /// Backward-compatible constructor that automatically builds an OllamaBackendProvider.
    /// Preserves existing DI and test setups.
    /// </summary>
    public AiAssistantService(
        IOllamaClient ollamaClient,
        IModelLifecycleManager lifecycleManager,
        AppRegistry appRegistry,
        ICommandParser? commandParser = null,
        IVoiceCommandExecutor? commandExecutor = null,
        Orbit.Services.SystemMonitor.ISystemMonitorService? systemMonitorService = null,
        ICodeGenerationService? codeGenService = null,
        IOllamaServerManager? ollamaServerManager = null,
        IFileSystemService? fileSystemService = null,
        Orbit.Services.Ai.Persistence.IAiConversationRepository? conversationRepository = null)
        : this(
            new AiBackendRegistry(new[] { new Orbit.Services.Ai.Providers.OllamaBackendProvider(ollamaClient, ollamaServerManager, lifecycleManager) }),
            appRegistry,
            commandParser,
            commandExecutor,
            systemMonitorService,
            codeGenService,
            fileSystemService,
            ollamaClient,
            lifecycleManager,
            conversationRepository)
    {
        _legacyOllamaServerManager = ollamaServerManager;
    }

    private string BuildSystemPrompt()
    {
        var sb = new StringBuilder(@"You are ORBIT, an intelligent, helpful, and concise desktop companion for Windows 11.
Guidelines:
1. Speak warmly, casually, and concisely. Keep responses under 2-3 friendly sentences.
2. Voice transcriptions may have phonetic typos or imperfect phrasing (e.g. 'memories' for memory/RAM, 'studios' for Android Studio, 'lappy' for laptop). Infer the user's intent naturally.
3. If the user asks or mentions their laptop's RAM, memory, battery, CPU, performance, or whether their laptop can handle/run an app (such as Android Studio, games, or IDEs), ALWAYS use the Live Laptop Status below to give a direct, helpful, and accurate answer with real numbers!
4. You also help with general knowledge, questions, computer science, and programming (such as DAA lab algorithms: insertion sort, binary search, recursion).
5. Do not invent or execute system actions on your own. System actions are managed by ORBIT's command engine.
6. Code-generation file requests are a special controlled ORBIT workflow. Only C and Python are supported for file generation. You must not claim files have been saved before actual execution succeeds, must not invent filesystem access, and must not write or execute files directly. When asked to generate code, generate clean, complete, beginner-friendly code with necessary imports and entry points, without conversational filler or unnecessary explanations inside source code.
7. Controlled Filesystem Operations:
You have access to a real Windows filesystem execution tool for Desktop and Documents.
When the user asks you to create a folder, create a file (e.g. .txt, .md, .py, .c, .cpp, .json, .html, .css, .js, .cs, .xml), read a file, append to a file, check if a folder/file exists, or list directory contents:
- You MUST identify valid folder and file names and infer user intent, correcting typos naturally (e.g. 'wiht' -> with, 'wihtin' -> within).
- You MUST output a structured filesystem command block in your response.
- If the user asks to create both a folder and a file inside it, include both operations in the operations list!
- ORBIT's C# execution service intercepts this block and executes it on the real Windows filesystem.
- DO NOT claim you created or modified anything unless you emit this exact block!

Format:
```filesystem
{
  ""operations"": [
    { ""action"": ""CreateDirectory"", ""location"": ""Desktop"", ""path"": ""FolderName"" },
    { ""action"": ""CreateFile"", ""location"": ""Desktop/FolderName"", ""path"": ""filename.txt"", ""content"": """" }
  ]
}
```
Available actions:
- CreateDirectory: requires ""location"" (""Desktop"" or ""Documents"") and ""path"" (folder name or relative path).
- CreateFile: requires ""location"", ""path"" (valid filename with extension), and optional ""content"".
- ReadFile: requires ""location"" and ""path"".
- AppendToFile: requires ""location"", ""path"", and ""content"".
- DirectoryExists: requires ""location"" and ""path"".
- FileExists: requires ""location"" and ""path"".
- ListDirectory: requires ""location"" and optional ""path"".

Always output clean JSON inside the ```filesystem``` block, followed by a friendly conversational confirmation.

8. STRICT SAFETY & HONESTY RULES:
- DELETION, TRASHING, MOVING, AND RENAMING ARE STRICTLY UNSUPPORTED.
- You have ZERO tools or permissions to delete, remove, trash, rename, or move files or directories.
- If the user asks you to delete, remove, trash, or erase any file or folder (e.g. 'delete it', 'delete the folder', 'remove hello.txt'), or asks if you have delete access, you MUST HONESTLY refuse and say: ""I cannot delete files or folders. File and folder deletion is disabled in ORBIT for safety.""
- NEVER simulate or claim you deleted, removed, or trashed anything.
- NEVER invent checkmarks (✓) or claim success for actions you didn't execute via the filesystem tool block.");

        if (_systemMonitorService != null)
        {
            try
            {
                var m = _systemMonitorService.GetCurrentMetrics();
                double freeRam = Math.Max(0.0, m.RamTotalGb - m.RamUsedGb);
                sb.AppendLine("\nLive Laptop Status:");
                sb.AppendLine($"- Total RAM: {m.RamTotalGb:F1} GB");
                sb.AppendLine($"- Used RAM: {m.RamUsedGb:F1} GB ({m.RamUsagePercent}%)");
                sb.AppendLine($"- Free Available RAM: {freeRam:F1} GB");
                sb.AppendLine($"- CPU Usage: {m.CpuUsagePercent:F0}%");
                sb.AppendLine($"- GPU Usage: {m.GpuUsagePercent:F0}%");
                if (m.BatteryPercent >= 0)
                {
                    string battState = m.IsCharging ? "Charging" : (m.IsOnBattery ? "On Battery" : "Plugged in");
                    sb.AppendLine($"- Battery: {m.BatteryPercent}% ({battState})");
                }
            }
            catch { }
        }

        return sb.ToString();
    }

    public Task<string> ProcessVoiceTranscriptionAsync(string transcription, CancellationToken cancellationToken = default)
    {
        return ProcessVoiceTranscriptionAsync(transcription, preferredBackendId: null, conversationId: null, cancellationToken);
    }

    public Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, CancellationToken cancellationToken = default)
    {
        return ProcessVoiceTranscriptionAsync(transcription, preferredBackendId, conversationId: null, cancellationToken);
    }

    public Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, string? conversationId, CancellationToken cancellationToken = default)
    {
        return ProcessVoiceTranscriptionAsync(transcription, preferredBackendId, conversationId, origin: "Desktop", cancellationToken);
    }

    public async Task<string> ProcessVoiceTranscriptionAsync(string transcription, string? preferredBackendId, string? conversationId, string origin, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(transcription))
        {
            return string.Empty;
        }

        Orbit.Services.DesktopInteraction.UserTakeoverMonitor.RecordAllowedTriggerActivity();
        string normalizedOrigin = string.IsNullOrWhiteSpace(origin) ? "Desktop" : origin.Trim();

        string activeConvId = conversationId ?? CurrentConversationId ?? Guid.NewGuid().ToString("N");
        CurrentConversationId = activeConvId;

        CancellationTokenSource linkedCts;
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AiAssistantService));

            // Cancel any previous in-flight generation
            _currentCts?.Cancel();
            _currentCts?.Dispose();
            _currentCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts = _currentCts;
            IsGenerating = true;
        }

        _legacyLifecycleManager?.NotifyGenerationStarted();
        GenerationStarted?.Invoke();

        // Resolve conversation-scoped backend ID
        string? resolvedBackendId = preferredBackendId;
        if (_conversationRepository != null)
        {
            try
            {
                var existingConv = await _conversationRepository.GetConversationAsync(activeConvId, linkedCts.Token).ConfigureAwait(false);
                if (existingConv != null)
                {
                    if (string.IsNullOrWhiteSpace(resolvedBackendId) && !string.IsNullOrWhiteSpace(existingConv.BackendId))
                    {
                        resolvedBackendId = existingConv.BackendId;
                    }
                }
                else
                {
                    resolvedBackendId ??= ActiveBackend.Info.BackendId;
                    await _conversationRepository.CreateConversationAsync(new Orbit.Services.Ai.Persistence.AiConversationEntity(
                        activeConvId,
                        "New chat",
                        resolvedBackendId,
                        null,
                        DateTime.UtcNow,
                        DateTime.UtcNow
                    ), linkedCts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to query or create conversation row in SQLite: {ex.Message}");
            }
        }

        resolvedBackendId ??= ActiveBackend.Info.BackendId;
        bool isAntigravity = string.Equals(resolvedBackendId, "antigravity-acp", StringComparison.OrdinalIgnoreCase);

        // Stage 0: Active Multi-Step Code Generation Session Response (Local Qwen only)
        if (!isAntigravity && PendingClarification != null && PendingClarification.Type == CommandType.GenerateCode && PendingClarification.CodeGenData != null)
        {
            try
            {
                string sessionResult = await HandleCodeGenerationResponseAsync(transcription, PendingClarification, linkedCts.Token).ConfigureAwait(false);
                lock (_stateLock) { IsGenerating = false; }
                _legacyLifecycleManager?.NotifyGenerationCompleted();
                return sessionResult;
            }
            catch (Exception ex)
            {
                OrbitLogger.Error(LogCategory, $"Code generation session error: {ex.Message}", ex);
                string err = "Encountered an issue processing your response.";
                GenerationFailed?.Invoke(err);
                lock (_stateLock) { IsGenerating = false; }
                _legacyLifecycleManager?.NotifyGenerationCompleted();
                return err;
            }
        }

        // Stage 0b: Honest Rejection for Destructive Operations (Local Qwen safety guardrail)
        if (!isAntigravity && Regex.IsMatch(transcription.Trim(), @"^(?:please\s+)?(?:delete|remove|trash|erase)\s+(?:it|the\s+(?:folder|directory|file)|[a-zA-Z0-9_\-\.\s]+)$", RegexOptions.IgnoreCase))
        {
            string honestMsg = "I cannot delete files or folders. File and folder deletion is disabled in ORBIT for safety.";
            OrbitLogger.Info(LogCategory, $"Deletion request rejected honestly by safety guardrail (length={transcription.Length}).");
            TokenReceived?.Invoke(honestMsg);
            GenerationCompleted?.Invoke(honestMsg);
            lock (_stateLock)
            {
                _conversationHistory.Add(new("user", transcription));
                _conversationHistory.Add(new("assistant", honestMsg));
                IsGenerating = false;
            }
            _legacyLifecycleManager?.NotifyGenerationCompleted();
            return honestMsg;
        }

        // Stage 1: Deterministic Command Classification
        // When Antigravity is active, ONLY local SystemControl commands (volume/mute/unmute/brightness/minimize all/switch window)
        // run locally; everything else (apps, files, cursor, scrolling, UI) goes to Antigravity.
        if (_commandParser != null && _commandExecutor != null)
        {
            try
            {
                var intent = _commandParser.Parse(transcription);

                if (isAntigravity)
                {
                    // 1. Deterministic local fast-paths under Antigravity (high confidence >= 0.60f)
                    bool isSafeLocalIntent = intent.Confidence >= 0.60f && intent.Type switch
                    {
                        CommandType.SystemControl => true,
                        CommandType.ActivateWorkspace => true,
                        CommandType.SystemMetrics => true,
                        CommandType.TakeNote => true,
                        CommandType.FileSearch => true,
                        CommandType.WebsiteSearch => true,
                        CommandType.WebSearch => true,
                        CommandType.Screenshot => !Regex.IsMatch(
                            transcription,
                            @"\b(and|then|explain|what|why|describe|tell|analyze|check|fix|read)\b",
                            RegexOptions.IgnoreCase),
                        _ => false
                    };

                    if (isSafeLocalIntent)
                    {
                        OrbitLogger.Info(LogCategory, $"Executing local {intent.Type} fast-path under Antigravity (conf={intent.Confidence:F2}).");
                        var execResult = await _commandExecutor.ExecuteAsync(intent, linkedCts.Token).ConfigureAwait(false);
                        string feedbackText = execResult.Message;
                        if (execResult.Success)
                        {
                            TokenReceived?.Invoke(feedbackText);
                            GenerationCompleted?.Invoke(feedbackText);
                        }
                        else
                        {
                            GenerationFailed?.Invoke(feedbackText);
                        }
                        lock (_stateLock) { IsGenerating = false; }
                        _legacyLifecycleManager?.NotifyGenerationCompleted();
                        return feedbackText;
                    }

                    // 2. Single-app opening pipeline (gated on >= 0.60f so ambiguous/low-confidence requests fall through to ACP):
                    //    - Exact actual-app match -> instant launch (<30ms)
                    //    - Typo / fuzzy candidate match -> ask Antigravity ONCE for spelling check, pick highest-similarity
                    //      actual app (never a website!), or open Windows Search and launch 1st actual App match!
                    bool isSingleAppOpen = (intent.Type == CommandType.LaunchApp && intent.Confidence >= 0.60f) ||
                                           (intent.Type == CommandType.Clarification &&
                                            intent.Confidence >= 0.60f &&
                                            intent.PendingAction?.Type == CommandType.LaunchApp);
                    if (isSingleAppOpen)
                    {
                        string rawAppQuery = ExtractSpokenAppQuery(transcription) ?? intent.Target ?? string.Empty;

                        if (intent.Type == CommandType.LaunchApp && intent.Confidence >= 0.90f)
                        {
                            var resolved = _appRegistry.ResolveApp(rawAppQuery);
                            bool isWebsite = resolved != null &&
                                             (resolved.ExecutableOrUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                              resolved.ExecutableOrUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

                            if (!isWebsite)
                            {
                                var execResult = await _commandExecutor.ExecuteAsync(intent, linkedCts.Token).ConfigureAwait(false);
                                if (execResult.Success)
                                {
                                    TokenReceived?.Invoke(execResult.Message);
                                    GenerationCompleted?.Invoke(execResult.Message);
                                    lock (_stateLock) { IsGenerating = false; }
                                    _legacyLifecycleManager?.NotifyGenerationCompleted();
                                    return execResult.Message;
                                }
                            }
                        }

                        if (_desktopAppService != null && !string.IsNullOrWhiteSpace(rawAppQuery))
                        {
                            string? correctedApp = null;
                            if (_backendRegistry.GetProvider(resolvedBackendId) is Providers.AntigravityAcpBackendProvider spellProvider)
                            {
                                WorkingStateChanged?.Invoke("Checking app name...");
                                correctedApp = await spellProvider.CorrectAppSpellingAsync(rawAppQuery, linkedCts.Token).ConfigureAwait(false);
                            }

                            var launchRes = await _desktopAppService
                                .LaunchBestActualAppAsync(correctedApp ?? rawAppQuery, rawAppQuery, linkedCts.Token)
                                .ConfigureAwait(false);

                            if (launchRes.Success)
                            {
                                TokenReceived?.Invoke(launchRes.Message);
                                GenerationCompleted?.Invoke(launchRes.Message);
                            }
                            else
                            {
                                GenerationFailed?.Invoke(launchRes.Message);
                            }

                            lock (_stateLock) { IsGenerating = false; }
                            _legacyLifecycleManager?.NotifyGenerationCompleted();
                            return launchRes.Message;
                        }
                    }
                }
                else
                {
                    // Case 0: Code Generation & File Creation
                    if (intent.Type == CommandType.GenerateCode && intent.CodeGenData != null)
                    {
                        return await StartCodeGenerationWorkflowAsync(intent, linkedCts.Token).ConfigureAwait(false);
                    }

                // Case A: Clarification needed (Ambiguous app name, phonetic uncertainty, compound command)
                if (intent.Type == CommandType.Clarification)
                {
                    PendingClarification = intent;
                    string clarificationMsg = intent.ClarificationPrompt ?? $"Did you mean {intent.Target}?";
                    OrbitLogger.Info(LogCategory, $"Clarification requested: '{clarificationMsg}' (Pending={intent.Target})");

                    if (_conversationRepository != null)
                    {
                        try
                        {
                            string uMsgId = Guid.NewGuid().ToString("N");
                            string aMsgId = Guid.NewGuid().ToString("N");
                            DateTime now = DateTime.UtcNow;
                            await _conversationRepository.AddMessageAsync(new Orbit.Services.Ai.Persistence.AiMessageEntity(
                                uMsgId, activeConvId, "user", transcription, now, Orbit.Services.Ai.Persistence.AiGenerationStatus.Completed
                            ), linkedCts.Token).ConfigureAwait(false);
                            await _conversationRepository.AddMessageAsync(new Orbit.Services.Ai.Persistence.AiMessageEntity(
                                aMsgId, activeConvId, "assistant", clarificationMsg, now.AddMilliseconds(50), Orbit.Services.Ai.Persistence.AiGenerationStatus.Completed
                            ), linkedCts.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            OrbitLogger.Warn(LogCategory, $"Failed to persist clarification turn in SQLite: {ex.Message}");
                        }
                    }

                    lock (_stateLock)
                    {
                        _conversationHistory.Add(new("user", transcription));
                        _conversationHistory.Add(new("assistant", clarificationMsg));
                        IsGenerating = false;
                    }

                    TokenReceived?.Invoke(clarificationMsg);
                    GenerationCompleted?.Invoke(clarificationMsg);
                    ClarificationRequested?.Invoke(intent);
                    _legacyLifecycleManager?.NotifyGenerationCompleted();
                    return clarificationMsg;
                }

                // Case B: Deterministic Action Execution (Fast-path with confirmed truth, zero split-brain)
                if (intent.Type != CommandType.Unknown && intent.Confidence >= 0.60f && _commandExecutor != null)
                {
                    // Clear any previous pending clarification and conversational context on deterministic command
                    PendingClarification = null;
                    lock (_stateLock) { _conversationHistory.Clear(); }

                    OrbitLogger.Info(LogCategory, $"Executing deterministic command intent: {intent.Type} -> '{intent.Target}'");
                    var execResult = await _commandExecutor.ExecuteAsync(intent, linkedCts.Token).ConfigureAwait(false);
                    string feedbackText = execResult.Message;

                    OrbitLogger.Info(LogCategory, $"Command executed: success={execResult.Success}, feedback='{feedbackText}'");
                    TokenReceived?.Invoke(feedbackText);
                    GenerationCompleted?.Invoke(feedbackText);

                    lock (_stateLock) { IsGenerating = false; }
                    _legacyLifecycleManager?.NotifyGenerationCompleted();
                    return feedbackText;
                }
                }
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Command intent execution failed: {ex.Message}");
            }
        }

        // Stage 2: Pure Conversational / Generative Knowledge Query (routed through resolved provider)
        string userMsgId = Guid.NewGuid().ToString("N");
        string assistantMsgId = Guid.NewGuid().ToString("N");

        if (_conversationRepository != null)
        {
            try
            {
                await _conversationRepository.AddMessageAsync(new Orbit.Services.Ai.Persistence.AiMessageEntity(
                    userMsgId,
                    activeConvId,
                    "user",
                    transcription,
                    DateTime.UtcNow,
                    Orbit.Services.Ai.Persistence.AiGenerationStatus.Completed
                ), linkedCts.Token).ConfigureAwait(false);

                await _conversationRepository.AddMessageAsync(new Orbit.Services.Ai.Persistence.AiMessageEntity(
                    assistantMsgId,
                    activeConvId,
                    "assistant",
                    string.Empty,
                    DateTime.UtcNow,
                    Orbit.Services.Ai.Persistence.AiGenerationStatus.Streaming
                ), linkedCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to persist initial message entities: {ex.Message}");
            }
        }

        var accumulatedResponse = new StringBuilder();

        try
        {
            // Resolve conversation-scoped provider
            IAiBackendProvider? provider = _backendRegistry.GetProvider(resolvedBackendId);
            if (provider == null)
            {
                if (isAntigravity)
                {
                    string err = "Google Antigravity provider is not registered or unavailable.";
                    OrbitLogger.Error(LogCategory, err);
                    GenerationFailed?.Invoke(err);
                    if (_conversationRepository != null)
                    {
                        try
                        {
                            await _conversationRepository.UpdateMessageContentAndStatusAsync(
                                assistantMsgId,
                                err,
                                Orbit.Services.Ai.Persistence.AiGenerationStatus.Failed,
                                metadataJson: JsonSerializer.Serialize(new { error = err })
                            ).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    lock (_stateLock) { IsGenerating = false; }
                    _legacyLifecycleManager?.NotifyGenerationCompleted();
                    return err;
                }
                provider = ActiveBackend;
            }

            var status = await provider.CheckHealthAsync(linkedCts.Token).ConfigureAwait(false);
            if (!status.IsAvailable)
            {
                string offlineMsg = status.Message ?? $"{provider.Info.DisplayName} is offline.";
                OrbitLogger.Warn(LogCategory, offlineMsg);
                GenerationFailed?.Invoke(offlineMsg);
                if (_conversationRepository != null)
                {
                    try
                    {
                        await _conversationRepository.UpdateMessageContentAndStatusAsync(
                            assistantMsgId,
                            offlineMsg,
                            Orbit.Services.Ai.Persistence.AiGenerationStatus.Failed,
                            metadataJson: JsonSerializer.Serialize(new { error = offlineMsg })
                        ).ConfigureAwait(false);
                    }
                    catch { }
                }
                lock (_stateLock) { IsGenerating = false; }
                _legacyLifecycleManager?.NotifyGenerationCompleted();
                return offlineMsg;
            }

            var messages = new List<AiChatMessage>();
            if (!isAntigravity)
            {
                messages.Add(new("system", BuildSystemPrompt()));
            }

            // Load conversation-specific history from SQLite, or fallback to in-memory history
            if (_conversationRepository != null)
            {
                try
                {
                    var dbMessages = await _conversationRepository.GetMessagesAsync(activeConvId, limit: 14, cancellationToken: linkedCts.Token).ConfigureAwait(false);
                    var priorCompleted = dbMessages
                        .Where(m => m.Id != userMsgId && m.Id != assistantMsgId && m.GenerationStatus == Orbit.Services.Ai.Persistence.AiGenerationStatus.Completed)
                        .TakeLast(10)
                        .ToList();

                    foreach (var pm in priorCompleted)
                    {
                        messages.Add(new AiChatMessage(pm.Role, pm.Content, ConversationId: activeConvId));
                    }
                }
                catch (Exception ex)
                {
                    OrbitLogger.Warn(LogCategory, $"Failed to load prior messages from SQLite: {ex.Message}");
                }
            }
            else
            {
                lock (_stateLock)
                {
                    messages.AddRange(_conversationHistory);
                }
            }

            // Append current turn user prompt
            messages.Add(new("user", transcription, ConversationId: activeConvId));

            string pendingFenceBuffer = string.Empty;
            bool insideFsBlock = false;

            var checkpointStopwatch = System.Diagnostics.Stopwatch.StartNew();
            int tokensSinceCheckpoint = 0;

            var chunkStream = provider is Providers.AntigravityAcpBackendProvider acpProvider
                ? acpProvider.StreamChatAsync(messages, normalizedOrigin, linkedCts.Token)
                : provider.StreamChatAsync(messages, linkedCts.Token);

            await foreach (var chunkItem in chunkStream.ConfigureAwait(false))
            {
                if (linkedCts.IsCancellationRequested) break;

                if (chunkItem.Kind == AiChunkKind.Error)
                {
                    string errChunk = chunkItem.Content;
                    OrbitLogger.Warn(LogCategory, $"Provider returned error chunk: {errChunk}");
                    if (_conversationRepository != null)
                    {
                        try
                        {
                            await _conversationRepository.UpdateMessageContentAndStatusAsync(
                                assistantMsgId,
                                accumulatedResponse.ToString(),
                                Orbit.Services.Ai.Persistence.AiGenerationStatus.Failed,
                                metadataJson: System.Text.Json.JsonSerializer.Serialize(new { error = errChunk })
                            ).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    GenerationFailed?.Invoke(errChunk);
                    return errChunk;
                }

                if (chunkItem.Kind == AiChunkKind.Thought)
                {
                    // Generic working indicator without displaying raw model reasoning text
                    WorkingStateChanged?.Invoke("Working...");
                    continue;
                }

                if (chunkItem.Kind == AiChunkKind.ToolCall)
                {
                    try
                    {
                        var doc = JsonDocument.Parse(chunkItem.Detail ?? "{}");
                        var root = doc.RootElement;
                        string toolCallId = root.TryGetProperty("toolCallId", out var tcid) ? tcid.GetString() ?? "" : "";
                        string toolName = root.TryGetProperty("name", out var tn) ? tn.GetString() ?? "" : (root.TryGetProperty("toolName", out var tn2) ? tn2.GetString() ?? "Tool" : "Tool");
                        string toolStatus = root.TryGetProperty("status", out var st) ? st.GetString() ?? "running" : "running";
                        string title = root.TryGetProperty("title", out var tit) ? tit.GetString() ?? "" : "";
                        string argsSummary = string.Empty;
                        if (root.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
                        {
                            if (args.TryGetProperty("CommandLine", out var cmd)) argsSummary = cmd.GetString() ?? "";
                            else if (args.TryGetProperty("path", out var p)) argsSummary = p.GetString() ?? "";
                            else if (args.TryGetProperty("toolSummary", out var tsum)) argsSummary = tsum.GetString() ?? "";
                        }

                        ToolActivityUpdated?.Invoke(new AiToolActivity(toolCallId, toolName, title, toolStatus, argsSummary));

                        // Persist tool activity (observe background task faults to avoid UnobservedTaskException)
                        if (_conversationRepository != null && !string.IsNullOrEmpty(toolCallId))
                        {
                            ObserveBackgroundTask(
                                _conversationRepository.AddToolActivityAsync(new Orbit.Services.Ai.Persistence.AiToolActivityEntity(
                                    Guid.NewGuid().ToString("N"),
                                    assistantMsgId,
                                    toolCallId,
                                    toolName,
                                    title,
                                    toolStatus,
                                    argsSummary,
                                    null,
                                    DateTime.UtcNow
                                )),
                                $"AddToolActivityAsync({toolCallId}, status={toolStatus})");
                        }
                    }
                    catch (Exception ex)
                    {
                        OrbitLogger.Warn(LogCategory, $"Failed to process tool activity chunk: {ex.Message}");
                    }
                    continue;
                }

                string chunk = chunkItem.Content;
                accumulatedResponse.Append(chunk);

                // Debounced checkpoint persistence (every 1,500ms or 60 tokens)
                tokensSinceCheckpoint++;
                if (tokensSinceCheckpoint >= 60 || checkpointStopwatch.ElapsedMilliseconds >= 1500)
                {
                    if (_conversationRepository != null)
                    {
                        ObserveBackgroundTask(
                            _conversationRepository.UpdateMessageContentAndStatusAsync(
                                assistantMsgId,
                                accumulatedResponse.ToString(),
                                Orbit.Services.Ai.Persistence.AiGenerationStatus.Streaming
                            ),
                            $"UpdateMessageContentAndStatusAsync({assistantMsgId})");
                    }
                    tokensSinceCheckpoint = 0;
                    checkpointStopwatch.Restart();
                }

                if (isAntigravity)
                {
                    // Emit Antigravity response directly without Qwen-specific fence hiding
                    TokenReceived?.Invoke(chunk);
                    continue;
                }

                // Combine any held-back incomplete fence prefix with the incoming chunk (Local Qwen only)
                string currentChunk = pendingFenceBuffer + chunk;
                pendingFenceBuffer = string.Empty;

                int offset = 0;
                while (offset < currentChunk.Length)
                {
                    if (!insideFsBlock)
                    {
                        int fenceIndex = currentChunk.IndexOf("```", offset, StringComparison.Ordinal);
                        if (fenceIndex < 0)
                        {
                            // Check if the tail ends with partial fence characters (` or ``)
                            if (currentChunk.EndsWith("``"))
                            {
                                int emitLen = currentChunk.Length - 2 - offset;
                                if (emitLen > 0)
                                {
                                    TokenReceived?.Invoke(currentChunk.Substring(offset, emitLen));
                                }
                                pendingFenceBuffer = "``";
                            }
                            else if (currentChunk.EndsWith("`"))
                            {
                                int emitLen = currentChunk.Length - 1 - offset;
                                if (emitLen > 0)
                                {
                                    TokenReceived?.Invoke(currentChunk.Substring(offset, emitLen));
                                }
                                pendingFenceBuffer = "`";
                            }
                            else
                            {
                                TokenReceived?.Invoke(currentChunk.Substring(offset));
                            }
                            break;
                        }
                        else
                        {
                            // Emit text prior to fence
                            if (fenceIndex > offset)
                            {
                                TokenReceived?.Invoke(currentChunk.Substring(offset, fenceIndex - offset));
                            }

                            // Check if we have the newline following ``` to check fence language tag
                            int newlineAfterFence = currentChunk.IndexOf('\n', fenceIndex);
                            if (newlineAfterFence < 0)
                            {
                                // Header not complete in this chunk; buffer the remainder
                                pendingFenceBuffer = currentChunk.Substring(fenceIndex);
                                break;
                            }

                            string header = currentChunk.Substring(fenceIndex, newlineAfterFence - fenceIndex + 1).Trim().ToLowerInvariant();
                            if (header.Contains("filesystem") ||
                                header.Equals("```json", StringComparison.OrdinalIgnoreCase) ||
                                header.Equals("```", StringComparison.OrdinalIgnoreCase))
                            {
                                insideFsBlock = true;
                                offset = newlineAfterFence + 1;
                            }
                            else
                            {
                                // Normal code block (not filesystem), emit it
                                TokenReceived?.Invoke(currentChunk.Substring(fenceIndex, newlineAfterFence - fenceIndex + 1));
                                offset = newlineAfterFence + 1;
                            }
                        }
                    }
                    else
                    {
                        // Inside filesystem block, look for closing ```
                        int closingFence = currentChunk.IndexOf("```", offset, StringComparison.Ordinal);
                        if (closingFence < 0)
                        {
                            // Entire remainder of chunk is inside the filesystem block, hide it
                            break;
                        }

                        // Closing fence reached! Advance past ``` and any newline
                        int nextOffset = closingFence + 3;
                        if (nextOffset < currentChunk.Length && currentChunk[nextOffset] == '\r') nextOffset++;
                        if (nextOffset < currentChunk.Length && currentChunk[nextOffset] == '\n') nextOffset++;

                        insideFsBlock = false;
                        offset = nextOffset;
                    }
                }
            }

            string fullResponse = accumulatedResponse.ToString().Trim();
            OrbitLogger.Info(LogCategory, $"AI generation completed ({fullResponse.Length} chars).");

            if (!isAntigravity)
            {
                // If there's any remaining buffered non-fs text, emit it
                if (!insideFsBlock && !string.IsNullOrEmpty(pendingFenceBuffer))
                {
                    TokenReceived?.Invoke(pendingFenceBuffer);
                    pendingFenceBuffer = string.Empty;
                }

                // Process any structured filesystem actions if present (Local Qwen only)
                fullResponse = await ProcessFileSystemActionsIfPresentAsync(fullResponse, linkedCts.Token).ConfigureAwait(false);

                // Safety & Honesty Guardrail: Catch any hallucinated deletion/removal claims (Local Qwen only)
                if (Regex.IsMatch(fullResponse, @"(?:✓\s*)?(?:deleted|removed|erased|trashed)\s+(?:the\s+)?(?:folder|directory|file|it)\b", RegexOptions.IgnoreCase) ||
                    (Regex.IsMatch(transcription, @"\b(?:delete|remove|erase|trash)\s+(?:it|the\s+(?:folder|directory|file)|[a-zA-Z0-9_\-\.]+)\b", RegexOptions.IgnoreCase) &&
                     Regex.IsMatch(fullResponse, @"\b(?:deleted|removed|erased)\b", RegexOptions.IgnoreCase)))
                {
                    OrbitLogger.Warn(LogCategory, $"Intercepted hallucinated deletion claim in response: '{fullResponse}'");
                    fullResponse = "I cannot delete files or folders. File and folder deletion is disabled in ORBIT for safety.";
                }
            }

            lock (_stateLock)
            {
                _conversationHistory.Add(new("user", transcription));
                _conversationHistory.Add(new("assistant", fullResponse));
                while (_conversationHistory.Count > 6)
                {
                    _conversationHistory.RemoveAt(0);
                }
            }

            if (_conversationRepository != null)
            {
                try
                {
                    await _conversationRepository.UpdateMessageContentAndStatusAsync(
                        assistantMsgId,
                        fullResponse,
                        Orbit.Services.Ai.Persistence.AiGenerationStatus.Completed
                    ).ConfigureAwait(false);
                }
                catch (Exception pEx)
                {
                    OrbitLogger.Warn(LogCategory, $"Failed to update completed message status in SQLite: {pEx.Message}");
                }
            }

            GenerationCompleted?.Invoke(fullResponse);
            return fullResponse;
        }
        catch (OperationCanceledException)
        {
            OrbitLogger.Info(LogCategory, "AI generation was cancelled.");
            if (_conversationRepository != null)
            {
                try
                {
                    await _conversationRepository.UpdateMessageContentAndStatusAsync(
                        assistantMsgId,
                        accumulatedResponse.ToString(),
                        Orbit.Services.Ai.Persistence.AiGenerationStatus.Cancelled
                    ).ConfigureAwait(false);
                }
                catch { }
            }
            GenerationFailed?.Invoke("Generation cancelled.");
            return string.Empty;
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"AI generation failed: {ex.Message}", ex);
            if (_conversationRepository != null)
            {
                try
                {
                    await _conversationRepository.UpdateMessageContentAndStatusAsync(
                        assistantMsgId,
                        accumulatedResponse.ToString(),
                        Orbit.Services.Ai.Persistence.AiGenerationStatus.Failed,
                        metadataJson: System.Text.Json.JsonSerializer.Serialize(new { error = ex.Message })
                    ).ConfigureAwait(false);
                }
                catch { }
            }
            string errorMsg = isAntigravity
                ? $"Google Antigravity error: {ex.Message}"
                : "Sorry, I ran into an issue connecting to my local AI engine.";
            GenerationFailed?.Invoke(errorMsg);
            return errorMsg;
        }
        finally
        {
            lock (_stateLock)
            {
                IsGenerating = false;
            }
            _legacyLifecycleManager?.NotifyGenerationCompleted();
        }
    }

    public async Task<CommandResult?> ConfirmClarificationAsync()
    {
        CommandIntent? pending;
        lock (_stateLock)
        {
            pending = _pendingClarification;
        }

        if (pending == null) return null;

        // If this is an active multi-step code generation confirmation step
        if (pending.Type == CommandType.GenerateCode && pending.CodeGenData != null)
        {
            return await AdvanceCodeGenerationConfirmationAsync(pending).ConfigureAwait(false);
        }

        lock (_stateLock)
        {
            _pendingClarification = null;
        }

        var actionToRun = pending.PendingAction ?? pending;
        OrbitLogger.Info(LogCategory, $"Clarification confirmed (YES). Dispatching pending action: {actionToRun.Type} -> '{actionToRun.Target}'");

        ClarificationDismissed?.Invoke();

        if (_commandExecutor != null)
        {
            var result = await _commandExecutor.ExecuteAsync(actionToRun).ConfigureAwait(false);
            TokenReceived?.Invoke(result.Message);
            GenerationCompleted?.Invoke(result.Message);
            return result;
        }

        return null;
    }

    private async Task<string> StartCodeGenerationWorkflowAsync(CommandIntent intent, CancellationToken cancellationToken)
    {
        var data = intent.CodeGenData!;

        // 1. Check unsupported language
        if (data.Language == CodeLanguage.Unsupported)
        {
            string unsupportedMsg = $"File generation currently supports C and Python only ({data.UnsupportedLanguageName} is not supported).";
            OrbitLogger.Info(LogCategory, unsupportedMsg);
            TokenReceived?.Invoke(unsupportedMsg);
            GenerationCompleted?.Invoke(unsupportedMsg);
            lock (_stateLock) { IsGenerating = false; }
            _legacyLifecycleManager?.NotifyGenerationCompleted();
            return unsupportedMsg;
        }

        // 2. Check omitted / unknown language
        if (data.Language == CodeLanguage.Unknown)
        {
            var updatedData = data with { Stage = CodeGenerationStage.AwaitingLanguageClarification };
            var updatedIntent = intent with { CodeGenData = updatedData, ClarificationPrompt = "Which language would you like to use, C or Python?" };
            PendingClarification = updatedIntent;

            string prompt = updatedIntent.ClarificationPrompt;
            OrbitLogger.Info(LogCategory, $"Prompting language choice: '{prompt}'");
            ClarificationRequested?.Invoke(updatedIntent);
            lock (_stateLock) { IsGenerating = false; }
            _legacyLifecycleManager?.NotifyGenerationCompleted();
            return prompt;
        }

        // 3. Validate Destination
        var (isValid, canonical, displayLocation, error) = _codeGenService.ValidateAndResolveDestination(data.DestinationFolder);
        if (!isValid || string.IsNullOrEmpty(canonical))
        {
            string rejectMsg = $"I can only save files to your Desktop or Documents folders for security. ({error ?? "Invalid path"})";
            OrbitLogger.Warn(LogCategory, $"Rejected destination '{data.DestinationFolder}': {rejectMsg}");
            TokenReceived?.Invoke(rejectMsg);
            GenerationCompleted?.Invoke(rejectMsg);
            lock (_stateLock) { IsGenerating = false; }
            _legacyLifecycleManager?.NotifyGenerationCompleted();
            return rejectMsg;
        }

        // 4. Check if directory exists
        if (!_codeGenService.DirectoryExists(canonical))
        {
            string folderName = Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string rootName = displayLocation?.Split('→')[0].Trim() ?? "Desktop";
            string prompt = $"The {folderName} folder doesn't exist on your {rootName}. Should I create it?";

            var updatedData = data with
            {
                Stage = CodeGenerationStage.AwaitingFolderCreationConfirmation,
                ResolvedFolderPath = canonical,
                DisplayLocation = displayLocation
            };
            var updatedIntent = intent with { CodeGenData = updatedData, ClarificationPrompt = prompt };
            PendingClarification = updatedIntent;

            OrbitLogger.Info(LogCategory, $"Prompting folder creation: '{prompt}'");
            ClarificationRequested?.Invoke(updatedIntent);
            lock (_stateLock) { IsGenerating = false; }
            _legacyLifecycleManager?.NotifyGenerationCompleted();
            return prompt;
        }

        // 5. Directory exists -> Prompt destination confirmation
        {
            string prompt = $"Save it in {displayLocation}. Is that correct?";
            var updatedData = data with
            {
                Stage = CodeGenerationStage.AwaitingDestinationConfirmation,
                ResolvedFolderPath = canonical,
                DisplayLocation = displayLocation
            };
            var updatedIntent = intent with { CodeGenData = updatedData, ClarificationPrompt = prompt };
            PendingClarification = updatedIntent;

            OrbitLogger.Info(LogCategory, $"Prompting destination confirmation: '{prompt}'");
            ClarificationRequested?.Invoke(updatedIntent);
            lock (_stateLock) { IsGenerating = false; }
            _legacyLifecycleManager?.NotifyGenerationCompleted();
            return prompt;
        }
    }

    private async Task<CommandResult?> AdvanceCodeGenerationConfirmationAsync(CommandIntent pending)
    {
        var data = pending.CodeGenData!;

        switch (data.Stage)
        {
            case CodeGenerationStage.AwaitingFolderCreationConfirmation:
            {
                bool created = _codeGenService.CreateDirectorySafely(data.ResolvedFolderPath!);
                if (!created)
                {
                    string failMsg = "Could not create the folder. Where would you like to save it instead?";
                    TokenReceived?.Invoke(failMsg);
                    GenerationCompleted?.Invoke(failMsg);
                    return new CommandResult(false, failMsg, pending);
                }

                string fileName = data.ProposedFileName ?? _codeGenService.SuggestFileName(data.Purpose, data.Language);
                string prompt = $"Folder created. I'll name it `{fileName}`. Is that okay?";

                var nextData = data with
                {
                    Stage = CodeGenerationStage.AwaitingFileNameConfirmation,
                    ProposedFileName = fileName
                };
                var nextIntent = pending with { CodeGenData = nextData, ClarificationPrompt = prompt };
                PendingClarification = nextIntent;

                ClarificationRequested?.Invoke(nextIntent);
                return new CommandResult(true, prompt, nextIntent);
            }

            case CodeGenerationStage.AwaitingDestinationConfirmation:
            {
                string fileName = data.ProposedFileName ?? _codeGenService.SuggestFileName(data.Purpose, data.Language);
                string prompt = $"I'll name it `{fileName}`. Is that okay?";

                var nextData = data with
                {
                    Stage = CodeGenerationStage.AwaitingFileNameConfirmation,
                    ProposedFileName = fileName
                };
                var nextIntent = pending with { CodeGenData = nextData, ClarificationPrompt = prompt };
                PendingClarification = nextIntent;

                ClarificationRequested?.Invoke(nextIntent);
                return new CommandResult(true, prompt, nextIntent);
            }

            case CodeGenerationStage.AwaitingFileNameConfirmation:
            {
                string targetFile = Path.Combine(data.ResolvedFolderPath!, data.ProposedFileName!);
                if (_codeGenService.FileExists(targetFile))
                {
                    string conflictPrompt = $"`{data.ProposedFileName}` already exists. Do you want to overwrite it?";
                    var nextData = data with { Stage = CodeGenerationStage.AwaitingOverwriteConfirmation };
                    var nextIntent = pending with { CodeGenData = nextData, ClarificationPrompt = conflictPrompt };
                    PendingClarification = nextIntent;

                    ClarificationRequested?.Invoke(nextIntent);
                    return new CommandResult(true, conflictPrompt, nextIntent);
                }

                PendingClarification = null;
                ClarificationDismissed?.Invoke();
                return await ExecuteCodeGenerationAsync(data).ConfigureAwait(false);
            }

            case CodeGenerationStage.AwaitingOverwriteConfirmation:
            {
                PendingClarification = null;
                ClarificationDismissed?.Invoke();
                return await ExecuteCodeGenerationAsync(data with { OverwriteApproved = true }).ConfigureAwait(false);
            }

            default:
                return null;
        }
    }

    private async Task<string> HandleCodeGenerationResponseAsync(string text, CommandIntent pending, CancellationToken cancellationToken)
    {
        var data = pending.CodeGenData!;
        string cleanSpoken = text.Trim().ToLowerInvariant();

        OrbitLogger.Info(LogCategory, $"Handling code generation response in stage {data.Stage}: '{text}'");

        // 1. Redirection check
        if (_commandParser != null)
        {
            var checkIntent = _commandParser.Parse(text);
            if (checkIntent.Type != CommandType.Unknown && checkIntent.Type != CommandType.GenerateCode && checkIntent.Confidence >= 0.85f)
            {
                OrbitLogger.Info(LogCategory, $"User redirected conversation away from code generation to: {checkIntent.Type}");
                PendingClarification = null;
                ClarificationDismissed?.Invoke();
                if (_commandExecutor != null)
                {
                    var res = await _commandExecutor.ExecuteAsync(checkIntent, cancellationToken).ConfigureAwait(false);
                    TokenReceived?.Invoke(res.Message);
                    GenerationCompleted?.Invoke(res.Message);
                    return res.Message;
                }
            }
        }

        // 2. Affirmative check
        if (IsAffirmativeResponse(text))
        {
            var res = await AdvanceCodeGenerationConfirmationAsync(pending).ConfigureAwait(false);
            return res?.Message ?? string.Empty;
        }

        // 3. Stage-specific logic:
        switch (data.Stage)
        {
            case CodeGenerationStage.AwaitingLanguageClarification:
            {
                var lang = _codeGenService.ParseLanguage(text, out string? unsupp);
                if (lang == CodeLanguage.Unsupported)
                {
                    string msg = $"File generation currently supports C and Python only ({unsupp} is not supported). Which would you like?";
                    TokenReceived?.Invoke(msg);
                    GenerationCompleted?.Invoke(msg);
                    return msg;
                }
                if (lang == CodeLanguage.C || lang == CodeLanguage.Python)
                {
                    var nextIntent = pending with { CodeGenData = data with { Language = lang } };
                    PendingClarification = null;
                    return await StartCodeGenerationWorkflowAsync(nextIntent, cancellationToken).ConfigureAwait(false);
                }

                string reprompt = "Please specify C or Python.";
                TokenReceived?.Invoke(reprompt);
                GenerationCompleted?.Invoke(reprompt);
                return reprompt;
            }

            case CodeGenerationStage.AwaitingDestinationConfirmation:
            case CodeGenerationStage.AwaitingFolderCreationConfirmation:
            {
                if (IsNegativeResponse(text))
                {
                    string askWhere = "Where would you like to save it instead?";
                    var nextIntent = pending with { ClarificationPrompt = askWhere };
                    PendingClarification = nextIntent;
                    ClarificationRequested?.Invoke(nextIntent);
                    return askWhere;
                }

                string corrected = CleanDestinationCorrection(text);
                var (isValid, canonical, displayLocation, error) = _codeGenService.ValidateAndResolveDestination(corrected);
                if (!isValid || string.IsNullOrEmpty(canonical))
                {
                    string invalidMsg = $"Invalid location: {error} Please choose Desktop or Documents.";
                    TokenReceived?.Invoke(invalidMsg);
                    GenerationCompleted?.Invoke(invalidMsg);
                    return invalidMsg;
                }

                if (!_codeGenService.DirectoryExists(canonical))
                {
                    string folderName = Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    string rootName = displayLocation?.Split('→')[0].Trim() ?? "Desktop";
                    string prompt = $"The {folderName} folder doesn't exist on your {rootName}. Should I create it?";

                    var nextData = data with
                    {
                        Stage = CodeGenerationStage.AwaitingFolderCreationConfirmation,
                        DestinationFolder = corrected,
                        ResolvedFolderPath = canonical,
                        DisplayLocation = displayLocation
                    };
                    var nextIntent = pending with { CodeGenData = nextData, ClarificationPrompt = prompt };
                    PendingClarification = nextIntent;

                    ClarificationRequested?.Invoke(nextIntent);
                    return prompt;
                }
                else
                {
                    string prompt = $"Save it in {displayLocation}. Is that correct?";
                    var nextData = data with
                    {
                        Stage = CodeGenerationStage.AwaitingDestinationConfirmation,
                        DestinationFolder = corrected,
                        ResolvedFolderPath = canonical,
                        DisplayLocation = displayLocation
                    };
                    var nextIntent = pending with { CodeGenData = nextData, ClarificationPrompt = prompt };
                    PendingClarification = nextIntent;

                    ClarificationRequested?.Invoke(nextIntent);
                    return prompt;
                }
            }

            case CodeGenerationStage.AwaitingFileNameConfirmation:
            {
                if (IsNegativeResponse(text))
                {
                    string askName = "What filename would you like to use?";
                    var nextIntent = pending with { ClarificationPrompt = askName };
                    PendingClarification = nextIntent;
                    ClarificationRequested?.Invoke(nextIntent);
                    return askName;
                }

                string candidateName = CleanFileNameCorrection(text);
                var (isValid, sanitized, error) = _codeGenService.ValidateFileName(candidateName, data.Language);
                if (!isValid || string.IsNullOrEmpty(sanitized))
                {
                    string invalidMsg = $"Invalid filename: {error}";
                    TokenReceived?.Invoke(invalidMsg);
                    GenerationCompleted?.Invoke(invalidMsg);
                    return invalidMsg;
                }

                string targetFile = Path.Combine(data.ResolvedFolderPath!, sanitized);
                if (_codeGenService.FileExists(targetFile))
                {
                    string conflictPrompt = $"`{sanitized}` already exists. Do you want to overwrite it?";
                    var nextData = data with { ProposedFileName = sanitized, Stage = CodeGenerationStage.AwaitingOverwriteConfirmation };
                    var nextIntent = pending with { CodeGenData = nextData, ClarificationPrompt = conflictPrompt };
                    PendingClarification = nextIntent;

                    ClarificationRequested?.Invoke(nextIntent);
                    return conflictPrompt;
                }
                else
                {
                    string prompt = $"I'll name it `{sanitized}`. Is that okay?";
                    var nextData = data with { ProposedFileName = sanitized, Stage = CodeGenerationStage.AwaitingFileNameConfirmation };
                    var nextIntent = pending with { CodeGenData = nextData, ClarificationPrompt = prompt };
                    PendingClarification = nextIntent;

                    ClarificationRequested?.Invoke(nextIntent);
                    return prompt;
                }
            }

            case CodeGenerationStage.AwaitingOverwriteConfirmation:
            {
                if (cleanSpoken.Contains("overwrite") || cleanSpoken.Contains("replace") || IsAffirmativeResponse(text))
                {
                    PendingClarification = null;
                    ClarificationDismissed?.Invoke();
                    var res = await ExecuteCodeGenerationAsync(data with { OverwriteApproved = true }).ConfigureAwait(false);
                    return res.Message;
                }

                if (cleanSpoken.Contains("save as new") || cleanSpoken.Contains("new") || cleanSpoken.Contains("another") || cleanSpoken.Contains("rename"))
                {
                    string newName = _codeGenService.GetNextAvailableFileName(data.ResolvedFolderPath!, data.ProposedFileName!);
                    PendingClarification = null;
                    ClarificationDismissed?.Invoke();
                    var res = await ExecuteCodeGenerationAsync(data with { ProposedFileName = newName }).ConfigureAwait(false);
                    return res.Message;
                }

                PendingClarification = null;
                ClarificationDismissed?.Invoke();
                string cancelMsg = "File creation cancelled.";
                TokenReceived?.Invoke(cancelMsg);
                GenerationCompleted?.Invoke(cancelMsg);
                return cancelMsg;
            }

            default:
                PendingClarification = null;
                ClarificationDismissed?.Invoke();
                return string.Empty;
        }
    }

    private static bool IsAffirmativeResponse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string clean = text.Trim().ToLowerInvariant();
        char[] toTrim = ['.', '?', '!', ',', '"', '\'', ';', ':', '-', '—', '~', '`'];
        clean = clean.Trim(toTrim).Trim();

        var exacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "yes", "yeah", "yep", "sure", "correct", "okay", "ok", "confirm",
            "proceed", "do it", "create it", "create the folder", "create folder",
            "overwrite", "replace"
        };
        if (exacts.Contains(clean)) return true;

        // Starts with affirmative prefix: e.g. "yes please", "yes create the folder", "sure go ahead", "yeah do that"
        if (Regex.IsMatch(clean, @"^(?:yes|yeah|yep|sure|okay|ok|correct|confirm)\b", RegexOptions.IgnoreCase))
        {
            if (!Regex.IsMatch(clean, @"\b(?:no|not|don't|dont|cancel|stop)\b", RegexOptions.IgnoreCase))
            {
                return true;
            }
        }

        // Action confirmation phrases: "please create the folder", "create the required folder", "go ahead and create it"
        if (Regex.IsMatch(clean, @"^(?:please\s+)?(?:go\s+ahead\s+(?:and\s+)?)?create\s+(?:the\s+)?(?:required\s+)?folder\b", RegexOptions.IgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsNegativeResponse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string clean = text.Trim().ToLowerInvariant();
        char[] toTrim = ['.', '?', '!', ',', '"', '\'', ';', ':', '-', '—', '~', '`'];
        clean = clean.Trim(toTrim).Trim();

        var exacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "no", "nope", "nah", "cancel", "stop", "don't", "dont", "abort",
            "never mind", "nevermind", "no cancel", "no stop", "no don't"
        };
        if (exacts.Contains(clean)) return true;

        // If it starts with "no" / "nope", check if it provides an alternative destination/filename
        if (Regex.IsMatch(clean, @"^(?:no|nope|nah)\b", RegexOptions.IgnoreCase))
        {
            // If it mentions saving, paths, directories, or renaming, it's a correction, NOT a bare negative
            if (Regex.IsMatch(clean, @"\b(?:save|put|desktop|documents|folder|directory|drive|name|call|[a-z]:)\b", RegexOptions.IgnoreCase))
            {
                return false;
            }

            // Pure cancellation phrase: e.g. "no don't", "no stop"
            if (Regex.IsMatch(clean, @"^(?:no|nope|nah)\s+(?:don't|dont|stop|cancel|abort)\b", RegexOptions.IgnoreCase))
            {
                return true;
            }

            // Very short phrase (e.g. "no please", "no thanks", "no thank you")
            if (Regex.IsMatch(clean, @"^(?:no|nope|nah)(?:\s+(?:please|thanks|thank\s+you|bro|buddy))?$", RegexOptions.IgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string CleanDestinationCorrection(string text)
    {
        string cleaned = Regex.Replace(text, @"^(?:no[, ]*|nope[, ]*|nah[, ]*|actually[, ]*|instead[, ]*)", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"^(?:save(?:\s+it)?\s+(?:in|into|to|on)\s+|put(?:\s+it)?\s+(?:in|into|to|on)\s+|in\s+|on\s+)", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"\s+instead$", "", RegexOptions.IgnoreCase).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? text.Trim() : cleaned;
    }

    private static string CleanFileNameCorrection(string text)
    {
        string cleaned = Regex.Replace(text, @"^(?:no[, ]*|nope[, ]*|nah[, ]*|actually[, ]*)", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"^(?:name\s+it\s+|call\s+it\s+|save(?:\s+it)?\s+as\s+)", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"\s+instead$", "", RegexOptions.IgnoreCase).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? text.Trim() : cleaned;
    }

    private async Task<CommandResult> ExecuteCodeGenerationAsync(CodeGenerationIntentData data)
    {
        lock (_stateLock)
        {
            IsGenerating = true;
        }

        _legacyLifecycleManager?.NotifyGenerationStarted();
        GenerationStarted?.Invoke();

        var resultIntent = new CommandIntent(CommandType.GenerateCode, data.Purpose, 1.0f, Scope: data.DestinationFolder, Target: data.ProposedFileName);
        try
        {
            if (_legacyOllamaClient == null)
            {
                throw new InvalidOperationException("Code generation requires OllamaClient service.");
            }

            var result = await _codeGenService.GenerateAndWriteFileAsync(
                data.ResolvedFolderPath!,
                data.ProposedFileName!,
                data.DisplayLocation ?? data.DestinationFolder,
                data.Purpose,
                data.Language,
                _legacyOllamaClient,
                CancellationToken.None).ConfigureAwait(false);

            if (result.Success)
            {
                TokenReceived?.Invoke(result.Message);
                GenerationCompleted?.Invoke(result.Message);
                return new CommandResult(true, result.Message, resultIntent, result.FilePath);
            }
            else
            {
                GenerationFailed?.Invoke(result.Message);
                return new CommandResult(false, result.Message, resultIntent, result.Error);
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Code generation failed: {ex.Message}", ex);
            string errMsg = $"Failed to create file: {ex.Message}";
            GenerationFailed?.Invoke(errMsg);
            return new CommandResult(false, errMsg, resultIntent, ex.Message);
        }
        finally
        {
            lock (_stateLock)
            {
                IsGenerating = false;
            }
            _legacyLifecycleManager?.NotifyGenerationCompleted();
        }
    }

    public void RejectClarification()
    {
        lock (_stateLock)
        {
            _pendingClarification = null;
        }
        OrbitLogger.Info(LogCategory, "Clarification rejected (NO). Clearing pending action.");
        ClarificationDismissed?.Invoke();
    }

    public void CancelActiveGeneration()
    {
        lock (_stateLock)
        {
            _currentCts?.Cancel();
            _pendingClarification = null;
        }

        if (_backendRegistry?.ActiveProvider is Orbit.Services.Ai.Providers.AntigravityAcpBackendProvider acp &&
            !string.IsNullOrEmpty(CurrentConversationId))
        {
            acp.CancelConversation(CurrentConversationId);
        }
        else
        {
            _backendRegistry?.ActiveProvider.CancelActiveGeneration();
        }
    }

    public void ResetConversation()
    {
        lock (_stateLock)
        {
            CurrentConversationId = null;
            _conversationHistory.Clear();
            _pendingClarification = null;
        }
        OrbitLogger.Debug(LogCategory, "Conversation context reset.");
    }

    private async Task<string> ProcessFileSystemActionsIfPresentAsync(string rawResponse, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            return rawResponse;
        }

        var match = Regex.Match(rawResponse, @"```(?:filesystem|json)?\s*(\{[\s\S]*?\}|\[[\s\S]*?\])\s*```", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            match = Regex.Match(rawResponse, @"```(?:filesystem|json)?\s*(\{[\s\S]*?\}|\[[\s\S]*?\])", RegexOptions.IgnoreCase);
        }
        if (!match.Success)
        {
            match = Regex.Match(rawResponse, @"(\{[\s\r\n]*""(?:operations|action)""[\s\S]*?\})", RegexOptions.IgnoreCase);
        }

        if (!match.Success)
        {
            return rawResponse;
        }

        string jsonStr = match.Groups[1].Value.Trim();
        var actionsToExecute = new List<FileSystemAction>();

        try
        {
            using var doc = JsonDocument.Parse(jsonStr);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("operations", out var ops) && ops.ValueKind == JsonValueKind.Array)
                {
                    foreach (var opElem in ops.EnumerateArray())
                    {
                        var parsed = ParseSingleFsAction(opElem);
                        if (parsed != null) actionsToExecute.Add(parsed);
                    }
                }
                else
                {
                    var parsed = ParseSingleFsAction(root);
                    if (parsed != null) actionsToExecute.Add(parsed);
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var opElem in root.EnumerateArray())
                {
                    var parsed = ParseSingleFsAction(opElem);
                    if (parsed != null) actionsToExecute.Add(parsed);
                }
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to parse filesystem action block JSON: {ex.Message}");
            return rawResponse;
        }

        if (actionsToExecute.Count == 0)
        {
            return rawResponse;
        }

        OrbitLogger.Info(LogCategory, $"Executing {actionsToExecute.Count} filesystem actions from AI response...");
        var outcomes = new List<string>();

        foreach (var action in actionsToExecute)
        {
            var result = await _fileSystemService.ExecuteActionAsync(action, ct).ConfigureAwait(false);
            if (result.Success)
            {
                switch (action.Operation)
                {
                    case FileSystemOperationType.CreateDirectory:
                        outcomes.Add($"✓ Created folder: `{result.TargetPath}`");
                        break;
                    case FileSystemOperationType.CreateFile:
                        bool isEmp = string.IsNullOrEmpty(action.Content);
                        outcomes.Add(isEmp
                            ? $"✓ Created empty file: `{result.TargetPath}`"
                            : $"✓ Created file: `{result.TargetPath}`");
                        break;
                    case FileSystemOperationType.ReadFile:
                        outcomes.Add($"✓ Read file `{result.TargetPath}` ({result.Content?.Length ?? 0} characters):\n```text\n{result.Content}\n```");
                        break;
                    case FileSystemOperationType.AppendToFile:
                        outcomes.Add($"✓ Appended content to `{result.TargetPath}`");
                        break;
                    case FileSystemOperationType.DirectoryExists:
                    case FileSystemOperationType.FileExists:
                        outcomes.Add(result.Message.StartsWith("✓") ? result.Message : $"✓ {result.Message}");
                        break;
                    case FileSystemOperationType.ListDirectory:
                        string entriesStr = (result.Entries != null && result.Entries.Count > 0)
                            ? string.Join("\n", result.Entries.Select(e => $"  - {e}"))
                            : "  (Empty folder)";
                        outcomes.Add($"✓ Contents of `{result.TargetPath}`:\n{entriesStr}");
                        break;
                    default:
                        outcomes.Add(result.Message.StartsWith("✓") ? result.Message : $"✓ {result.Message}");
                        break;
                }
            }
            else
            {
                outcomes.Add($"⚠ Could not complete operation on `{action.Path}`: {result.Message}");
            }
        }

        string executionSummary = string.Join("\n\n", outcomes);
        string cleaned = rawResponse.Remove(match.Index, match.Length).Trim();

        // Strip orphaned conversational suffixes like "contains:", "with content:", "contains: ```"
        cleaned = Regex.Replace(cleaned, @"(?:contains|content|with\s+content)\s*:\s*```?$", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"(?:contains|content|with\s+content)\s*:\s*$", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"^```[a-zA-Z0-9_\-]*\s*", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"```\s*$", "", RegexOptions.IgnoreCase).Trim();

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return executionSummary;
        }

        return $"{executionSummary}\n\n{cleaned}";
    }

    private static FileSystemAction? ParseSingleFsAction(JsonElement elem)
    {
        if (elem.ValueKind != JsonValueKind.Object) return null;

        string? opStr = null;
        if (elem.TryGetProperty("action", out var pAction)) opStr = pAction.GetString();
        else if (elem.TryGetProperty("operation", out var pOp)) opStr = pOp.GetString();
        else if (elem.TryGetProperty("type", out var pType)) opStr = pType.GetString();

        if (string.IsNullOrWhiteSpace(opStr)) return null;

        string opLower = opStr.ToLowerInvariant();
        FileSystemOperationType opType;
        if (opLower.Contains("list") || opLower.Contains("ls"))
        {
            opType = FileSystemOperationType.ListDirectory;
        }
        else if (opLower.Contains("dir") || opLower.Contains("folder") || opLower.Contains("mkdir"))
        {
            opType = opLower.Contains("exist") ? FileSystemOperationType.DirectoryExists : FileSystemOperationType.CreateDirectory;
        }
        else if (opLower.Contains("read") || opLower.Contains("cat"))
        {
            opType = FileSystemOperationType.ReadFile;
        }
        else if (opLower.Contains("append"))
        {
            opType = FileSystemOperationType.AppendToFile;
        }
        else if (opLower.Contains("exist"))
        {
            opType = FileSystemOperationType.FileExists;
        }
        else
        {
            opType = FileSystemOperationType.CreateFile;
        }

        string location = "Desktop";
        if (elem.TryGetProperty("location", out var pLoc) && !string.IsNullOrWhiteSpace(pLoc.GetString()))
        {
            location = pLoc.GetString()!;
        }

        string path = string.Empty;
        if (elem.TryGetProperty("path", out var pPath)) path = pPath.GetString() ?? string.Empty;
        else if (elem.TryGetProperty("name", out var pName)) path = pName.GetString() ?? string.Empty;
        else if (elem.TryGetProperty("file", out var pFile)) path = pFile.GetString() ?? string.Empty;
        else if (elem.TryGetProperty("filename", out var pFilename)) path = pFilename.GetString() ?? string.Empty;

        path = path.Trim('\"', '\'', ' ', '\t');

        // For list directory, if path is empty, default path to the location itself so target name is descriptive
        if (opType == FileSystemOperationType.ListDirectory && string.IsNullOrWhiteSpace(path))
        {
            path = location;
        }

        if (opType == FileSystemOperationType.CreateFile && !Path.HasExtension(path) && !string.IsNullOrWhiteSpace(path))
        {
            path += ".txt";
        }

        string? content = null;
        if (elem.TryGetProperty("content", out var pContent)) content = pContent.GetString();
        else if (elem.TryGetProperty("text", out var pText)) content = pText.GetString();

        bool overwrite = false;
        if (elem.TryGetProperty("overwrite", out var pOverwrite) && pOverwrite.ValueKind == JsonValueKind.True)
        {
            overwrite = true;
        }

        return new FileSystemAction(opType, location, path, content, overwrite);
    }

    internal static string? ExtractSpokenAppQuery(string rawTranscription)
    {
        if (string.IsNullOrWhiteSpace(rawTranscription)) return null;
        string cleaned = Regex.Replace(
            rawTranscription.Trim(),
            @"^(?:(?:the|a|an|uh|um|hey|hi|orbit|okay|ok|so|just|now|please|can\s+you|could\s+you|would\s+you)\s+)+",
            string.Empty,
            RegexOptions.IgnoreCase).Trim();

        var m = Regex.Match(cleaned, @"^(?:(?:open|start)\s+(?:up\s+)?|launch\s+|run\s+|operate\s+)(.+)$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;

        string target = m.Groups[1].Value.Trim().TrimEnd('.', '!', '?');
        if (target.StartsWith("the ", StringComparison.OrdinalIgnoreCase)) target = target[4..].Trim();
        if (target.StartsWith("my ", StringComparison.OrdinalIgnoreCase)) target = target[3..].Trim();
        target = Regex.Replace(target, @"\s+(?:app|application|program|please|for\s+me)$", string.Empty, RegexOptions.IgnoreCase).Trim();
        return string.IsNullOrWhiteSpace(target) ? null : target;
    }

    internal static void ObserveBackgroundTask(Task task, string operationName)
    {
        if (task == null) return;
        _ = task.ContinueWith(
            t =>
            {
                var ex = t.Exception?.GetBaseException();
                OrbitLogger.Warn(LogCategory, $"Background task '{operationName}' failed: {ex?.Message ?? "Unknown error"}");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelActiveGeneration();
        _currentCts?.Dispose();
        _currentCts = null;
    }
}
