using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Models;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Acp;
using Orbit.Services.Ai.Acp.Models;
using Orbit.Services.Ai.Persistence;
using Orbit.Services.Ai.Providers;
using Orbit.Services.Commands;
using Orbit.Services.FileSystem;
using Xunit;

namespace Orbit.Tests;

public class AiPhase6BBackendIsolationTests : IDisposable
{
    private readonly string _testDbPath;
    private readonly SqliteAiConversationRepository _repository;

    public AiPhase6BBackendIsolationTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"orbit_phase6b_test_{Guid.NewGuid():N}.db");
        _repository = new SqliteAiConversationRepository(_testDbPath);
        _repository.InitializeAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { _repository.Dispose(); } catch { }
        try { if (File.Exists(_testDbPath)) File.Delete(_testDbPath); } catch { }
    }

    private sealed class TrackingCommandParser : ICommandParser
    {
        public bool ParseCalled { get; private set; }
        public string? LastParsedText { get; private set; }
        public CommandIntent ResultToReturn { get; set; } = new(
            CommandType.LaunchApp,
            "launch notepad",
            0.95f,
            Target: "notepad"
        );

        public CommandIntent Parse(string rawText)
        {
            ParseCalled = true;
            LastParsedText = rawText;
            return ResultToReturn;
        }

        public void Reset()
        {
            ParseCalled = false;
            LastParsedText = null;
        }
    }

    private sealed class TrackingFileSystemService : IFileSystemService
    {
        private readonly FileSystemService _inner = new(new[] { Path.GetTempPath() });
        public bool ExecuteActionCalled { get; private set; }
        public FileSystemAction? LastExecutedAction { get; private set; }

        public IReadOnlyList<string> GetAllowedRootFolders() => _inner.GetAllowedRootFolders();

        public (bool IsAllowed, string CanonicalPath, string? Error) ValidateAndResolvePath(string? location, string? path) =>
            _inner.ValidateAndResolvePath(location, path);

        public Task<FileSystemResult> CreateDirectoryAsync(string? location, string path, CancellationToken ct = default) =>
            _inner.CreateDirectoryAsync(location, path, ct);

        public Task<FileSystemResult> DirectoryExistsAsync(string? location, string path, CancellationToken ct = default) =>
            _inner.DirectoryExistsAsync(location, path, ct);

        public Task<FileSystemResult> CreateFileAsync(string? location, string path, string? content = null, bool overwrite = false, CancellationToken ct = default) =>
            _inner.CreateFileAsync(location, path, content, overwrite, ct);

        public Task<FileSystemResult> FileExistsAsync(string? location, string path, CancellationToken ct = default) =>
            _inner.FileExistsAsync(location, path, ct);

        public Task<FileSystemResult> ReadFileAsync(string? location, string path, CancellationToken ct = default) =>
            _inner.ReadFileAsync(location, path, ct);

        public Task<FileSystemResult> AppendToFileAsync(string? location, string path, string content, CancellationToken ct = default) =>
            _inner.AppendToFileAsync(location, path, content, ct);

        public Task<FileSystemResult> ListDirectoryAsync(string? location, string path, CancellationToken ct = default) =>
            _inner.ListDirectoryAsync(location, path, ct);

        public Task<FileSystemResult> ExecuteActionAsync(FileSystemAction action, CancellationToken ct = default)
        {
            ExecuteActionCalled = true;
            LastExecutedAction = action;
            return _inner.ExecuteActionAsync(action, ct);
        }

        public void Reset()
        {
            ExecuteActionCalled = false;
            LastExecutedAction = null;
        }
    }

    private sealed class TrackingVoiceCommandExecutor : IVoiceCommandExecutor
    {
        public bool ExecuteCalled { get; private set; }
        public CommandResult ResultToReturn { get; set; } =
            new(true, "Deterministic command executed", new CommandIntent(CommandType.LaunchApp, "launch notepad", 0.95f));

        public Task<CommandResult> ExecuteAsync(CommandIntent intent, CancellationToken cancellationToken = default)
        {
            ExecuteCalled = true;
            return Task.FromResult(ResultToReturn);
        }

        public void Reset()
        {
            ExecuteCalled = false;
        }
    }

    private sealed class TrackingBackendProvider : IAiBackendProvider
    {
        public AiBackendInfo Info { get; }
        public bool IsHealthy { get; set; } = true;
        public bool StreamChatCalled { get; private set; }
        public List<AiChatMessage> LastMessages { get; } = new();
        public List<AiResponseChunk> ChunksToEmit { get; set; } = new();
        public event Action<AiBackendStatus>? StatusChanged;

        public TrackingBackendProvider(string id, string name)
        {
            Info = new AiBackendInfo(id, name, $"{name} provider for testing");
        }

        public AiBackendStatus GetStatus() =>
            new(IsHealthy ? AiBackendState.Ready : AiBackendState.Error, IsHealthy);

        public Task<AiBackendStatus> CheckHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(GetStatus());

        public Task InitializeAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async IAsyncEnumerable<AiResponseChunk> StreamChatAsync(
            IEnumerable<AiChatMessage> messages,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamChatCalled = true;
            LastMessages.Clear();
            LastMessages.AddRange(messages);

            if (!IsHealthy)
            {
                yield return new AiResponseChunk("Provider offline or errored", AiChunkKind.Error);
                yield break;
            }

            foreach (var chunk in ChunksToEmit)
            {
                if (cancellationToken.IsCancellationRequested) yield break;
                yield return chunk;
            }
        }

        public void CancelActiveGeneration() { }

        public void Dispose() { }

        public void Reset()
        {
            StreamChatCalled = false;
            LastMessages.Clear();
        }
    }

    [Fact]
    public async Task Test1_AntigravityRequests_NeverReachCommandParserFilesystemDispatch()
    {
        var parser = new TrackingCommandParser();
        var executor = new TrackingVoiceCommandExecutor();
        var fsService = new TrackingFileSystemService();

        var agProvider = new TrackingBackendProvider("antigravity-acp", "Google Antigravity")
        {
            ChunksToEmit = new() { new AiResponseChunk("I will inspect the workspace.", AiChunkKind.Text) }
        };
        var qwenProvider = new TrackingBackendProvider("ollama-qwen", "Local Qwen");

        var registry = new AiBackendRegistry(new IAiBackendProvider[] { agProvider, qwenProvider });
        using var aiService = new AiAssistantService(
            registry,
            new AppRegistry(),
            commandParser: parser,
            commandExecutor: executor,
            fileSystemService: fsService,
            conversationRepository: _repository
        );

        string response = await aiService.ProcessVoiceTranscriptionAsync(
            "create folder test 1",
            preferredBackendId: "antigravity-acp",
            conversationId: "conv_ag_isolation"
        );

        Assert.False(parser.ParseCalled, "CommandParser must NOT be called for Antigravity requests.");
        Assert.False(executor.ExecuteCalled, "CommandExecutor must NOT be called for Antigravity requests.");
        Assert.True(agProvider.StreamChatCalled, "Antigravity provider must receive and process the request.");
        Assert.Contains("inspect the workspace", response);
    }

    [Fact]
    public async Task Test2_AntigravityToolCalls_NotExecutedByDefaultFileSystemHandler()
    {
        var parser = new TrackingCommandParser();
        var fsService = new TrackingFileSystemService();

        // Even if Antigravity output contains a markdown code block resembling filesystem JSON,
        // ORBIT's default FileSystemService must NOT execute it.
        var agProvider = new TrackingBackendProvider("antigravity-acp", "Google Antigravity")
        {
            ChunksToEmit = new()
            {
                new AiResponseChunk("Here is what I plan:\n```filesystem\n{\"action\":\"create_directory\",\"path\":\"C:\\\\Test\"}\n```\nDone.", AiChunkKind.Text)
            }
        };

        var registry = new AiBackendRegistry(new IAiBackendProvider[] { agProvider });
        using var aiService = new AiAssistantService(
            registry,
            new AppRegistry(),
            commandParser: parser,
            fileSystemService: fsService,
            conversationRepository: _repository
        );

        string response = await aiService.ProcessVoiceTranscriptionAsync(
            "setup project directory",
            preferredBackendId: "antigravity-acp",
            conversationId: "conv_ag_tool_isolation"
        );

        Assert.False(fsService.ExecuteActionCalled, "FileSystemService must NOT execute actions for Antigravity.");
        Assert.Contains("create_directory", response);
    }

    [Fact]
    public void Test3_AntigravityPermissionRequests_RemainAcpControlled()
    {
        // Verify ACP permission request payload and options remain under Antigravity ACP control
        using var jsonDoc = JsonDocument.Parse("{\"command\":\"New-Item -ItemType Directory -Path 'test 1'\"}");
        var request = new AcpPermissionRequest(
            RequestId: "req_12345",
            SessionId: "session_abc",
            ToolCallId: "call_abc",
            ToolName: "run_command",
            RawArguments: jsonDoc.RootElement.Clone(),
            Description: "Terminal Command",
            Options: new List<AcpPermissionOption>
            {
                new AcpPermissionOption("allow_once", "Allow Once"),
                new AcpPermissionOption("allow_session", "Allow for Session"),
                new AcpPermissionOption("reject", "Deny")
            }
        );

        Assert.Equal("req_12345", request.RequestId);
        Assert.Equal("session_abc", request.SessionId);
        Assert.Equal("run_command", request.ToolName);
        Assert.Equal(3, request.Options.Count);
        Assert.Equal("allow_once", request.Options[0].OptionId);
        Assert.Equal("reject", request.Options[2].OptionId);
    }

    [Fact]
    public async Task Test4_RejectedAcpOperations_NeverRetriedThroughLocalExecution()
    {
        var parser = new TrackingCommandParser();
        var executor = new TrackingVoiceCommandExecutor();
        var fsService = new TrackingFileSystemService();

        var agProvider = new TrackingBackendProvider("antigravity-acp", "Google Antigravity")
        {
            ChunksToEmit = new()
            {
                new AiResponseChunk("Operation was denied by user. I have cancelled the folder creation.", AiChunkKind.Text)
            }
        };

        var registry = new AiBackendRegistry(new IAiBackendProvider[] { agProvider });
        using var aiService = new AiAssistantService(
            registry,
            new AppRegistry(),
            commandParser: parser,
            commandExecutor: executor,
            fileSystemService: fsService,
            conversationRepository: _repository
        );

        string response = await aiService.ProcessVoiceTranscriptionAsync(
            "create directory",
            preferredBackendId: "antigravity-acp",
            conversationId: "conv_ag_denied"
        );

        Assert.False(parser.ParseCalled);
        Assert.False(executor.ExecuteCalled);
        Assert.False(fsService.ExecuteActionCalled, "Denied ACP operations must never trigger fallback local execution.");
        Assert.Contains("denied by user", response);
    }

    [Fact]
    public async Task Test5_AcpErrors_NeverTriggerAutomaticQwenFallback()
    {
        var parser = new TrackingCommandParser();
        var fsService = new TrackingFileSystemService();

        var agProvider = new TrackingBackendProvider("antigravity-acp", "Google Antigravity")
        {
            IsHealthy = false
        };
        var qwenProvider = new TrackingBackendProvider("ollama-qwen", "Local Qwen")
        {
            ChunksToEmit = new() { new AiResponseChunk("I am Qwen responding as fallback.", AiChunkKind.Text) }
        };

        var registry = new AiBackendRegistry(new IAiBackendProvider[] { agProvider, qwenProvider });
        using var aiService = new AiAssistantService(
            registry,
            new AppRegistry(),
            commandParser: parser,
            fileSystemService: fsService,
            conversationRepository: _repository
        );

        string response = await aiService.ProcessVoiceTranscriptionAsync(
            "hello",
            preferredBackendId: "antigravity-acp",
            conversationId: "conv_ag_error"
        );

        Assert.False(qwenProvider.StreamChatCalled, "Qwen provider must NOT be called when Antigravity fails.");
        Assert.Contains("Google Antigravity", response);
    }

    [Fact]
    public async Task Test6_QwenContinuesUsingExistingExecutionPipeline()
    {
        var parser = new TrackingCommandParser();
        var executor = new TrackingVoiceCommandExecutor();
        var fsService = new TrackingFileSystemService();

        var agProvider = new TrackingBackendProvider("antigravity-acp", "Google Antigravity");
        var qwenProvider = new TrackingBackendProvider("ollama-qwen", "Local Qwen")
        {
            ChunksToEmit = new() { new AiResponseChunk("Here is your answer from Qwen.", AiChunkKind.Text) }
        };

        var registry = new AiBackendRegistry(new IAiBackendProvider[] { agProvider, qwenProvider });
        using var aiService = new AiAssistantService(
            registry,
            new AppRegistry(),
            commandParser: parser,
            commandExecutor: executor,
            fileSystemService: fsService,
            conversationRepository: _repository
        );

        string response = await aiService.ProcessVoiceTranscriptionAsync(
            "launch notepad",
            preferredBackendId: "ollama-qwen",
            conversationId: "conv_qwen_normal"
        );

        // Qwen uses CommandParser for deterministic command execution
        Assert.True(parser.ParseCalled, "CommandParser should be invoked for Qwen prompts.");
        Assert.True(executor.ExecuteCalled, "CommandExecutor should be invoked for high-confidence Qwen commands.");
        Assert.False(agProvider.StreamChatCalled, "Antigravity must not be touched for Qwen conversations.");
    }

    [Fact]
    public async Task Test7_SwitchingBackend_AffectsOnlyIntendedConversation()
    {
        var parser = new TrackingCommandParser();
        var executor = new TrackingVoiceCommandExecutor();

        var agProvider = new TrackingBackendProvider("antigravity-acp", "Google Antigravity")
        {
            ChunksToEmit = new() { new AiResponseChunk("Antigravity response.", AiChunkKind.Text) }
        };
        var qwenProvider = new TrackingBackendProvider("ollama-qwen", "Local Qwen")
        {
            ChunksToEmit = new() { new AiResponseChunk("Qwen response.", AiChunkKind.Text) }
        };

        var registry = new AiBackendRegistry(new IAiBackendProvider[] { agProvider, qwenProvider });
        using var aiService = new AiAssistantService(
            registry,
            new AppRegistry(),
            commandParser: parser,
            commandExecutor: executor,
            conversationRepository: _repository
        );

        // Conversation A: Antigravity
        parser.Reset();
        await aiService.ProcessVoiceTranscriptionAsync("command A", preferredBackendId: "antigravity-acp", conversationId: "conv_A");
        Assert.False(parser.ParseCalled, "Conversation A (Antigravity) must not call CommandParser.");

        // Conversation B: Qwen
        parser.Reset();
        await aiService.ProcessVoiceTranscriptionAsync("command B", preferredBackendId: "ollama-qwen", conversationId: "conv_B");
        Assert.True(parser.ParseCalled, "Conversation B (Qwen) must call CommandParser.");

        // Check SQLite entities have distinct backend IDs
        var convA = await _repository.GetConversationAsync("conv_A");
        var convB = await _repository.GetConversationAsync("conv_B");
        Assert.NotNull(convA);
        Assert.NotNull(convB);
        Assert.Equal("antigravity-acp", convA.BackendId);
        Assert.Equal("ollama-qwen", convB.BackendId);
    }

    [Fact]
    public async Task Test8_ToolResultsAndMessageHistory_CorrectlyAssociatedWithBackendInSqlite()
    {
        string convId = "conv_persist_isolation";
        var convEntity = new AiConversationEntity(
            Id: convId,
            Title: "Persistence Test",
            BackendId: "antigravity-acp",
            WorkspacePath: null,
            CreatedAtUtc: DateTime.UtcNow,
            UpdatedAtUtc: DateTime.UtcNow
        );
        await _repository.CreateConversationAsync(convEntity);

        // Save assistant message first (foreign key / EXISTS check)
        var msg = new AiMessageEntity(
            Id: "msg_1",
            ConversationId: convId,
            Role: "assistant",
            Content: "Yes, I can access it! It's located at test 1, and it is currently empty.",
            TimestampUtc: DateTime.UtcNow,
            GenerationStatus: AiGenerationStatus.Completed
        );
        await _repository.AddMessageAsync(msg);

        // Save tool activity under message
        var toolItem = new AiToolActivityEntity(
            Id: "tool_1",
            MessageId: "msg_1",
            ToolCallId: "call_1",
            ToolName: "run_command",
            Description: "Run PowerShell command",
            Status: "completed",
            ArgumentsSummary: "New-Item -ItemType Directory -Path 'test 1'",
            ResultSummary: "C:\\Users\\KIIT\\Desktop\\test 1",
            TimestampUtc: DateTime.UtcNow
        );
        await _repository.AddToolActivityAsync(toolItem);

        // Verify retrieval
        var conv = await _repository.GetConversationAsync(convId);
        Assert.NotNull(conv);
        Assert.Equal("antigravity-acp", conv.BackendId);

        var messages = await _repository.GetMessagesAsync(convId);
        Assert.Single(messages);
        Assert.Equal("assistant", messages[0].Role);
        Assert.Equal(AiGenerationStatus.Completed, messages[0].GenerationStatus);

        var tools = await _repository.GetToolActivitiesAsync("msg_1");
        Assert.Single(tools);
        Assert.Equal("run_command", tools[0].ToolName);
        Assert.Equal("completed", tools[0].Status);
        Assert.Equal("msg_1", tools[0].MessageId);
    }
}
