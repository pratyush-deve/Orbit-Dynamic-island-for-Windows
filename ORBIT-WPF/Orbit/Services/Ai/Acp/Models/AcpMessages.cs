using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbit.Services.Ai.Acp.Models;

/// <summary>
/// Generic JSON-RPC 2.0 Request wrapper.
/// </summary>
public record JsonRpcRequest(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] object? Params = null
)
{
    public static JsonRpcRequest Create(long id, string method, object? @params = null) =>
        new("2.0", id, method, @params);
}

/// <summary>
/// Generic JSON-RPC 2.0 Notification wrapper (no ID).
/// </summary>
public record JsonRpcNotification(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] object? Params = null
)
{
    public static JsonRpcNotification Create(string method, object? @params = null) =>
        new("2.0", method, @params);
}

/// <summary>
/// Generic JSON-RPC 2.0 Response wrapper.
/// </summary>
public record JsonRpcResponse(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] long? Id,
    [property: JsonPropertyName("result")] JsonElement? Result,
    [property: JsonPropertyName("error")] JsonRpcError? Error
)
{
    [JsonIgnore]
    public bool IsSuccess => Error == null;
}

public record JsonRpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("data")] JsonElement? Data
);

/// <summary>
/// ACP session/update parameters.
/// </summary>
public record AcpSessionUpdateParams(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("update")] JsonElement Update
);

/// <summary>
/// Extensible model representing an ACP permission request.
/// </summary>
public record AcpPermissionRequest(
    object RequestId,
    string SessionId,
    string ToolCallId,
    string ToolName,
    JsonElement RawArguments,
    string Description,
    IReadOnlyList<AcpPermissionOption> Options
);

public record AcpPermissionOption(
    [property: JsonPropertyName("optionId")] string OptionId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string? Kind = null
);
