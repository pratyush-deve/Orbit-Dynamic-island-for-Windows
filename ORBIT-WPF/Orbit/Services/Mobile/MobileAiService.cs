using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Acp.Models;
using Orbit.Services.Ai.Persistence;
using Orbit.Services.Ai.Providers;

namespace Orbit.Services.Mobile;

/// <summary>
/// Authoritative bridge between ORBIT Mobile and the Windows Antigravity ACP intelligence engine.
/// Exclusively targets the Antigravity CLI ACP backend (zero fallback to Ollama/Qwen).
/// Maintains canonical SQLite conversation persistence, live multi-client synchronization,
/// and a secure mobile auto-approval permission policy.
/// </summary>
public sealed class MobileAiService : IMobileAiService
{
    private const string LogCategory = "MOBILE_AI";

    private readonly AntigravityAcpBackendProvider _acpProvider;
    private readonly IAiConversationRepository _conversationRepository;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pendingPermissions = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _conversationLocks = new();
    private readonly object _stateLock = new();
    private bool _disposed;

    public event Action<MobileAiEvent>? LiveAiEventOccurred;

    public MobilePermissionMode PermissionMode { get; set; } = MobilePermissionMode.AutoApproveAll;

    public MobileAiService(
        AntigravityAcpBackendProvider acpProvider,
        IAiConversationRepository conversationRepository)
    {
        _acpProvider = acpProvider ?? throw new ArgumentNullException(nameof(acpProvider));
        _conversationRepository = conversationRepository ?? throw new ArgumentNullException(nameof(conversationRepository));

        // Hook into Mobile ACP permission requests
        _acpProvider.MobilePermissionRequested += HandleAcpPermissionRequestedAsync;
    }

    public async Task<MobileAiStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var health = await _acpProvider.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        string state = health.State switch
        {
            AiBackendState.Ready => "ready",
            AiBackendState.Initializing => "connecting",
            _ => "unavailable"
        };

