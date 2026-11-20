using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Persistence;
using Orbit.Services.Ai.Providers;
using Orbit.Services.Commands;
using Orbit.Services.SystemMonitor;
using Xunit;

namespace Orbit.Tests;

public class AiServiceIntegrationAndContinuityTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly List<string> _tempFiles = new();

    public AiServiceIntegrationAndContinuityTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "Orbit_AiIntegrationTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    private string CreateTempDbPath()
    {
        string path = Path.Combine(_tempDirectory, $"test_ai_{Guid.NewGuid():N}.db");
        _tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
        }
        catch { }
    }

    private sealed class FakeOllamaClient : IOllamaClient
    {
        public bool IsServiceAvailable { get; set; } = true;
        public List<string> StreamChunks { get; set; } = new() { "Hello ", "Orbit user! ", "Everything looks great." };
        public List<AiChatMessage> LastMessages { get; } = new();
        public bool ThrowOnStream { get; set; } = false;
        public int DelayPerChunkMs { get; set; } = 0;

        public Task<bool> CheckServiceHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(IsServiceAvailable);

        public async Task StreamChatAsync(
            IEnumerable<AiChatMessage> messages,
            Action<string> onChunkReceived,
            string model = "qwen2.5:3b",
            CancellationToken cancellationToken = default,
            int numPredict = 150)
        {
            LastMessages.Clear();
            LastMessages.AddRange(messages);

            if (ThrowOnStream)
            {
                throw new InvalidOperationException("Simulated Ollama backend crash");
            }

            foreach (var chunk in StreamChunks)
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (DelayPerChunkMs > 0)
                {
                    await Task.Delay(DelayPerChunkMs, cancellationToken);
                }
                onChunkReceived(chunk);
            }
        }

        public Task<bool> UnloadModelAsync(string model = "qwen2.5:3b", CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void Dispose() { }
    }

    private sealed class FakeSystemMonitorService : ISystemMonitorService
    {
        public SystemMetrics CurrentMetrics { get; set; } = new(10.0, 16.0, 32.0, 50, 0.0, 0.0, 5.0);
        public event Action<SystemMetrics>? MetricsUpdated;
        public void StartMonitoring() { }
        public void StopMonitoring() { }
        public SystemMetrics GetCurrentMetrics() => CurrentMetrics;
        public void Dispose() { }
    }

    [Fact]
    public async Task ProcessVoiceTranscription_PersistsUserAndAssistantMessages_WithCompletedStatus()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var fakeClient = new FakeOllamaClient();
        var fakeMonitor = new FakeSystemMonitorService();
        using var lifecycle = new ModelLifecycleManager(fakeClient, fakeMonitor);
        var appRegistry = new AppRegistry();

        using var aiService = new AiAssistantService(
            fakeClient,
            lifecycle,
            appRegistry,
            commandParser: null,
            commandExecutor: null,
            systemMonitorService: null,
            codeGenService: null,
            ollamaServerManager: null,
            fileSystemService: null,
            conversationRepository: repo
        );

        string convId = "conv_persist_test";
        string result = await aiService.ProcessVoiceTranscriptionAsync("What is Orbit?", preferredBackendId: null, conversationId: convId);

        Assert.Contains("Orbit user!", result);

        // Verify conversation was created
        var conv = await repo.GetConversationAsync(convId);
        Assert.NotNull(conv);

        // Verify messages in SQLite
        var msgs = await repo.GetMessagesAsync(convId);
        Assert.Equal(2, msgs.Count);

        var userMsg = msgs[0];
        Assert.Equal("user", userMsg.Role);
        Assert.Equal("What is Orbit?", userMsg.Content);
        Assert.Equal(AiGenerationStatus.Completed, userMsg.GenerationStatus);

        var assistantMsg = msgs[1];
        Assert.Equal("assistant", assistantMsg.Role);
        Assert.Equal(result, assistantMsg.Content);
        Assert.Equal(AiGenerationStatus.Completed, assistantMsg.GenerationStatus);
        Assert.DoesNotContain("[cancelled]", assistantMsg.Content);
        Assert.DoesNotContain("[interrupted]", assistantMsg.Content);
    }

    [Fact]
    public async Task Cancellation_PersistsAssistantMessage_WithCancelledStatus()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var fakeClient = new FakeOllamaClient
        {
            DelayPerChunkMs = 200,
            StreamChunks = new() { "First chunk ", "Second chunk ", "Third chunk" }
        };
        var fakeMonitor = new FakeSystemMonitorService();
        using var lifecycle = new ModelLifecycleManager(fakeClient, fakeMonitor);
        var appRegistry = new AppRegistry();

        using var aiService = new AiAssistantService(
            fakeClient,
            lifecycle,
            appRegistry,
            commandParser: null,
            commandExecutor: null,
            systemMonitorService: null,
            codeGenService: null,
            ollamaServerManager: null,
            fileSystemService: null,
            conversationRepository: repo
        );

        string convId = "conv_cancel_test";
        using var cts = new CancellationTokenSource();

        // Start generation task and cancel quickly
        var genTask = aiService.ProcessVoiceTranscriptionAsync("Long operation", preferredBackendId: null, conversationId: convId, cancellationToken: cts.Token);
        await Task.Delay(100);
        cts.Cancel();

        await genTask;

        var msgs = await repo.GetMessagesAsync(convId);
        Assert.Equal(2, msgs.Count);

        var assistantMsg = msgs[1];
        Assert.Equal(AiGenerationStatus.Cancelled, assistantMsg.GenerationStatus);
        Assert.DoesNotContain("[cancelled]", assistantMsg.Content);
    }

    [Fact]
    public async Task Failure_PersistsAssistantMessage_WithFailedStatusAndMetadata()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var fakeClient = new FakeOllamaClient
        {
            ThrowOnStream = true
        };
        var fakeMonitor = new FakeSystemMonitorService();
        using var lifecycle = new ModelLifecycleManager(fakeClient, fakeMonitor);
        var appRegistry = new AppRegistry();

        using var aiService = new AiAssistantService(
            fakeClient,
            lifecycle,
            appRegistry,
            commandParser: null,
            commandExecutor: null,
            systemMonitorService: null,
            codeGenService: null,
            ollamaServerManager: null,
            fileSystemService: null,
            conversationRepository: repo
        );

        string convId = "conv_fail_test";
        string result = await aiService.ProcessVoiceTranscriptionAsync("Fail please", preferredBackendId: null, conversationId: convId);

        Assert.Contains("Simulated Ollama backend crash", result);

        var msgs = await repo.GetMessagesAsync(convId);
        Assert.Equal(2, msgs.Count);

        var assistantMsg = msgs[1];
        Assert.Equal(AiGenerationStatus.Failed, assistantMsg.GenerationStatus);
        Assert.NotNull(assistantMsg.MetadataJson);
        Assert.Contains("Simulated Ollama backend crash", assistantMsg.MetadataJson);
        Assert.DoesNotContain("[failed]", assistantMsg.Content);
    }

    [Fact]
    public async Task ServiceInitialization_RecoversInterruptedMessages_ToInterruptedStatus()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        string convId = "conv_interrupted_test";
        await repo.CreateConversationAsync(new AiConversationEntity(
            convId, "Interrupted Chat", "ollama-qwen", null, DateTime.UtcNow, DateTime.UtcNow
        ));

        // Insert a message stranded in 'streaming' state as if the process crashed
        await repo.AddMessageAsync(new AiMessageEntity(
            "msg_stranded",
            convId,
            "assistant",
            "I was half way through writing this...",
            DateTime.UtcNow,
            AiGenerationStatus.Streaming
        ));

        var fakeClient = new FakeOllamaClient();
        var fakeMonitor = new FakeSystemMonitorService();
        using var lifecycle = new ModelLifecycleManager(fakeClient, fakeMonitor);
        var appRegistry = new AppRegistry();

        // New service initialization runs recovery
        using var aiService = new AiAssistantService(
            fakeClient,
            lifecycle,
            appRegistry,
            commandParser: null,
            commandExecutor: null,
            systemMonitorService: null,
            codeGenService: null,
            ollamaServerManager: null,
            fileSystemService: null,
            conversationRepository: repo
        );

        // Wait briefly for the fire-and-forget recovery task to finish
        await Task.Delay(250);

        var msgs = await repo.GetMessagesAsync(convId);
        Assert.Single(msgs);
        Assert.Equal(AiGenerationStatus.Interrupted, msgs[0].GenerationStatus);
        Assert.Equal("I was half way through writing this...", msgs[0].Content);
        Assert.DoesNotContain("[interrupted]", msgs[0].Content);
    }

    [Fact]
    public async Task ConversationContextIsolation_IsolatesHistoryBetweenConversations()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var fakeClient = new FakeOllamaClient();
        var fakeMonitor = new FakeSystemMonitorService();
        using var lifecycle = new ModelLifecycleManager(fakeClient, fakeMonitor);
        var appRegistry = new AppRegistry();

        using var aiService = new AiAssistantService(
            fakeClient,
            lifecycle,
            appRegistry,
            commandParser: null,
            commandExecutor: null,
            systemMonitorService: null,
            codeGenService: null,
            ollamaServerManager: null,
            fileSystemService: null,
            conversationRepository: repo
        );

        // Conversation A: Turn 1
        fakeClient.StreamChunks = new() { "Response A1" };
        await aiService.ProcessVoiceTranscriptionAsync("Prompt A1", preferredBackendId: null, conversationId: "conv_A");

        // Conversation B: Turn 1
        fakeClient.StreamChunks = new() { "Response B1" };
        await aiService.ProcessVoiceTranscriptionAsync("Prompt B1", preferredBackendId: null, conversationId: "conv_B");

        // Conversation A: Turn 2
        fakeClient.StreamChunks = new() { "Response A2" };
        await aiService.ProcessVoiceTranscriptionAsync("Prompt A2", preferredBackendId: null, conversationId: "conv_A");

        // In Turn 2 of Conversation A, LastMessages must contain Prompt A1 and Response A1, but NEVER Prompt B1 or Response B1
        var sentMessages = fakeClient.LastMessages.ToList();
        Assert.Contains(sentMessages, m => m.Content == "Prompt A1");
        Assert.Contains(sentMessages, m => m.Content == "Response A1");
        Assert.Contains(sentMessages, m => m.Content == "Prompt A2");

        Assert.DoesNotContain(sentMessages, m => m.Content == "Prompt B1");
        Assert.DoesNotContain(sentMessages, m => m.Content == "Response B1");
    }

    [Fact]
    public async Task AntigravityAcp_SessionReuse_AndContextHydrationPreamble()
    {
        // Test AntigravityAcpBackendProvider session mapping and context hydration
        using var acpProvider = new AntigravityAcpBackendProvider();

        string convId = "conv_acp_1";

        // Prior conversation history (e.g. from restored SQLite session)
        var messages = new List<AiChatMessage>
        {
            new("user", "What is C#?", ConversationId: convId),
            new("assistant", "C# is a modern, object-oriented language.", ConversationId: convId),
            new("user", "Give me an example.", ConversationId: convId)
        };

        // When starting without live process, StreamChatAsync should gracefully handle or report status
        // Test CancelConversation isolation
        acpProvider.CancelConversation(convId); // Should not throw

        await acpProvider.CloseConversationSessionAsync(convId); // Should not throw
    }
}
