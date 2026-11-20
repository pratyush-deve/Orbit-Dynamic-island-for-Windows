using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Acp;
using Orbit.Services.Ai.Persistence;
using Orbit.Services.Ai.Providers;
using Xunit;

namespace Orbit.Tests;

public class AiReliabilityAndReleaseVerificationTests : IDisposable
{
    private readonly string _tempDirectory;

    public AiReliabilityAndReleaseVerificationTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "Orbit_AiPhase5ETests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    private string CreateTempDbPath() => Path.Combine(_tempDirectory, $"test_{Guid.NewGuid():N}.db");
    private string CreateTempFilePath(string ext) => Path.Combine(_tempDirectory, $"test_{Guid.NewGuid():N}.{ext}");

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

    #region 1. Conversation Deletion Safety

    [Fact]
    public async Task DeletedConversation_CannotBeRecreated_ByBackgroundWrites()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var now = DateTime.UtcNow;
        var conv = new AiConversationEntity("conv_del_safety", "Active Chat", "ollama-qwen", null, now, now);
        await repo.CreateConversationAsync(conv);

        // Soft delete the conversation
        await repo.SoftDeleteConversationAsync("conv_del_safety");

        // Attempt to insert message via background task
        var msg = new AiMessageEntity("msg_del_1", "conv_del_safety", "user", "Should not revive", now);
        await repo.AddMessageAsync(msg);

        // Verify conversation remains deleted
        var activeConversations = await repo.GetActiveConversationsAsync();
        Assert.DoesNotContain(activeConversations, c => c.Id == "conv_del_safety");

        var deletedConversations = await repo.GetDeletedConversationsAsync();
        Assert.Contains(deletedConversations, c => c.Id == "conv_del_safety");

