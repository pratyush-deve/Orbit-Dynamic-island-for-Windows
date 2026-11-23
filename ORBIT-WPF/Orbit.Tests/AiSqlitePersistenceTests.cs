using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Orbit.Services.Ai.Persistence;
using Xunit;

namespace Orbit.Tests;

public class AiSqlitePersistenceTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly List<string> _tempFiles = new();

    public AiSqlitePersistenceTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "Orbit_AiSqliteTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    private string CreateTempDbPath()
    {
        string path = Path.Combine(_tempDirectory, $"test_{Guid.NewGuid():N}.db");
        _tempFiles.Add(path);
        return path;
    }

    private string CreateTempJsonPath()
    {
        string path = Path.Combine(_tempDirectory, $"sessions_{Guid.NewGuid():N}.json");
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

    [Fact]
    public async Task InitializeAsync_CreatesFreshDatabase_AndSetsSchemaVersion()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);

        Assert.False(repo.IsAvailable);
        await repo.InitializeAsync();

        Assert.True(repo.IsAvailable);
        Assert.False(repo.IsInMemoryFallback);
        Assert.True(File.Exists(dbPath));

        // Verify PRAGMA user_version == 1
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;");
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var version = (long)(await cmd.ExecuteScalarAsync())!;
        Assert.Equal(1L, version);
    }

    [Fact]
    public async Task ConversationCRUD_FullLifecycle_Succeeds()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        string convId = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;

        var entity = new AiConversationEntity(
            Id: convId,
            Title: "Initial Title",
            BackendId: "ollama-qwen",
            WorkspacePath: @"C:\Work\Orbit",
            CreatedAtUtc: now,
            UpdatedAtUtc: now
        );

        // 1. Create
        var created = await repo.CreateConversationAsync(entity);
        Assert.Equal(convId, created.Id);

        // 2. Read single
        var retrieved = await repo.GetConversationAsync(convId);
        Assert.NotNull(retrieved);
        Assert.Equal("Initial Title", retrieved!.Title);
        Assert.Equal("ollama-qwen", retrieved.BackendId);
        Assert.Equal(@"C:\Work\Orbit", retrieved.WorkspacePath);
        Assert.False(retrieved.IsDeleted);

        // 3. Update Title
        await repo.UpdateConversationTitleAsync(convId, "Updated Title");
        retrieved = await repo.GetConversationAsync(convId);
        Assert.Equal("Updated Title", retrieved!.Title);

        // 4. Update Backend
        await repo.UpdateConversationBackendAsync(convId, "antigravity-acp");
        retrieved = await repo.GetConversationAsync(convId);
        Assert.Equal("antigravity-acp", retrieved!.BackendId);

        // 5. Update Workspace
        await repo.UpdateConversationWorkspaceAsync(convId, @"C:\Work\NewOrbit");
        retrieved = await repo.GetConversationAsync(convId);
        Assert.Equal(@"C:\Work\NewOrbit", retrieved!.WorkspacePath);

        // 6. Search
        var searchResults = await repo.SearchConversationsAsync("Updated");
        Assert.Single(searchResults);
        Assert.Equal(convId, searchResults[0].Id);

        var searchMiss = await repo.SearchConversationsAsync("Nonexistent");
        Assert.Empty(searchMiss);

        // 7. Soft Delete
        await repo.SoftDeleteConversationAsync(convId);
        var activeList = await repo.GetActiveConversationsAsync();
        Assert.DoesNotContain(activeList, c => c.Id == convId);

        // Still readable directly but is_deleted == true
        retrieved = await repo.GetConversationAsync(convId);
        Assert.NotNull(retrieved);
        Assert.True(retrieved!.IsDeleted);

        // 8. Hard Delete
        await repo.HardDeleteConversationAsync(convId);
        retrieved = await repo.GetConversationAsync(convId);
        Assert.Null(retrieved);
    }

    [Fact]
    public async Task MessageCRUD_AndStatusLifecycle_Succeeds()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        string convId = Guid.NewGuid().ToString("N");
        await repo.CreateConversationAsync(new AiConversationEntity(convId, "Test Chat", "ollama-qwen", null, DateTime.UtcNow, DateTime.UtcNow));

        string msgId1 = Guid.NewGuid().ToString("N");
        var userMsg = new AiMessageEntity(
            Id: msgId1,
            ConversationId: convId,
            Role: "user",
            Content: "List files on Desktop",
            TimestampUtc: DateTime.UtcNow,
            GenerationStatus: AiGenerationStatus.Completed
        );
        await repo.AddMessageAsync(userMsg);

        string msgId2 = Guid.NewGuid().ToString("N");
        var assistantMsg = new AiMessageEntity(
            Id: msgId2,
            ConversationId: convId,
            Role: "assistant",
            Content: "",
            TimestampUtc: DateTime.UtcNow,
            GenerationStatus: AiGenerationStatus.Streaming
        );
        await repo.AddMessageAsync(assistantMsg);

        // Verify initial messages
        var messages = await repo.GetMessagesAsync(convId);
        Assert.Equal(2, messages.Count);
        Assert.Equal(AiGenerationStatus.Completed, messages[0].GenerationStatus);
        Assert.Equal(AiGenerationStatus.Streaming, messages[1].GenerationStatus);

        // Update streaming content
        await repo.UpdateMessageContentAndStatusAsync(msgId2, "Here are the files: 1.txt, 2.txt", AiGenerationStatus.Completed, "{\"tokens\":42}");

        messages = await repo.GetMessagesAsync(convId);
        var updatedAssistant = messages.First(m => m.Id == msgId2);
        Assert.Equal("Here are the files: 1.txt, 2.txt", updatedAssistant.Content);
        Assert.Equal(AiGenerationStatus.Completed, updatedAssistant.GenerationStatus);
        Assert.Equal("{\"tokens\":42}", updatedAssistant.MetadataJson);

        // Verify invalid status throws ArgumentException
        await Assert.ThrowsAsync<ArgumentException>(() =>
            repo.UpdateMessageContentAndStatusAsync(msgId2, "test", "invalid_status"));
    }

    [Fact]
    public async Task RecoverInterruptedMessages_MarksStreamingAsInterrupted()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        string convId = Guid.NewGuid().ToString("N");
        await repo.CreateConversationAsync(new AiConversationEntity(convId, "Interrupted Chat", "ollama-qwen", null, DateTime.UtcNow, DateTime.UtcNow));

        string msgId = Guid.NewGuid().ToString("N");
        await repo.AddMessageAsync(new AiMessageEntity(
            Id: msgId,
            ConversationId: convId,
            Role: "assistant",
            Content: "Partial streaming response...",
            TimestampUtc: DateTime.UtcNow,
            GenerationStatus: AiGenerationStatus.Streaming
        ));

        // Simulate crash recovery
        int recovered = await repo.RecoverInterruptedMessagesAsync();
        Assert.Equal(1, recovered);

        var messages = await repo.GetMessagesAsync(convId);
        var msg = messages.First(m => m.Id == msgId);
        Assert.Equal(AiGenerationStatus.Interrupted, msg.GenerationStatus);
        Assert.Equal("Partial streaming response...", msg.Content); // Content NOT corrupted
    }

    [Fact]
    public async Task ToolActivityCRUD_AndSecretRedaction_Succeeds()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        string convId = Guid.NewGuid().ToString("N");
        await repo.CreateConversationAsync(new AiConversationEntity(convId, "Tool Chat", "antigravity-acp", null, DateTime.UtcNow, DateTime.UtcNow));

        string msgId = Guid.NewGuid().ToString("N");
        await repo.AddMessageAsync(new AiMessageEntity(msgId, convId, "assistant", "Working...", DateTime.UtcNow));

        string toolActId = Guid.NewGuid().ToString("N");
        var activity = new AiToolActivityEntity(
            Id: toolActId,
            MessageId: msgId,
            ToolCallId: "call_123",
            ToolName: "terminal/run_command",
            Description: "Listing files with Bearer secret_token_1234567890",
            Status: "running",
            ArgumentsSummary: "curl -H 'Authorization: Bearer mySecretToken123456' https://api.example.com",
            ResultSummary: null,
            TimestampUtc: DateTime.UtcNow
        );
        await repo.AddToolActivityAsync(activity);

        var tools = await repo.GetToolActivitiesAsync(msgId);
        Assert.Single(tools);
        var retrievedTool = tools[0];

        // Redaction verification: Bearer token must be redacted
        Assert.Contains("Bearer [REDACTED]", retrievedTool.ArgumentsSummary!);
        Assert.DoesNotContain("mySecretToken123456", retrievedTool.ArgumentsSummary!);

        // Update tool status
        await repo.UpdateToolActivityStatusAsync(toolActId, "completed", resultSummary: "Process exited with code 0");
        tools = await repo.GetToolActivitiesAsync(msgId);
        Assert.Equal("completed", tools[0].Status);
        Assert.Equal("Process exited with code 0", tools[0].ResultSummary);
    }

    [Fact]
    public async Task ForeignKeyCascade_DeletingConversation_CascadesToMessagesAndTools()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        string convId = Guid.NewGuid().ToString("N");
        await repo.CreateConversationAsync(new AiConversationEntity(convId, "Cascade Chat", "ollama-qwen", null, DateTime.UtcNow, DateTime.UtcNow));

        string msgId = Guid.NewGuid().ToString("N");
        await repo.AddMessageAsync(new AiMessageEntity(msgId, convId, "user", "Hello", DateTime.UtcNow));

        string toolId = Guid.NewGuid().ToString("N");
        await repo.AddToolActivityAsync(new AiToolActivityEntity(toolId, msgId, "call_1", "test_tool", "desc", "completed", null, null, DateTime.UtcNow));

        // Hard delete conversation
        await repo.HardDeleteConversationAsync(convId);

        // Messages and tools must be cascade-deleted
        var messages = await repo.GetMessagesAsync(convId);
        Assert.Empty(messages);

        var tools = await repo.GetToolActivitiesAsync(msgId);
        Assert.Empty(tools);
    }

    [Fact]
    public async Task ConcurrentQueuedWrites_AndConcurrentReaders_ExecuteWithoutLocking()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        string convId = Guid.NewGuid().ToString("N");
        await repo.CreateConversationAsync(new AiConversationEntity(convId, "Concurrent Chat", "ollama-qwen", null, DateTime.UtcNow, DateTime.UtcNow));

        int writeCount = 30;
        var writeTasks = new List<Task>();
        var readTasks = new List<Task>();

        // Fan out 30 parallel writes
        for (int i = 0; i < writeCount; i++)
        {
            int index = i;
            writeTasks.Add(Task.Run(async () =>
            {
                await repo.AddMessageAsync(new AiMessageEntity(
                    Id: Guid.NewGuid().ToString("N"),
                    ConversationId: convId,
                    Role: index % 2 == 0 ? "user" : "assistant",
                    Content: $"Message #{index}",
                    TimestampUtc: DateTime.UtcNow
                ));
            }));

            // Simultaneously fan out concurrent reads
            readTasks.Add(Task.Run(async () =>
            {
                var active = await repo.GetActiveConversationsAsync();
                Assert.NotEmpty(active);
            }));
        }

        await Task.WhenAll(writeTasks.Concat(readTasks));

        var finalMessages = await repo.GetMessagesAsync(convId, limit: 100);
        Assert.Equal(writeCount, finalMessages.Count);
    }

    [Fact]
    public async Task QueueShutdown_DrainsPendingWrites_WithoutDroppingData()
    {
        string dbPath = CreateTempDbPath();
        var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        string convId = Guid.NewGuid().ToString("N");
        await repo.CreateConversationAsync(new AiConversationEntity(convId, "Drain Chat", "ollama-qwen", null, DateTime.UtcNow, DateTime.UtcNow));

        // Queue 10 writes rapidly
        var tasks = new List<Task>();
        for (int i = 0; i < 10; i++)
        {
            tasks.Add(repo.AddMessageAsync(new AiMessageEntity(
                Id: Guid.NewGuid().ToString("N"),
                ConversationId: convId,
                Role: "user",
                Content: $"Drained msg {i}",
                TimestampUtc: DateTime.UtcNow
            )));
        }

        // Immediately dispose repo while tasks are in flight
        await repo.DisposeAsync();
        await Task.WhenAll(tasks);

        // Reopen new repo instance and verify all 10 messages were committed
        await using var repo2 = new SqliteAiConversationRepository(dbPath);
        await repo2.InitializeAsync();
        var messages = await repo2.GetMessagesAsync(convId);
        Assert.Equal(10, messages.Count);
    }

    [Fact]
    public async Task LegacyJsonMigration_Success_PreservesOriginalAsBak()
    {
        string dbPath = CreateTempDbPath();
        string jsonPath = CreateTempJsonPath();

        // Create legacy JSON content matching real ORBIT format
        string legacyJson = @"[
            {
                ""Id"": ""sess_1"",
                ""Title"": ""Legacy Chat 1"",
                ""CreatedAt"": ""2026-11-19T10:00:00Z"",
                ""LastUpdatedAt"": ""2026-11-19T10:05:00Z"",
                ""BackendId"": ""ollama-qwen"",
                ""Messages"": [
                    { ""IsUser"": true, ""Content"": ""Hello"", ""Timestamp"": ""2026-11-19T10:00:01Z"" },
                    { ""IsUser"": false, ""Content"": ""Hi there!"", ""Timestamp"": ""2026-11-19T10:00:05Z"" }
                ]
            },
            {
                ""Id"": ""sess_2"",
                ""Title"": ""Legacy Chat 2"",
                ""CreatedAt"": ""2026-11-19T11:00:00Z"",
                ""LastUpdatedAt"": ""2026-11-19T11:02:00Z"",
                ""BackendId"": ""antigravity-acp"",
                ""Messages"": [
                    { ""IsUser"": true, ""Content"": ""Write code"", ""Timestamp"": ""2026-11-19T11:00:01Z"" }
                ]
            }
        ]";
        await File.WriteAllTextAsync(jsonPath, legacyJson);

        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        bool migrated = await repo.MigrateLegacyJsonAsync(jsonPath);
        Assert.True(migrated);

        // Verification: original JSON renamed to .bak
        Assert.False(File.Exists(jsonPath));
        Assert.True(File.Exists(jsonPath + ".bak"));

        // Verify conversations imported
        var conv1 = await repo.GetConversationAsync("sess_1");
        Assert.NotNull(conv1);
        Assert.Equal("Legacy Chat 1", conv1!.Title);
        Assert.Equal("ollama-qwen", conv1.BackendId);

        var msgs1 = await repo.GetMessagesAsync("sess_1");
        Assert.Equal(2, msgs1.Count);
        Assert.Equal("user", msgs1[0].Role);
        Assert.Equal("Hello", msgs1[0].Content);
        Assert.Equal("assistant", msgs1[1].Role);
        Assert.Equal("Hi there!", msgs1[1].Content);

        var conv2 = await repo.GetConversationAsync("sess_2");
        Assert.NotNull(conv2);
        Assert.Equal("antigravity-acp", conv2!.BackendId);

        // Test Idempotency: calling migration again on the .bak path does not duplicate
        bool reMigrated = await repo.MigrateLegacyJsonAsync(jsonPath + ".bak");
        Assert.True(reMigrated);
        var allConvs = await repo.GetActiveConversationsAsync();
        Assert.Equal(2, allConvs.Count);
    }

    [Fact]
    public async Task LegacyJsonMigration_MalformedJson_RollsBackAndPreservesOriginal()
    {
        string dbPath = CreateTempDbPath();
        string jsonPath = CreateTempJsonPath();

        // Malformed JSON (missing Id on second session)
        string malformedJson = @"[
            { ""Id"": ""valid_1"", ""Title"": ""Chat 1"", ""Messages"": [] },
            { ""Title"": ""Missing Id Chat"", ""Messages"": [] }
        ]";
        await File.WriteAllTextAsync(jsonPath, malformedJson);

        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        bool migrated = await repo.MigrateLegacyJsonAsync(jsonPath);
        Assert.False(migrated);

        // Original file must be preserved
        Assert.True(File.Exists(jsonPath));
        Assert.False(File.Exists(jsonPath + ".bak"));

        // Database must remain clean (0 conversations imported)
        var allConvs = await repo.GetActiveConversationsAsync();
        Assert.Empty(allConvs);
    }

    [Fact]
    public async Task CorruptDatabaseDetection_PreservesCorruptFile_AndReinitializesCleanDb()
    {
        string dbPath = CreateTempDbPath();
        // Write garbage binary data to simulate a corrupted SQLite file
        await File.WriteAllBytesAsync(dbPath, new byte[] { 0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77 });

        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        Assert.True(repo.IsAvailable);

        // Corrupted backup must exist in the directory
        string[] corruptBackups = Directory.GetFiles(_tempDirectory, "*.corrupt_*");
        Assert.NotEmpty(corruptBackups);

        // Clean database should be functional
        var conv = await repo.CreateConversationAsync(new AiConversationEntity(
            Guid.NewGuid().ToString("N"),
            "Post Recovery Chat",
            "ollama-qwen",
            null,
            DateTime.UtcNow,
            DateTime.UtcNow
        ));
        Assert.NotNull(conv);
    }

    [Fact]
    public async Task LegacyJsonMigration_DuplicateIds_SafelyHandlesWithoutFailing()
    {
        string dbPath = CreateTempDbPath();
        string jsonPath = CreateTempJsonPath();

        // JSON has two session entries with duplicate ID "dup_1"
        string jsonWithDuplicates = @"[
            {
                ""Id"": ""dup_1"",
                ""Title"": ""First Duplicate"",
                ""CreatedAt"": ""2026-11-19T10:00:00Z"",
                ""BackendId"": ""ollama-qwen"",
                ""Messages"": [
                    { ""IsUser"": true, ""Content"": ""Msg 1"", ""Timestamp"": ""2026-11-19T10:00:01Z"" }
                ]
            },
            {
                ""Id"": ""dup_1"",
                ""Title"": ""Second Duplicate"",
                ""CreatedAt"": ""2026-11-19T10:01:00Z"",
                ""BackendId"": ""ollama-qwen"",
                ""Messages"": [
                    { ""IsUser"": true, ""Content"": ""Msg 1"", ""Timestamp"": ""2026-11-19T10:00:01Z"" },
                    { ""IsUser"": false, ""Content"": ""Msg 2"", ""Timestamp"": ""2026-11-19T10:01:05Z"" }
                ]
            }
        ]";
        await File.WriteAllTextAsync(jsonPath, jsonWithDuplicates);

        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        bool migrated = await repo.MigrateLegacyJsonAsync(jsonPath);
        Assert.True(migrated);
        Assert.False(File.Exists(jsonPath));
        Assert.True(File.Exists(jsonPath + ".bak"));

        var conv = await repo.GetConversationAsync("dup_1");
        Assert.NotNull(conv);

        var msgs = await repo.GetMessagesAsync("dup_1");
        Assert.NotEmpty(msgs);
    }

    [Fact]
    public async Task LegacyJsonMigration_PreExistingId_DoesNotOverwriteOrCrash()
    {
        string dbPath = CreateTempDbPath();
        string jsonPath = CreateTempJsonPath();

        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        // Insert pre-existing conversation
        await repo.CreateConversationAsync(new AiConversationEntity(
            "existing_1",
            "Existing Chat",
            "ollama-qwen",
            null,
            DateTime.UtcNow,
            DateTime.UtcNow
        ));
        await repo.AddMessageAsync(new AiMessageEntity(
            "msg_ex_1",
            "existing_1",
            "user",
            "Existing original message",
            DateTime.UtcNow,
            AiGenerationStatus.Completed
        ));

        // Legacy JSON has existing_1 AND a brand new session new_1
        string jsonWithExisting = @"[
            {
                ""Id"": ""existing_1"",
                ""Title"": ""Overwritten Title?"",
                ""Messages"": [
                    { ""IsUser"": true, ""Content"": ""Existing original message"", ""Timestamp"": ""2026-11-19T10:00:01Z"" }
                ]
            },
            {
                ""Id"": ""new_1"",
                ""Title"": ""Brand New Chat"",
                ""Messages"": [
                    { ""IsUser"": true, ""Content"": ""Welcome"", ""Timestamp"": ""2026-11-19T10:00:01Z"" }
                ]
            }
        ]";
        await File.WriteAllTextAsync(jsonPath, jsonWithExisting);

        bool migrated = await repo.MigrateLegacyJsonAsync(jsonPath);
        Assert.True(migrated);

        // Pre-existing conversation should preserve original title
        var existingConv = await repo.GetConversationAsync("existing_1");
        Assert.NotNull(existingConv);
        Assert.Equal("Existing Chat", existingConv!.Title);

        // New conversation should be imported
        var newConv = await repo.GetConversationAsync("new_1");
        Assert.NotNull(newConv);
        Assert.Equal("Brand New Chat", newConv!.Title);
    }

    [Fact]
    public async Task InMemoryFallback_ExposesExplicitStatus()
    {
        await using var repo = new SqliteAiConversationRepository(":memory:");
        await repo.InitializeAsync();

        Assert.True(repo.IsAvailable);
        Assert.True(repo.IsInMemoryFallback); // Explicitly signals persistence is non-durable

        var conv = await repo.CreateConversationAsync(new AiConversationEntity(
            Guid.NewGuid().ToString("N"),
            "Memory Chat",
            "ollama-qwen",
            null,
            DateTime.UtcNow,
            DateTime.UtcNow
        ));
        Assert.NotNull(conv);

        var retrieved = await repo.GetConversationAsync(conv.Id);
        Assert.NotNull(retrieved);
    }

    [Fact]
    public async Task ConversationOrigin_StrictIsolation_SeparatesDesktopAndMobile()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var desktop1 = new AiConversationEntity(
            Id: "d1",
            Title: "Desktop Chat 1",
            BackendId: "antigravity-acp",
            WorkspacePath: null,
            CreatedAtUtc: DateTime.UtcNow,
            UpdatedAtUtc: DateTime.UtcNow,
            Origin: "Desktop"
        );
        var desktop2 = new AiConversationEntity(
            Id: "d2",
            Title: "Desktop Chat 2",
            BackendId: "antigravity-acp",
            WorkspacePath: null,
            CreatedAtUtc: DateTime.UtcNow.AddMinutes(1),
            UpdatedAtUtc: DateTime.UtcNow.AddMinutes(1),
            Origin: "Desktop"
        );
        var mobile1 = new AiConversationEntity(
            Id: "m1",
            Title: "Mobile Chat 1",
            BackendId: "antigravity-acp",
            WorkspacePath: null,
            CreatedAtUtc: DateTime.UtcNow.AddMinutes(2),
            UpdatedAtUtc: DateTime.UtcNow.AddMinutes(2),
            Origin: "Mobile"
        );

        await repo.CreateConversationAsync(desktop1);
        await repo.CreateConversationAsync(desktop2);
        await repo.CreateConversationAsync(mobile1);

        var desktopList = await repo.GetDesktopConversationsAsync();
        var mobileList = await repo.GetMobileConversationsAsync();

        Assert.Equal(2, desktopList.Count);
        Assert.DoesNotContain(desktopList, c => c.Id == "m1");
        Assert.Contains(desktopList, c => c.Id == "d1");
        Assert.Contains(desktopList, c => c.Id == "d2");

        Assert.Single(mobileList);
        Assert.Equal("m1", mobileList[0].Id);
        Assert.Equal("Mobile", mobileList[0].Origin);
    }
}