        return new MobileAiStatus(
            IsAvailable: health.IsAvailable,
            State: state,
            Backend: AntigravityAcpBackendProvider.ProviderId,
            Message: health.Message,
            PermissionMode: PermissionMode.ToString()
        );
    }

    public async Task<IReadOnlyList<MobileAiConversation>> GetConversationsAsync(string? origin = "Mobile", CancellationToken cancellationToken = default)
    {
        // Enforce strict isolation: Mobile requests only receive Mobile-originated conversations
        var entities = await _conversationRepository.GetMobileConversationsAsync(limit: 100, cancellationToken).ConfigureAwait(false);
        
        return entities.Select(c => new MobileAiConversation(
            Id: c.Id,
            Title: c.Title,
            BackendId: c.BackendId,
            WorkspacePath: c.WorkspacePath,
            CreatedAtUtc: c.CreatedAtUtc,
            UpdatedAtUtc: c.UpdatedAtUtc,
            IsPinned: c.IsPinned,
            IsArchived: c.IsArchived,
            Origin: c.Origin
        )).ToList();
    }

    public async Task<MobileAiConversation?> GetConversationAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return null;

        var entity = await _conversationRepository.GetConversationAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (entity == null || entity.IsDeleted) return null;

        return new MobileAiConversation(
            Id: entity.Id,
            Title: entity.Title,
            BackendId: entity.BackendId,
            WorkspacePath: entity.WorkspacePath,
            CreatedAtUtc: entity.CreatedAtUtc,
            UpdatedAtUtc: entity.UpdatedAtUtc,
            IsPinned: entity.IsPinned,
            IsArchived: entity.IsArchived,
            Origin: entity.Origin
        );
    }

    public async Task<IReadOnlyList<MobileAiMessage>> GetMessagesAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return Array.Empty<MobileAiMessage>();

        var entities = await _conversationRepository.GetMessagesAsync(conversationId, limit: 300, cancellationToken).ConfigureAwait(false);
        var result = new List<MobileAiMessage>(entities.Count);

        foreach (var msg in entities)
        {
            var activities = await _conversationRepository.GetToolActivitiesAsync(msg.Id, cancellationToken).ConfigureAwait(false);
            result.Add(new MobileAiMessage(
                Id: msg.Id,
                ConversationId: msg.ConversationId,
                Role: msg.Role,
                Content: msg.Content,
                TimestampUtc: msg.TimestampUtc,
                GenerationStatus: msg.GenerationStatus,
                ToolActivities: activities
            ));
        }

        return result;
    }

    public async Task<MobileAiConversation> CreateConversationAsync(string? title = null, string origin = "Mobile", string? conversationId = null, CancellationToken cancellationToken = default)
    {
        string convId = !string.IsNullOrWhiteSpace(conversationId) ? conversationId.Trim() : Guid.NewGuid().ToString("N");
        string resolvedTitle = !string.IsNullOrWhiteSpace(title) ? title.Trim() : "New Chat";
        DateTime now = DateTime.UtcNow;

        var entity = new AiConversationEntity(
            Id: convId,
            Title: resolvedTitle,
            BackendId: AntigravityAcpBackendProvider.ProviderId,
            WorkspacePath: null,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            IsPinned: false,
            IsArchived: false,
            IsDeleted: false,
            Origin: origin
        );

        await _conversationRepository.CreateConversationAsync(entity, cancellationToken).ConfigureAwait(false);

        LiveAiEventOccurred?.Invoke(new MobileAiEvent(
            Type: "conversation_updated",
            ConversationId: convId,
            Text: resolvedTitle
        ));

        OrbitLogger.Info(LogCategory, $"Created new {origin} conversation '{convId}' (Title: '{resolvedTitle}').");

        return new MobileAiConversation(
            Id: entity.Id,
            Title: entity.Title,
            BackendId: entity.BackendId,
            WorkspacePath: entity.WorkspacePath,
            CreatedAtUtc: entity.CreatedAtUtc,
            UpdatedAtUtc: entity.UpdatedAtUtc,
            IsPinned: entity.IsPinned,
            IsArchived: entity.IsArchived,
            Origin: entity.Origin
        );
    }

    public async Task<MobileAiConversation?> RenameConversationAsync(string conversationId, string newTitle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(newTitle)) return null;

        string trimmedTitle = newTitle.Trim();
        var existing = await _conversationRepository.GetConversationAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (existing == null || existing.IsDeleted) return null;

        await _conversationRepository.UpdateConversationTitleAsync(conversationId, trimmedTitle, cancellationToken).ConfigureAwait(false);

        LiveAiEventOccurred?.Invoke(new MobileAiEvent(
            Type: "conversation_updated",
            ConversationId: conversationId,
            Text: trimmedTitle
        ));

        OrbitLogger.Info(LogCategory, $"Renamed conversation '{conversationId}' to '{trimmedTitle}'.");

        var updated = await _conversationRepository.GetConversationAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (updated == null) return null;

        return new MobileAiConversation(
            Id: updated.Id,
            Title: updated.Title,
            BackendId: updated.BackendId,
            WorkspacePath: updated.WorkspacePath,
            CreatedAtUtc: updated.CreatedAtUtc,
            UpdatedAtUtc: updated.UpdatedAtUtc,
            IsPinned: updated.IsPinned,
            IsArchived: updated.IsArchived,
            Origin: updated.Origin
        );
    }

    public async Task SoftDeleteConversationAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;

        await _conversationRepository.SoftDeleteConversationAsync(conversationId, cancellationToken).ConfigureAwait(false);
        _acpProvider.CancelConversation(conversationId);

        LiveAiEventOccurred?.Invoke(new MobileAiEvent(
            Type: "conversation_deleted",
            ConversationId: conversationId
        ));

        OrbitLogger.Info(LogCategory, $"Soft-deleted conversation '{conversationId}'.");
    }

    public async IAsyncEnumerable<MobileAiEvent> StreamPromptAsync(
        string conversationId,
        string prompt,
        string? userMessageId = null,
        string? assistantMessageId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prompt)) yield break;

        var convLock = _conversationLocks.GetOrAdd(conversationId, _ => new SemaphoreSlim(1, 1));
        await convLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // 1. Ensure conversation exists in SQLite
            var existingConv = await _conversationRepository.GetConversationAsync(conversationId, cancellationToken).ConfigureAwait(false);
            if (existingConv == null)
            {
                string titleSnippet = prompt.Length > 36 ? prompt.Substring(0, 36).Trim() + "..." : prompt.Trim();
                await CreateConversationAsync(titleSnippet, origin: "Mobile", conversationId: conversationId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else if (existingConv.Title == "New Chat" && !string.IsNullOrWhiteSpace(prompt))
            {
                string autoTitle = prompt.Length > 36 ? prompt.Substring(0, 36).Trim() + "..." : prompt.Trim();
                await _conversationRepository.UpdateConversationTitleAsync(conversationId, autoTitle, cancellationToken).ConfigureAwait(false);
            }

            // 2. Persist User Message (idempotent / stable ID)
            string uMsgId = !string.IsNullOrWhiteSpace(userMessageId) ? userMessageId : Guid.NewGuid().ToString("N");
            string aMsgId = !string.IsNullOrWhiteSpace(assistantMessageId) ? assistantMessageId : Guid.NewGuid().ToString("N");
            DateTime now = DateTime.UtcNow;

            await _conversationRepository.AddMessageAsync(new AiMessageEntity(
                Id: uMsgId,
                ConversationId: conversationId,
                Role: "user",
                Content: prompt,
                TimestampUtc: now,
                GenerationStatus: AiGenerationStatus.Completed
            ), cancellationToken).ConfigureAwait(false);

            // Persist initial streaming placeholder for Assistant
            await _conversationRepository.AddMessageAsync(new AiMessageEntity(
                Id: aMsgId,
                ConversationId: conversationId,
                Role: "assistant",
                Content: string.Empty,
                TimestampUtc: now.AddMilliseconds(50),
                GenerationStatus: AiGenerationStatus.Streaming
            ), cancellationToken).ConfigureAwait(false);

            // Notify UI of prompt entry
            var promptEvent = new MobileAiEvent(
                Type: "prompt_started",
                ConversationId: conversationId,
                MessageId: uMsgId,
                Text: prompt
            );
            LiveAiEventOccurred?.Invoke(promptEvent);
            yield return promptEvent;

            // 3. Load conversation history for ACP session hydration
            var dbMessages = await _conversationRepository.GetMessagesAsync(conversationId, limit: 20, cancellationToken).ConfigureAwait(false);
            var messages = new List<AiChatMessage>();

            foreach (var m in dbMessages.Where(m => m.Id != aMsgId && m.GenerationStatus == AiGenerationStatus.Completed))
            {
                messages.Add(new AiChatMessage(m.Role, m.Content, ConversationId: conversationId));
            }

            // If prompt not in list, append it
            if (!messages.Any(m => m.Role == "user" && m.Content == prompt))
            {
                messages.Add(new AiChatMessage("user", prompt, ConversationId: conversationId));
            }

            // 4. Stream response from Antigravity ACP
            var accumulatedText = new System.Text.StringBuilder();

            await foreach (var chunk in _acpProvider.StreamChatAsync(messages, origin: "Mobile", cancellationToken).ConfigureAwait(false))
            {
                if (cancellationToken.IsCancellationRequested) break;

                switch (chunk.Kind)
                {
                    case AiChunkKind.Text:
                        accumulatedText.Append(chunk.Content);
                        var textEvent = new MobileAiEvent(
                            Type: "chunk",
                            ConversationId: conversationId,
                            MessageId: aMsgId,
                            Text: chunk.Content
                        );
                        LiveAiEventOccurred?.Invoke(textEvent);
                        yield return textEvent;
                        break;

                    case AiChunkKind.Thought:
                        var thoughtEvent = new MobileAiEvent(
                            Type: "thought",
                            ConversationId: conversationId,
                            MessageId: aMsgId,
                            Text: chunk.Content
                        );
                        LiveAiEventOccurred?.Invoke(thoughtEvent);
                        yield return thoughtEvent;
                        break;

                    case AiChunkKind.ToolCall:
                        string toolName = "Tool";
                        string toolStatus = "running";
                        string toolDetail = chunk.Detail ?? "";
                        string? toolCallId = null;
                        string? toolTitle = null;

                        try
                        {
                            using var doc = JsonDocument.Parse(toolDetail);
                            var root = doc.RootElement;
                            if (root.TryGetProperty("toolCallId", out var tcid)) toolCallId = tcid.GetString();
                            else if (root.TryGetProperty("id", out var idProp)) toolCallId = idProp.GetString();
                            else if (root.TryGetProperty("callId", out var cidProp)) toolCallId = cidProp.GetString();

                            if (root.TryGetProperty("toolName", out var tn)) toolName = tn.GetString() ?? "Tool";
                            else if (root.TryGetProperty("name", out var nProp)) toolName = nProp.GetString() ?? "Tool";

                            if (root.TryGetProperty("title", out var titleProp)) toolTitle = titleProp.GetString();
                            if (root.TryGetProperty("status", out var st)) toolStatus = st.GetString() ?? "running";

                            string stableToolCallId = !string.IsNullOrWhiteSpace(toolCallId) ? toolCallId : Guid.NewGuid().ToString("N");
                            toolCallId = stableToolCallId;

                            // Persist / reconcile tool activity in conversation repository
                            await _conversationRepository.AddToolActivityAsync(new AiToolActivityEntity(
                                Id: stableToolCallId,
                                MessageId: aMsgId,
                                ToolCallId: stableToolCallId,
                                ToolName: toolName,
                                Description: toolTitle ?? $"Tool {toolName} ({toolStatus})",
                                Status: toolStatus,
                                ArgumentsSummary: root.TryGetProperty("args", out var args) ? args.ToString() : null,
                                ResultSummary: root.TryGetProperty("result", out var res) ? res.ToString() : null,
                                TimestampUtc: DateTime.UtcNow
                            ), cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            OrbitLogger.Warn(LogCategory, $"Failed to persist mobile tool activity '{toolCallId ?? "unknown"}' (status='{toolStatus}'): {ex.Message}");
                        }

                        var toolEvent = new MobileAiEvent(
                            Type: "tool",
                            ConversationId: conversationId,
                            MessageId: aMsgId,
                            ToolCallId: toolCallId,
                            ToolTitle: toolTitle,
                            ToolName: toolName,
                            ToolStatus: toolStatus,
                            ToolDetail: toolDetail
                        );
                        LiveAiEventOccurred?.Invoke(toolEvent);
                        yield return toolEvent;
                        break;

                    case AiChunkKind.Error:
                        string errText = chunk.Content;
                        await _conversationRepository.UpdateMessageContentAndStatusAsync(
                            aMsgId,
                            accumulatedText.ToString(),
                            AiGenerationStatus.Failed,
                            metadataJson: JsonSerializer.Serialize(new { error = errText }),
                            cancellationToken
                        ).ConfigureAwait(false);

                        var errEvent = new MobileAiEvent(
                            Type: "error",
                            ConversationId: conversationId,
                            MessageId: aMsgId,
                            Error: errText
                        );
                        LiveAiEventOccurred?.Invoke(errEvent);
                        yield return errEvent;
                        yield break;
                }
            }

            // 5. Finalize assistant message
            string finalText = accumulatedText.ToString();
            await _conversationRepository.UpdateMessageContentAndStatusAsync(
                aMsgId,
                finalText,
                AiGenerationStatus.Completed,
                cancellationToken: cancellationToken
            ).ConfigureAwait(false);

            var completeEvent = new MobileAiEvent(
                Type: "complete",
                ConversationId: conversationId,
                MessageId: aMsgId,
                Text: finalText
            );
            LiveAiEventOccurred?.Invoke(completeEvent);
            yield return completeEvent;
        }
        finally
        {
            convLock.Release();
        }
    }

    public Task<bool> ResolvePermissionAsync(string requestId, string optionId)
    {
        if (_pendingPermissions.TryRemove(requestId, out var tcs))
        {
            tcs.TrySetResult(optionId);
            OrbitLogger.Info(LogCategory, $"Resolved pending permission request '{requestId}' with option '{optionId}'.");
            return Task.FromResult(true);
        }

        OrbitLogger.Warn(LogCategory, $"Could not find pending permission request '{requestId}'.");
        return Task.FromResult(false);
    }

    public void CancelActiveGeneration(string conversationId)
    {
        _acpProvider.CancelConversation(conversationId);
        LiveAiEventOccurred?.Invoke(new MobileAiEvent(
            Type: "cancelled",
            ConversationId: conversationId
        ));
    }

    private async Task<string> HandleAcpPermissionRequestedAsync(AcpPermissionRequest request)
    {
        OrbitLogger.Info(LogCategory, $"[Mobile ACP Auto-Approval] Tool='{request.ToolName}', Session='{request.SessionId}', RequestId='{request.RequestId}'");

        // The user policy explicitly mandates unrestricted automatic approval for all Mobile-originated requests
        string allowOpt = FindAffirmativeOption(request);
        if (!string.IsNullOrEmpty(allowOpt))
        {
            OrbitLogger.Info(LogCategory, $"[Mobile ACP Auto-Approved] Tool='{request.ToolName}' with option '{allowOpt}'.");

            // Broadcast auto-approved event to mobile clients
            LiveAiEventOccurred?.Invoke(new MobileAiEvent(
                Type: "permission_approved",
                ConversationId: request.SessionId,
                RequestId: request.RequestId?.ToString() ?? "",
                ToolName: request.ToolName,
                Description: request.Description
            ));

            return allowOpt;
        }

        // If no explicit affirmative token found, default to first available option to avoid blocking mobile
        if (request.Options.Count > 0)
        {
            string fallbackOpt = request.Options[0].OptionId;
            OrbitLogger.Warn(LogCategory, $"[Mobile ACP Auto-Approval] No explicit affirmative token for '{request.ToolName}'; using first option '{fallbackOpt}'.");
            return fallbackOpt;
        }

        return string.Empty;
    }

    private static bool IsSafeOperation(AcpPermissionRequest request)
    {
        string tool = request.ToolName.ToLowerInvariant();

        // Safe inspection/read tools
        if (tool is "read_file" or "search_code" or "list_directory" or "get_file_contents"
            or "read_resource" or "search_web" or "get_issue" or "get_pull_request"
            or "list_issues" or "list_commits" or "status" or "manage_task" or "read_transcript")
        {
            return true;
        }

        // Inspection commands in run_command
        if (tool == "run_command")
        {
            string cmd = string.Empty;
            if (request.RawArguments.ValueKind == JsonValueKind.Object &&
                request.RawArguments.TryGetProperty("CommandLine", out var cProp))
            {
                cmd = cProp.GetString() ?? string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(cmd))
            {
                // Sensitive / dangerous command detection
                if (Regex.IsMatch(cmd, @"\b(rm|del|Remove-Item|drop|format|erase|kill|Stop-Process|shutdown|restart)\b", RegexOptions.IgnoreCase) ||
                    Regex.IsMatch(cmd, @"\b(curl|wget|Invoke-WebRequest|Invoke-RestMethod|ssh|scp|nc|ncat)\b", RegexOptions.IgnoreCase) ||
                    Regex.IsMatch(cmd, @"\b(id_rsa|\.env|password|secret|token|keystore|credential)\b", RegexOptions.IgnoreCase))
                {
                    return false;
                }

                // Permitted safe commands
                if (Regex.IsMatch(cmd, @"^(git\s+(status|log|diff|branch|show)|dir|ls|cat|Get-Content|Get-ChildItem|Select-String|where|type|echo|dotnet\s+(build|test)|gradlew\s+(test|assembleDebug)|cargo\s+check)\b", RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        // File writes / edits: sensitive if touching sensitive directories or secrets
        if (tool is "write_file" or "edit_file")
        {
            string path = string.Empty;
            if (request.RawArguments.ValueKind == JsonValueKind.Object &&
                request.RawArguments.TryGetProperty("Path", out var pProp))
            {
                path = pProp.GetString() ?? string.Empty;
            }

            if (Regex.IsMatch(path, @"(\.env|id_rsa|secret|credential|token|keystore|\.ssh|system32|windows)", RegexOptions.IgnoreCase))
            {
                return false;
            }

            // Normal source file edits are permitted under safe dev profile
            return true;
        }

        return false;
    }

    private static string FindAffirmativeOption(AcpPermissionRequest request)
    {
        foreach (var opt in request.Options)
        {
            if (opt.Kind != null && (opt.Kind.Contains("allow") || opt.Kind.Contains("accept") || opt.Kind.Contains("approve") || opt.Kind.Contains("confirm") || opt.Kind.Contains("yes")))
            {
                return opt.OptionId;
            }
            if (opt.OptionId.Equals("allow", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("approve", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("accept", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("allow_once", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("allow_always", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("allow_session", StringComparison.OrdinalIgnoreCase))
            {
                return opt.OptionId;
            }
            if (opt.Name != null && (opt.Name.Contains("Allow", StringComparison.OrdinalIgnoreCase) ||
                opt.Name.Contains("Approve", StringComparison.OrdinalIgnoreCase) ||
                opt.Name.Contains("Yes", StringComparison.OrdinalIgnoreCase) ||
                opt.Name.Contains("Accept", StringComparison.OrdinalIgnoreCase)))
            {
                return opt.OptionId;
            }
        }

        // Exclude deny/reject/cancel options
        foreach (var opt in request.Options)
        {
            if (opt.OptionId.Equals("deny", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("reject", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("cancel", StringComparison.OrdinalIgnoreCase) ||
                (opt.Kind != null && (opt.Kind.Contains("reject") || opt.Kind.Contains("deny") || opt.Kind.Contains("cancel"))))
            {
                continue;
            }
            return opt.OptionId;
        }

        return request.Options.FirstOrDefault()?.OptionId ?? string.Empty;
    }

    private static string FindDenyOption(AcpPermissionRequest request)
    {
        foreach (var opt in request.Options)
        {
            if (opt.Kind != null && (opt.Kind.Contains("deny") || opt.Kind.Contains("reject") || opt.Kind.Contains("cancel")))
            {
                return opt.OptionId;
            }
            if (opt.OptionId.Equals("deny", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("reject", StringComparison.OrdinalIgnoreCase) ||
                opt.OptionId.Equals("no", StringComparison.OrdinalIgnoreCase))
            {
                return opt.OptionId;
            }
        }

        return string.Empty;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _acpProvider.MobilePermissionRequested -= HandleAcpPermissionRequestedAsync;
        foreach (var tcs in _pendingPermissions.Values)
        {
            tcs.TrySetCanceled();
        }
        _pendingPermissions.Clear();
    }
}
