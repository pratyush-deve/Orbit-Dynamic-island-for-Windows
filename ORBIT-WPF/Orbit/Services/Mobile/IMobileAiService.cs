using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.Ai.Acp.Models;
using Orbit.Services.Ai.Persistence;

namespace Orbit.Services.Mobile;

public enum MobilePermissionMode
{
    AutoApproveSafe,
    AlwaysAsk,
    AutoApproveAll
}

public record MobileAiStatus(
    bool IsAvailable,
    string State, // "ready", "connecting", "unavailable"
    string Backend,
    string? Message,
    string PermissionMode
);

public record MobileAiConversation(
    string Id,
    string Title,
    string BackendId,
    string? WorkspacePath,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    bool IsPinned,
    bool IsArchived,
    string Origin
);

public record MobileAiMessage(
    string Id,
    string ConversationId,
    string Role,
    string Content,
    DateTime TimestampUtc,
    string GenerationStatus,
    IReadOnlyList<AiToolActivityEntity>? ToolActivities = null
);

public record MobileAiEvent(
    string Type, // "chunk", "thought", "tool", "permission_request", "complete", "error", "conversation_updated"
    string ConversationId,
    string? MessageId = null,
    string? Text = null,
    string? ToolCallId = null,
    string? ToolTitle = null,
    string? ToolName = null,
    string? ToolStatus = null,
    string? ToolDetail = null,
    object? RequestId = null,
    string? Description = null,
    IReadOnlyList<AcpPermissionOption>? Options = null,
    string? Error = null
);

public interface IMobileAiService : IDisposable
{
    event Action<MobileAiEvent>? LiveAiEventOccurred;

    MobilePermissionMode PermissionMode { get; set; }

    Task<MobileAiStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MobileAiConversation>> GetConversationsAsync(string? origin = null, CancellationToken cancellationToken = default);

    Task<MobileAiConversation?> GetConversationAsync(string conversationId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MobileAiMessage>> GetMessagesAsync(string conversationId, CancellationToken cancellationToken = default);

    Task<MobileAiConversation> CreateConversationAsync(string? title = null, string origin = "Mobile", string? conversationId = null, CancellationToken cancellationToken = default);

    Task<MobileAiConversation?> RenameConversationAsync(string conversationId, string newTitle, CancellationToken cancellationToken = default);

    Task SoftDeleteConversationAsync(string conversationId, CancellationToken cancellationToken = default);

    IAsyncEnumerable<MobileAiEvent> StreamPromptAsync(
        string conversationId,
        string prompt,
        string? userMessageId = null,
        string? assistantMessageId = null,
        CancellationToken cancellationToken = default);

    Task<bool> ResolvePermissionAsync(string requestId, string optionId);

    void CancelActiveGeneration(string conversationId);
}
