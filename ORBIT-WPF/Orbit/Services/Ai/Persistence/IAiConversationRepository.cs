using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.Ai.Persistence;

/// <summary>
/// Asynchronous persistence contract for ORBIT AI conversations, messages, and tool activities.
/// Enforces non-blocking reads, serialized writes, and crash recovery.
/// </summary>
public interface IAiConversationRepository : IAsyncDisposable, IDisposable
{
    /// <summary>
    /// Gets whether the underlying SQLite repository is initialized and available.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Gets whether the repository is operating in in-memory fallback mode due to disk or permission errors.
    /// In this mode, data will NOT persist across restarts.
    /// </summary>
    bool IsInMemoryFallback { get; }

    /// <summary>
    /// Gets the resolved file system path of the database.
    /// </summary>
    string DatabasePath { get; }

    /// <summary>
    /// Initializes database connection, verifies WAL configuration, executes schema creation,
    /// and checks schema versioning.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    #region Conversation Operations

    /// <summary>
    /// Retrieves active (non-deleted) conversations sorted by updated_at descending.
    /// </summary>
    Task<IReadOnlyList<AiConversationEntity>> GetActiveConversationsAsync(int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves active (non-deleted) conversations optionally filtered by origin ('Desktop' or 'Mobile').
    /// </summary>
    Task<IReadOnlyList<AiConversationEntity>> GetActiveConversationsAsync(string? origin, int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves active conversations strictly originated from Windows Desktop.
    /// </summary>
    Task<IReadOnlyList<AiConversationEntity>> GetDesktopConversationsAsync(int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves active conversations strictly originated from Mobile.
    /// </summary>
    Task<IReadOnlyList<AiConversationEntity>> GetMobileConversationsAsync(int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches active conversations by title (case-insensitive).
    /// </summary>
    Task<IReadOnlyList<AiConversationEntity>> SearchConversationsAsync(string query, int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves a single conversation by ID.
    /// </summary>
    Task<AiConversationEntity?> GetConversationAsync(string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new conversation record.
    /// </summary>
    Task<AiConversationEntity> CreateConversationAsync(AiConversationEntity conversation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a conversation's title and touches updated_at.
    /// </summary>
    Task UpdateConversationTitleAsync(string conversationId, string title, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a conversation's backend affinity ('ollama-qwen' or 'antigravity-acp').
    /// </summary>
    Task UpdateConversationBackendAsync(string conversationId, string backendId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a conversation's associated project/workspace path.
    /// </summary>
    Task UpdateConversationWorkspaceAsync(string conversationId, string? workspacePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes a conversation (sets is_deleted = 1).
    /// </summary>
    Task SoftDeleteConversationAsync(string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores a soft-deleted conversation (sets is_deleted = 0).
    /// </summary>
    Task RestoreConversationAsync(string conversationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pins or unpins a conversation.
    /// </summary>
    Task SetConversationPinnedAsync(string conversationId, bool isPinned, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves soft-deleted conversations sorted by updated_at descending.
    /// </summary>
    Task<IReadOnlyList<AiConversationEntity>> GetDeletedConversationsAsync(int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently deletes a conversation and cascade-deletes all associated messages and tool activities.
    /// </summary>
    Task HardDeleteConversationAsync(string conversationId, CancellationToken cancellationToken = default);

    #endregion

    #region Message Operations

    /// <summary>
    /// Retrieves messages for a conversation sorted by timestamp ascending.
    /// </summary>
    Task<IReadOnlyList<AiMessageEntity>> GetMessagesAsync(string conversationId, int limit = 200, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a message to a conversation and touches the conversation's updated_at timestamp.
    /// </summary>
    Task<AiMessageEntity> AddMessageAsync(AiMessageEntity message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an existing message's content and lifecycle status (e.g. streaming checkpoint or completion).
    /// </summary>
    Task UpdateMessageContentAndStatusAsync(string messageId, string content, string generationStatus, string? metadataJson = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Recovers any in-flight messages left in 'streaming' state after a crash or forceful termination,
    /// marking them as 'interrupted'.
    /// </summary>
    Task<int> RecoverInterruptedMessagesAsync(CancellationToken cancellationToken = default);

    #endregion

    #region Tool Activity Operations

    /// <summary>
    /// Retrieves tool activities associated with a message sorted by timestamp ascending.
    /// </summary>
    Task<IReadOnlyList<AiToolActivityEntity>> GetToolActivitiesAsync(string messageId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a tool activity record.
    /// </summary>
    Task AddToolActivityAsync(AiToolActivityEntity toolActivity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a tool activity's status and optional summaries.
    /// </summary>
    Task UpdateToolActivityStatusAsync(string toolActivityId, string status, string? argumentsSummary = null, string? resultSummary = null, CancellationToken cancellationToken = default);

    #endregion

    #region Migration

    /// <summary>
    /// Reversibly migrates legacy ai_chat_sessions.json into the SQLite database.
    /// The original file is preserved until all validation and count checks succeed.
    /// </summary>
    Task<bool> MigrateLegacyJsonAsync(string jsonFilePath, CancellationToken cancellationToken = default);

    #endregion
}
