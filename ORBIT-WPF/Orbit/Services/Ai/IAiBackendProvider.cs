using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.Ai;

/// <summary>
/// Status state of an AI backend provider.
/// </summary>
public enum AiBackendState
{
    Uninitialized,
    Initializing,
    Ready,
    Degraded,
    Offline,
    Error
}

/// <summary>
/// Informational metadata describing an AI backend provider.
/// </summary>
public record AiBackendInfo(
    string BackendId,
    string DisplayName,
    string Description,
    bool SupportsStreaming = true,
    bool RequiresProject = false
);

/// <summary>
/// Current operational health and availability status of a backend.
/// </summary>
public record AiBackendStatus(
    AiBackendState State,
    bool IsAvailable,
    string? Message = null
);

/// <summary>
/// Context representation of a session or thread in a backend.
/// </summary>
public record AiSessionInfo(
    string SessionId,
    string BackendId,
    string? Title = null,
    string? WorkspacePath = null,
    DateTime CreatedAt = default
);

/// <summary>
/// Kind of streamed chunk or event emitted during prompt generation.
/// Extensible for Phase 3 tool execution and permission requests.
/// </summary>
public enum AiChunkKind
{
    Text,
    Thought,
    Status,
    ToolCall,
    Error
}

/// <summary>
/// Single incremental unit of response emitted by a backend provider.
/// </summary>
public record AiResponseChunk(
    string Content,
    AiChunkKind Kind = AiChunkKind.Text,
    string? Detail = null
);

/// <summary>
/// Contract for AI backend providers in ORBIT (e.g. Ollama/Qwen, Antigravity ACP, etc.).
/// </summary>
public interface IAiBackendProvider : IDisposable
{
    /// <summary>
    /// Metadata describing the provider.
    /// </summary>
    AiBackendInfo Info { get; }

    /// <summary>
    /// Event raised when the backend operational status changes.
    /// </summary>
    event Action<AiBackendStatus>? StatusChanged;

    /// <summary>
    /// Gets current operational status.
    /// </summary>
    AiBackendStatus GetStatus();

    /// <summary>
    /// Checks health and updates operational status.
    /// </summary>
    Task<AiBackendStatus> CheckHealthAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Initializes provider resources (e.g. server ping, daemon check, etc.).
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams an AI response for the given messages/prompt.
    /// </summary>
    IAsyncEnumerable<AiResponseChunk> StreamChatAsync(
        IEnumerable<AiChatMessage> messages,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests cancellation of active generation if supported by provider.
    /// </summary>
    void CancelActiveGeneration();
}
