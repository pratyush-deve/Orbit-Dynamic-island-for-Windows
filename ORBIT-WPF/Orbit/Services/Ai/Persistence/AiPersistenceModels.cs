using System;

namespace Orbit.Services.Ai.Persistence;

/// <summary>
/// Authoritative generation status values for message lifecycle tracking.
/// </summary>
public static class AiGenerationStatus
{
    public const string Completed = "completed";
    public const string Streaming = "streaming";
    public const string Cancelled = "cancelled";
    public const string Interrupted = "interrupted";
    public const string Failed = "failed";

    public static bool IsValid(string? status) =>
        status is Completed or Streaming or Cancelled or Interrupted or Failed;
}

/// <summary>
/// Entity representing a persisted AI conversation.
/// </summary>
public record AiConversationEntity(
    string Id,
    string Title,
    string BackendId,
    string? WorkspacePath,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    bool IsPinned = false,
    bool IsArchived = false,
    bool IsDeleted = false,
    string Origin = "Desktop"
);

/// <summary>
/// Entity representing a single message in an AI conversation.
/// </summary>
public record AiMessageEntity(
    string Id,
    string ConversationId,
    string Role,
    string Content,
    DateTime TimestampUtc,
    string GenerationStatus = AiGenerationStatus.Completed,
    string? MetadataJson = null
);

/// <summary>
/// Entity representing a tool execution lifecycle event associated with a message.
/// </summary>
public record AiToolActivityEntity(
    string Id,
    string MessageId,
    string ToolCallId,
    string ToolName,
    string Description,
    string Status,
    string? ArgumentsSummary,
    string? ResultSummary,
    DateTime TimestampUtc
);
