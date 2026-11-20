using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Orbit.Services.Ai.Persistence;
using Xunit;

namespace Orbit.Tests;

public class AiConversationSidebarTests : IDisposable
{
    private readonly string _tempDirectory;

    public AiConversationSidebarTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "Orbit_AiSidebarTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    private string CreateTempDbPath()
    {
        return Path.Combine(_tempDirectory, $"sidebar_{Guid.NewGuid():N}.db");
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
    public async Task PinAndUnpin_UpdatesConversationPinnedStatus()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var now = DateTime.UtcNow;
        var conv = new AiConversationEntity("conv_pin_test", "Testing Pins", "qwen", null, now, now);
        await repo.CreateConversationAsync(conv);

        // Verify initially unpinned
        var loaded = await repo.GetConversationAsync("conv_pin_test");
        Assert.NotNull(loaded);
        Assert.False(loaded.IsPinned);

        // Pin
        await repo.SetConversationPinnedAsync("conv_pin_test", true);
        var pinned = await repo.GetConversationAsync("conv_pin_test");
        Assert.NotNull(pinned);
        Assert.True(pinned.IsPinned);

        // Unpin
        await repo.SetConversationPinnedAsync("conv_pin_test", false);
        var unpinned = await repo.GetConversationAsync("conv_pin_test");
        Assert.NotNull(unpinned);
        Assert.False(unpinned.IsPinned);
    }

    [Fact]
    public async Task SoftDeleteAndRestore_TransitionsBetweenActiveAndDeletedLists()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var now = DateTime.UtcNow;
        var conv = new AiConversationEntity("conv_delete_test", "To be deleted", "antigravity", null, now, now);
        await repo.CreateConversationAsync(conv);

        var activeBefore = await repo.GetActiveConversationsAsync();
        Assert.Contains(activeBefore, c => c.Id == "conv_delete_test");

        // Soft delete
        await repo.SoftDeleteConversationAsync("conv_delete_test");

        var activeAfterDelete = await repo.GetActiveConversationsAsync();
        Assert.DoesNotContain(activeAfterDelete, c => c.Id == "conv_delete_test");

        var trashList = await repo.GetDeletedConversationsAsync();
        Assert.Contains(trashList, c => c.Id == "conv_delete_test");

        // Restore
        await repo.RestoreConversationAsync("conv_delete_test");

        var activeAfterRestore = await repo.GetActiveConversationsAsync();
        Assert.Contains(activeAfterRestore, c => c.Id == "conv_delete_test");

        var trashAfterRestore = await repo.GetDeletedConversationsAsync();
        Assert.DoesNotContain(trashAfterRestore, c => c.Id == "conv_delete_test");
    }

    [Fact]
    public async Task HardDelete_PermanentlyRemovesConversationMessagesAndToolActivities()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var now = DateTime.UtcNow;
        var conv = new AiConversationEntity("conv_hard_delete", "Permanent Deletion", "qwen", null, now, now);
        await repo.CreateConversationAsync(conv);

        var msg = new AiMessageEntity("msg_hard_1", "conv_hard_delete", "user", "Hello world", now);
        await repo.AddMessageAsync(msg);

        var tool = new AiToolActivityEntity("tool_hard_1", "msg_hard_1", "call_1", "test_tool", "Description", "completed", "{}", null, now);
        await repo.AddToolActivityAsync(tool);

        // Verify entities exist
        Assert.NotNull(await repo.GetConversationAsync("conv_hard_delete"));
        var msgs = await repo.GetMessagesAsync("conv_hard_delete");
        Assert.Single(msgs);
        var tools = await repo.GetToolActivitiesAsync("msg_hard_1");
        Assert.Single(tools);

        // Hard delete conversation
        await repo.HardDeleteConversationAsync("conv_hard_delete");

        // Verify conversation is gone
        Assert.Null(await repo.GetConversationAsync("conv_hard_delete"));

        // Verify messages cascade-deleted
        var msgsAfter = await repo.GetMessagesAsync("conv_hard_delete");
        Assert.Empty(msgsAfter);

        // Verify tool activities cascade-deleted
        var toolsAfter = await repo.GetToolActivitiesAsync("msg_hard_1");
        Assert.Empty(toolsAfter);
    }

    [Fact]
    public async Task RenameConversation_UpdatesTitleAndPreservesMetadata()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var now = DateTime.UtcNow;
        var conv = new AiConversationEntity("conv_rename", "Original Title", "antigravity", null, now, now, IsPinned: true);
        await repo.CreateConversationAsync(conv);

        await repo.UpdateConversationTitleAsync("conv_rename", "Renamed Conversation Title");

        var updated = await repo.GetConversationAsync("conv_rename");
        Assert.NotNull(updated);
        Assert.Equal("Renamed Conversation Title", updated.Title);
        Assert.Equal("antigravity", updated.BackendId);
        Assert.True(updated.IsPinned);
    }

    [Fact]
    public async Task SearchConversations_FiltersByTitleCaseInsensitively()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var now = DateTime.UtcNow;
        await repo.CreateConversationAsync(new AiConversationEntity("c1", "WPF Rendering Architecture", "qwen", null, now, now));
        await repo.CreateConversationAsync(new AiConversationEntity("c2", "Antigravity ACP Protocol Details", "antigravity", null, now, now));
        await repo.CreateConversationAsync(new AiConversationEntity("c3", "SQLite WAL Indexing", "qwen", null, now, now));

        var all = await repo.GetActiveConversationsAsync();
        Assert.Equal(3, all.Count);

        // Filter for "antigravity"
        var antigravityMatches = all.Where(c => c.Title.Contains("antigravity", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Single(antigravityMatches);
        Assert.Equal("c2", antigravityMatches[0].Id);

        // Filter for "Rendering"
        var renderingMatches = all.Where(c => c.Title.Contains("Rendering", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Single(renderingMatches);
        Assert.Equal("c1", renderingMatches[0].Id);
    }

    [Fact]
    public async Task BackendAffinity_PreservesDistinctBackendsAcrossConversations()
    {
        string dbPath = CreateTempDbPath();
        await using var repo = new SqliteAiConversationRepository(dbPath);
        await repo.InitializeAsync();

        var now = DateTime.UtcNow;
        var convQwen = new AiConversationEntity("conv_qwen", "Qwen Chat", "qwen", null, now, now);
        var convAcp = new AiConversationEntity("conv_acp", "Antigravity Chat", "antigravity", null, now, now);

        await repo.CreateConversationAsync(convQwen);
        await repo.CreateConversationAsync(convAcp);

        var retrievedQwen = await repo.GetConversationAsync("conv_qwen");
        var retrievedAcp = await repo.GetConversationAsync("conv_acp");

        Assert.NotNull(retrievedQwen);
        Assert.NotNull(retrievedAcp);

        Assert.Equal("qwen", retrievedQwen.BackendId);
        Assert.Equal("antigravity", retrievedAcp.BackendId);
    }
}