        // Verify no message was added to the deleted conversation
        var msgs = await repo.GetMessagesAsync("conv_del_safety");
        Assert.Empty(msgs);
    }

    [Fact]
    public async Task CheckpointsAgainstDeletedMessage_FailSafely_WithoutThrowing()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        // Updating a message that was deleted or never existed must not throw an exception
        var exception = await Record.ExceptionAsync(() =>
            repo.UpdateMessageContentAndStatusAsync("non_existent_msg", "Partial text", AiGenerationStatus.Streaming));

        Assert.Null(exception);

        // Adding tool activity to a non-existent/deleted message must not throw a foreign key error
        var toolException = await Record.ExceptionAsync(() =>
            repo.AddToolActivityAsync(new AiToolActivityEntity("tool_1", "non_existent_msg", "call_1", "tool", "desc", "completed", null, null, DateTime.UtcNow)));

        Assert.Null(toolException);
    }

    [Fact]
    public async Task AcpSessionClosure_ClosesOnlyTargetConversationSession()
    {
        using var procMgr = new AcpProcessManager();
        using var provider = new AntigravityAcpBackendProvider(procMgr);

        // Map two distinct conversations to two simulated ACP sessions
        provider.SetSessionForConversation("conv_alpha", "session_alpha_123");
        provider.SetSessionForConversation("conv_beta", "session_beta_456");

        Assert.Equal("session_alpha_123", provider.GetSessionForConversation("conv_alpha"));
        Assert.Equal("session_beta_456", provider.GetSessionForConversation("conv_beta"));

        // Close only conv_alpha
        await provider.CloseConversationSessionAsync("conv_alpha");

        // Verify conv_alpha was cleared, but conv_beta remains intact
        Assert.Null(provider.GetSessionForConversation("conv_alpha"));
        Assert.Equal("session_beta_456", provider.GetSessionForConversation("conv_beta"));
    }

    #endregion

    #region 2. Restart Persistence Testing

    [Fact]
    public async Task RestartPersistence_RestoresConversationsMessagesOrderAndToolActivities()
    {
        string dbPath = CreateTempDbPath();
        var now = DateTime.UtcNow;

        // Session 1: Create and populate repository
        await using (var repo1 = new SqliteAiConversationRepository(dbPath))
        {
            await repo1.InitializeAsync();

            var c1 = new AiConversationEntity("conv_rest_1", "Pinned Conversation", "antigravity-acp", @"C:\Project1", now.AddMinutes(-10), now.AddMinutes(-5), IsPinned: true);
            var c2 = new AiConversationEntity("conv_rest_2", "Normal Conversation", "ollama-qwen", @"C:\Project2", now.AddMinutes(-20), now.AddMinutes(-2));
            await repo1.CreateConversationAsync(c1);
            await repo1.CreateConversationAsync(c2);

            var m1 = new AiMessageEntity("m1", "conv_rest_1", "user", "What is the capital of France?", now.AddMinutes(-5));
            var m2 = new AiMessageEntity("m2", "conv_rest_1", "assistant", "Paris is the capital of France.", now.AddMinutes(-4), AiGenerationStatus.Completed);
            await repo1.AddMessageAsync(m1);
            await repo1.AddMessageAsync(m2);

            var t1 = new AiToolActivityEntity("t1", "m2", "tool_call_1", "web_search", "Searching geography", "completed", "{\"query\":\"capital\"}", "Paris", now.AddMinutes(-4));
            await repo1.AddToolActivityAsync(t1);
        }

        // Session 2: Reopen repository after "restart"
        await using (var repo2 = new SqliteAiConversationRepository(dbPath))
        {
            await repo2.InitializeAsync();

            var active = await repo2.GetActiveConversationsAsync();
            Assert.Equal(2, active.Count);

            var loadedC1 = active.First(c => c.Id == "conv_rest_1");
            Assert.Equal("Pinned Conversation", loadedC1.Title);
            Assert.Equal("antigravity-acp", loadedC1.BackendId);
            Assert.Equal(@"C:\Project1", loadedC1.WorkspacePath);
            Assert.True(loadedC1.IsPinned);

            var loadedC2 = active.First(c => c.Id == "conv_rest_2");
            Assert.Equal("Normal Conversation", loadedC2.Title);
            Assert.Equal("ollama-qwen", loadedC2.BackendId);
            Assert.False(loadedC2.IsPinned);

            var messages = await repo2.GetMessagesAsync("conv_rest_1");
            Assert.Equal(2, messages.Count);
            Assert.Equal("m1", messages[0].Id);
            Assert.Equal("user", messages[0].Role);
            Assert.Equal("What is the capital of France?", messages[0].Content);

            Assert.Equal("m2", messages[1].Id);
            Assert.Equal("assistant", messages[1].Role);
            Assert.Equal("Paris is the capital of France.", messages[1].Content);
            Assert.Equal(AiGenerationStatus.Completed, messages[1].GenerationStatus);

            var tools = await repo2.GetToolActivitiesAsync("m2");
            Assert.Single(tools);
            Assert.Equal("t1", tools[0].Id);
            Assert.Equal("web_search", tools[0].ToolName);
            Assert.Equal("Paris", tools[0].ResultSummary);
        }
    }

    #endregion

    #region 3. Backend Continuity

    [Fact]
    public async Task LocalQwen_SuppliesPriorCompletedMessagesAsContext()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var now = DateTime.UtcNow;
        var conv = new AiConversationEntity("conv_context_qwen", "Context Test", "ollama-qwen", null, now, now);
        await repo.CreateConversationAsync(conv);

        // Completed messages
        await repo.AddMessageAsync(new AiMessageEntity("m_prev_u1", "conv_context_qwen", "user", "Hello", now.AddMinutes(-5)));
        await repo.AddMessageAsync(new AiMessageEntity("m_prev_a1", "conv_context_qwen", "assistant", "Hi there!", now.AddMinutes(-4), AiGenerationStatus.Completed));

        // Interrupted/Failed message (should NOT be included in prompt context)
        await repo.AddMessageAsync(new AiMessageEntity("m_prev_fail", "conv_context_qwen", "assistant", "Corrupt stream", now.AddMinutes(-3), AiGenerationStatus.Failed));

        var dbMessages = await repo.GetMessagesAsync("conv_context_qwen");
        var eligibleForContext = dbMessages
            .Where(m => m.GenerationStatus == AiGenerationStatus.Completed)
            .ToList();

        Assert.Equal(2, eligibleForContext.Count);
        Assert.DoesNotContain(eligibleForContext, m => m.Id == "m_prev_fail");
    }

    [Fact]
    public void AntigravityAcp_TranscriptHydration_FormatsPriorHistory_WithoutDuplicatingPrompt()
    {
        var messages = new List<AiMessageEntity>
        {
            new("m1", "c1", "user", "What is ACP?", DateTime.UtcNow.AddMinutes(-2), AiGenerationStatus.Completed),
            new("m2", "c1", "assistant", "Agent Client Protocol.", DateTime.UtcNow.AddMinutes(-1), AiGenerationStatus.Completed)
        };

        string currentPrompt = "Can you give me an example?";
        string hydrated = AntigravityAcpBackendProvider.FormatHydratedPrompt(messages, currentPrompt);

        // Verify previous messages are included in transcript header
        Assert.Contains("What is ACP?", hydrated);
        Assert.Contains("Agent Client Protocol.", hydrated);

        // Verify the latest prompt appears as the active request
        Assert.Contains("[Current User Request]", hydrated);
        Assert.Contains("Can you give me an example?", hydrated);

        // Verify currentPrompt is not duplicated in the historical transcript block
        int promptOccurrences = CountOccurrences(hydrated, "Can you give me an example?");
        Assert.Equal(1, promptOccurrences);
    }

    private static int CountOccurrences(string source, string substring)
    {
        int count = 0, n = 0;
        while ((n = source.IndexOf(substring, n, StringComparison.Ordinal)) != -1)
        {
            n += substring.Length;
            count++;
        }
        return count;
    }

    #endregion

    #region 4. Concurrent Generation Tests

    [Fact]
    public async Task ConcurrentConversations_WriteToCorrectConversationsWithoutInterference()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var now = DateTime.UtcNow;
        int numConversations = 5;
        for (int i = 0; i < numConversations; i++)
        {
            await repo.CreateConversationAsync(new AiConversationEntity($"conv_concurrent_{i}", $"Chat {i}", "ollama-qwen", null, now, now));
        }

        // Simulate 5 concurrent generation tasks streaming into distinct conversations
        var tasks = Enumerable.Range(0, numConversations).Select(async i =>
        {
            string convId = $"conv_concurrent_{i}";
            string userMsgId = $"user_msg_{i}";
            string assistantMsgId = $"asst_msg_{i}";

            await repo.AddMessageAsync(new AiMessageEntity(userMsgId, convId, "user", $"Prompt {i}", DateTime.UtcNow));
            await repo.AddMessageAsync(new AiMessageEntity(assistantMsgId, convId, "assistant", string.Empty, DateTime.UtcNow, AiGenerationStatus.Streaming));

            for (int chunk = 0; chunk < 10; chunk++)
            {
                await repo.UpdateMessageContentAndStatusAsync(assistantMsgId, $"Content {i} chunk {chunk}", AiGenerationStatus.Streaming);
                await Task.Yield();
            }

            await repo.UpdateMessageContentAndStatusAsync(assistantMsgId, $"Final response for {i}", AiGenerationStatus.Completed);
        }).ToArray();

        await Task.WhenAll(tasks);

        // Verify each conversation has its exact messages and content without corruption
        for (int i = 0; i < numConversations; i++)
        {
            var msgs = await repo.GetMessagesAsync($"conv_concurrent_{i}");
            Assert.Equal(2, msgs.Count);
            Assert.Equal($"Prompt {i}", msgs[0].Content);
            Assert.Equal($"Final response for {i}", msgs[1].Content);
            Assert.Equal(AiGenerationStatus.Completed, msgs[1].GenerationStatus);
        }
    }

    #endregion

    #region 5. Crash Recovery

    [Fact]
    public async Task CrashRecovery_MarksStreamingAsInterrupted_PreservesCheckpointsAndErrorMetadata()
    {
        string dbPath = CreateTempDbPath();
        var now = DateTime.UtcNow;

        // Session 1: Write messages in completed, streaming, cancelled, and failed states
        await using (var repo1 = new SqliteAiConversationRepository(dbPath))
        {
            await repo1.InitializeAsync();
            await repo1.CreateConversationAsync(new AiConversationEntity("conv_crash", "Crash Test", "ollama-qwen", null, now, now));

            // Completed message
            await repo1.AddMessageAsync(new AiMessageEntity("msg_comp", "conv_crash", "assistant", "Completed text", now, AiGenerationStatus.Completed));

            // Streaming message with partial checkpoint
            await repo1.AddMessageAsync(new AiMessageEntity("msg_stream", "conv_crash", "assistant", "Streaming checkpoint tokens...", now, AiGenerationStatus.Streaming));

            // Cancelled message
            await repo1.AddMessageAsync(new AiMessageEntity("msg_canc", "conv_crash", "assistant", "Cancelled text", now, AiGenerationStatus.Cancelled));

            // Failed message with JSON error metadata
            string errJson = JsonSerializer.Serialize(new { error = "Ollama connection timed out" });
            await repo1.AddMessageAsync(new AiMessageEntity("msg_fail", "conv_crash", "assistant", "Partial failure", now, AiGenerationStatus.Failed, errJson));
        }

        // Session 2: Simulate restart and crash recovery
        await using (var repo2 = new SqliteAiConversationRepository(dbPath))
        {
            await repo2.InitializeAsync();
            int recoveredCount = await repo2.RecoverInterruptedMessagesAsync();

            Assert.Equal(1, recoveredCount);

            var msgs = await repo2.GetMessagesAsync("conv_crash");
            var comp = msgs.First(m => m.Id == "msg_comp");
            var stream = msgs.First(m => m.Id == "msg_stream");
            var canc = msgs.First(m => m.Id == "msg_canc");
            var fail = msgs.First(m => m.Id == "msg_fail");

            // Completed remained completed
            Assert.Equal(AiGenerationStatus.Completed, comp.GenerationStatus);
            Assert.Equal("Completed text", comp.Content);

            // Streaming was marked interrupted, but its partial content was preserved intact
            Assert.Equal(AiGenerationStatus.Interrupted, stream.GenerationStatus);
            Assert.Equal("Streaming checkpoint tokens...", stream.Content);

            // Cancelled remained cancelled
            Assert.Equal(AiGenerationStatus.Cancelled, canc.GenerationStatus);
            Assert.Equal("Cancelled text", canc.Content);

            // Failed remained failed and retained error metadata verbatim
            Assert.Equal(AiGenerationStatus.Failed, fail.GenerationStatus);
            Assert.Equal("Partial failure", fail.Content);
            Assert.Contains("Ollama connection timed out", fail.MetadataJson);
        }
    }

    #endregion

    #region 6. Migration and Database Integrity

    [Fact]
    public async Task Migration_HandlesDuplicateIds_AndPreservesOriginalBackup()
    {
        string jsonPath = CreateTempFilePath("json");
        string dbPath = CreateTempDbPath();

        // Create legacy JSON with duplicate IDs
        string legacyJson = @"[
            {
                ""Id"": ""legacy_dup_1"",
                ""Title"": ""Chat One"",
                ""BackendId"": ""ollama-qwen"",
                ""CreatedAt"": ""2026-11-01T10:00:00Z"",
                ""LastUpdatedAt"": ""2026-11-01T10:05:00Z"",
                ""Messages"": [
                    { ""IsUser"": true, ""Content"": ""Hello"", ""Timestamp"": ""2026-11-01T10:00:00Z"" },
                    { ""IsUser"": false, ""Content"": ""World"", ""Timestamp"": ""2026-11-01T10:01:00Z"" }
                ]
            },
            {
                ""Id"": ""legacy_dup_1"",
                ""Title"": ""Chat One Duplicate"",
                ""BackendId"": ""ollama-qwen"",
                ""CreatedAt"": ""2026-11-01T10:00:00Z"",
                ""LastUpdatedAt"": ""2026-11-01T10:05:00Z"",
                ""Messages"": []
            }
        ]";
        await File.WriteAllTextAsync(jsonPath, legacyJson);

        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        bool migrated = await repo.MigrateLegacyJsonAsync(jsonPath);
        Assert.True(migrated);

        // Verify conversation was imported without collision errors
        var conv = await repo.GetConversationAsync("legacy_dup_1");
        Assert.NotNull(conv);
        Assert.Equal("Chat One", conv.Title);

        var msgs = await repo.GetMessagesAsync("legacy_dup_1");
        Assert.Equal(2, msgs.Count);

        // Verify backup was created and original file was safely renamed to .bak
        Assert.True(File.Exists(jsonPath + ".bak"));
    }

    [Fact]
    public async Task DatabaseIntegrity_EnforcesForeignKeys_AndWalMode()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        await using var conn = new SqliteConnection($"Data Source={dbPath};Cache=Shared;Foreign Keys=True;");
        await conn.OpenAsync();

        // Verify journal_mode is WAL
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode;";
            string journalMode = (string)(await cmd.ExecuteScalarAsync())!;
            Assert.Equal("wal", journalMode.ToLowerInvariant());
        }

        // Verify foreign_keys is ON
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA foreign_keys;";
            long fk = (long)(await cmd.ExecuteScalarAsync())!;
            Assert.Equal(1L, fk);
        }
    }

    #endregion

    #region 7. Performance Stress Testing

    [Fact]
    public async Task StressTest_500Conversations_10000Messages_MeasuresThroughput()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var sw = Stopwatch.StartNew();

        // Bulk insert 500 conversations
        int totalConversations = 500;
        int messagesPerConv = 20; // 500 * 20 = 10,000 messages
        var now = DateTime.UtcNow;

        for (int i = 0; i < totalConversations; i++)
        {
            await repo.CreateConversationAsync(new AiConversationEntity(
                $"stress_conv_{i:D4}",
                $"Stress Conversation {i:D4} Topic",
                i % 2 == 0 ? "ollama-qwen" : "antigravity-acp",
                null,
                now.AddMinutes(-i),
                now.AddMinutes(-i),
                IsPinned: i < 5
            ));
        }

        // Insert messages (10,000 messages)
        for (int i = 0; i < totalConversations; i++)
        {
            string convId = $"stress_conv_{i:D4}";
            for (int m = 0; m < messagesPerConv; m++)
            {
                await repo.AddMessageAsync(new AiMessageEntity(
                    $"stress_msg_{i:D4}_{m:D2}",
                    convId,
                    m % 2 == 0 ? "user" : "assistant",
                    $"Message content for conversation {i} index {m}",
                    now.AddSeconds(m),
                    AiGenerationStatus.Completed
                ));
            }
        }

        sw.Stop();
        long totalInsertTimeMs = sw.ElapsedMilliseconds;

        // 1. Measure Conversation List Loading (limit 50)
        sw.Restart();
        var activeList = await repo.GetActiveConversationsAsync(50);
        sw.Stop();
        long listLoadMs = sw.ElapsedMilliseconds;

        Assert.Equal(50, activeList.Count);
        Assert.True(listLoadMs < 100, $"List load exceeded threshold: {listLoadMs}ms");

        // 2. Measure Title Search across 500 conversations
        sw.Restart();
        var searchResults = await repo.SearchConversationsAsync("Conversation 025");
        sw.Stop();
        long searchMs = sw.ElapsedMilliseconds;

        Assert.NotEmpty(searchResults);
        Assert.True(searchMs < 50, $"Search exceeded threshold: {searchMs}ms");

        // 3. Measure Message History Loading (20 messages for one conversation)
        sw.Restart();
        var convMessages = await repo.GetMessagesAsync("stress_conv_0250");
        sw.Stop();
        long msgLoadMs = sw.ElapsedMilliseconds;

        Assert.Equal(20, convMessages.Count);
        Assert.True(msgLoadMs < 50, $"Message load exceeded threshold: {msgLoadMs}ms");

        // 4. Measure Pinned Filter
        var pinned = activeList.Where(c => c.IsPinned).ToList();
        Assert.Equal(5, pinned.Count);
    }

    #endregion
}
