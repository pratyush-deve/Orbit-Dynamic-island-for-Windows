using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.DesktopAwareness;

public sealed record DesktopAwarenessToolParam(
    string Type,
    string Description,
    bool Required = false);

public sealed record DesktopAwarenessToolDefinition(
    string Name,
    string Description,
    IReadOnlyDictionary<string, DesktopAwarenessToolParam> Parameters);

public sealed record DesktopAwarenessToolResult(
    string ToolName,
    bool Success,
    object? Data = null,
    [property: JsonIgnore] DesktopScreenshot? Screenshot = null,
    string? ErrorMessage = null,
    bool IsTruncated = false);

public interface IDesktopAwarenessToolProvider
{
    IReadOnlyList<DesktopAwarenessToolDefinition> GetToolDefinitions();
    bool IsAllowedTool(string toolName);
    Task<DesktopAwarenessToolResult> InvokeAsync(
        string toolName,
        JsonElement? arguments = null,
        CancellationToken cancellationToken = default);
    string BuildSystemPromptInstruction();
}
