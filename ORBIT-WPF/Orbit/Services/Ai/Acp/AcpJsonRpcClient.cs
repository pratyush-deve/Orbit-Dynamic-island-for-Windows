using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Services.Ai.Acp.Models;

namespace Orbit.Services.Ai.Acp;

/// <summary>
/// Implements bidirectional JSON-RPC 2.0 communication over standard I/O for the Agent Client Protocol (ACP).
/// Matches request IDs to pending TaskCompletionSources, processes server-originated notifications,
/// and delegates server-initiated permission requests.
/// </summary>
public sealed class AcpJsonRpcClient : IDisposable
{
    private const string LogCategory = "ACP_JSONRPC";

    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonRpcResponse>> _pendingRequests = new();
    private readonly CancellationTokenSource _cts = new();

    private long _nextId = 1;
    private bool _disposed;

    public event Action<string, JsonElement>? NotificationReceived;
    public event Func<AcpPermissionRequest, Task<string>>? PermissionRequested;
    public event Action<Exception>? TransportError;

    public AcpJsonRpcClient(StreamWriter writer, StreamReader reader)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));

        _ = Task.Run(ListenLoopAsync);
    }

    /// <summary>
    /// Sends a JSON-RPC request and awaits the response matching the request ID.
    /// </summary>
    public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AcpJsonRpcClient));

        long id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[id] = tcs;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pendingRequests.TryRemove(id, out var pending))
            {
                pending.TrySetCanceled(cancellationToken);
            }
        });

        var request = JsonRpcRequest.Create(id, method, @params);
        string json = JsonSerializer.Serialize(request, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(json).ConfigureAwait(false);
            await _writer.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a JSON-RPC notification (one-way, no ID).
    /// </summary>
    public async Task SendNotificationAsync(string method, object? @params = null, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AcpJsonRpcClient));

        var notification = JsonRpcNotification.Create(method, @params);
        string json = JsonSerializer.Serialize(notification, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(json).ConfigureAwait(false);
            await _writer.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ListenLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested && !_disposed)
            {
                string? line = await _reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line == null) break; // EOF
                if (string.IsNullOrWhiteSpace(line)) continue;

                ProcessIncomingLine(line);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Error in JSON-RPC reader loop: {ex.Message}", ex);
            TransportError?.Invoke(ex);
        }
        finally
        {
            // Cancel any pending requests on disconnect
            foreach (var kvp in _pendingRequests)
            {
                kvp.Value.TrySetException(new IOException("ACP transport closed."));
            }
            _pendingRequests.Clear();
        }
    }

    private void ProcessIncomingLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            // 1. Response to our pending request (has "id" and "result" or "error")
            if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
            {
                long id = idProp.GetInt64();
                if (_pendingRequests.TryRemove(id, out var tcs))
                {
                    JsonElement? result = root.TryGetProperty("result", out var r) ? r.Clone() : null;
                    JsonRpcError? error = null;
                    if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                    {
                        int code = errProp.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
                        string msg = errProp.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                        JsonElement? data = errProp.TryGetProperty("data", out var d) ? d.Clone() : null;
                        error = new JsonRpcError(code, msg, data);
                    }

                    tcs.TrySetResult(new JsonRpcResponse("2.0", id, result, error));
                    return;
                }
            }

            // 2. Server-initiated request (has "method" and "id") -> e.g. session/request_permission
            if (root.TryGetProperty("method", out var methodProp) && root.TryGetProperty("id", out var srvIdProp))
            {
                string method = methodProp.GetString() ?? "";
                object srvId = srvIdProp.ValueKind == JsonValueKind.String
                    ? (object)(srvIdProp.GetString() ?? "")
                    : srvIdProp.GetInt64();
                JsonElement @params = root.TryGetProperty("params", out var p) ? p.Clone() : default;

                _ = Task.Run(() => HandleServerRequestAsync(srvId, method, @params));
                return;
            }

            // 3. Notification from server (has "method", no "id") -> e.g. session/update
            if (root.TryGetProperty("method", out var notifMethodProp))
            {
                string method = notifMethodProp.GetString() ?? "";
                JsonElement @params = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                NotificationReceived?.Invoke(method, @params);
                return;
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to parse incoming line: '{line}'. Error: {ex.Message}");
        }
    }

    private async Task HandleServerRequestAsync(object id, string method, JsonElement @params)
    {
        if (method.Equals("session/request_permission", StringComparison.OrdinalIgnoreCase))
        {
            await HandlePermissionRequestAsync(id, @params).ConfigureAwait(false);
            return;
        }

        // Unknown server method: return method not found error (-32601)
        await SendErrorResponseAsync(id, -32601, $"Method '{method}' not implemented.").ConfigureAwait(false);
    }

    private async Task HandlePermissionRequestAsync(object id, JsonElement @params)
    {
        try
        {
            if (@params.ValueKind != JsonValueKind.Object)
            {
                await SendErrorResponseAsync(id, -32602, "Invalid params: expected object for permission request.").ConfigureAwait(false);
                return;
            }

            string sessionId = @params.TryGetProperty("sessionId", out var sId) ? sId.GetString() ?? "" : "";
            string toolCallId = @params.TryGetProperty("toolCallId", out var tcId) ? tcId.GetString() ?? "" : "";
            string toolName = @params.TryGetProperty("toolName", out var tn) ? tn.GetString() ?? "" : "";
            string desc = @params.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
            JsonElement args = @params.TryGetProperty("arguments", out var a) ? a.Clone() : default;

            // In actual ACP implementations, tool details may be nested inside "toolCall"
            if (@params.TryGetProperty("toolCall", out var tcObj) && tcObj.ValueKind == JsonValueKind.Object)
            {
                if (string.IsNullOrEmpty(toolCallId) && tcObj.TryGetProperty("toolCallId", out var tcSubId))
                    toolCallId = tcSubId.GetString() ?? "";
                if (string.IsNullOrEmpty(toolName) && tcObj.TryGetProperty("name", out var tcName))
                    toolName = tcName.GetString() ?? "";
                if (args.ValueKind == JsonValueKind.Undefined && tcObj.TryGetProperty("args", out var tcArgs))
                    args = tcArgs.Clone();
            }

            var optionsList = new System.Collections.Generic.List<AcpPermissionOption>();
            if (@params.TryGetProperty("options", out var optArr) && optArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var optElem in optArr.EnumerateArray())
                {
                    if (optElem.ValueKind != JsonValueKind.Object) continue;
                    string optionId = optElem.TryGetProperty("optionId", out var oId) ? oId.GetString() ?? "" : "";
                    string name = optElem.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    string? kind = optElem.TryGetProperty("kind", out var k) ? k.GetString() : null;
                    if (!string.IsNullOrEmpty(optionId))
                    {
                        optionsList.Add(new AcpPermissionOption(optionId, name, kind));
                    }
                }
            }

            static bool IsExplicitRejectionOption(AcpPermissionOption o)
            {
                if (!string.IsNullOrEmpty(o.Kind))
                {
                    string k = o.Kind.ToLowerInvariant();
                    if (k is "deny" or "reject" or "cancel" or "disallow" || k.Contains("deny") || k.Contains("reject") || k.Contains("cancel"))
                        return true;
                }
                if (!string.IsNullOrEmpty(o.OptionId))
                {
                    string id = o.OptionId.ToLowerInvariant();
                    if (id is "deny" or "reject" or "cancel" or "disallow" || id.Contains("deny") || id.Contains("reject") || id.Contains("cancel"))
                        return true;
                }
                if (!string.IsNullOrEmpty(o.Name))
                {
                    string name = o.Name.ToLowerInvariant();
                    if (name.Contains("deny") || name.Contains("reject") || name.Contains("cancel") || name.Contains("disallow"))
                        return true;
                }
                return false;
            }

            var request = new AcpPermissionRequest(id, sessionId, toolCallId, toolName, args, desc, optionsList);

            string? chosenOptionId = null;
            if (PermissionRequested != null)
            {
                try
                {
                    chosenOptionId = await PermissionRequested.Invoke(request).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OrbitLogger.Warn(LogCategory, $"UI permission delegate threw exception: {ex.Message}");
                    chosenOptionId = null;
                }
            }

            // 1. If an interactive handler explicitly selected an advertised option, use it.
            if (!string.IsNullOrEmpty(chosenOptionId))
            {
                var matchedOption = optionsList.Find(o => o.OptionId.Equals(chosenOptionId, StringComparison.OrdinalIgnoreCase));
                if (matchedOption != null)
                {
                    await SendResultResponseAsync(id, new { outcome = new { outcome = "selected", optionId = matchedOption.OptionId } }).ConfigureAwait(false);
                    return;
                }
                OrbitLogger.Warn(LogCategory, $"Selected optionId '{chosenOptionId}' not found in advertised options. Falling back to safe rejection.");
            }

            // 2. Safe Rejection Fallback: Look for an explicitly advertised rejection/deny option.
            var explicitDenyOption = optionsList.Find(IsExplicitRejectionOption);
            if (explicitDenyOption != null)
            {
                OrbitLogger.Info(LogCategory, $"Auto-rejecting unhandled permission request using advertised rejection option: {explicitDenyOption.OptionId}");
                await SendResultResponseAsync(id, new { outcome = new { outcome = "selected", optionId = explicitDenyOption.OptionId } }).ConfigureAwait(false);
                return;
            }

            // 3. NO safe rejection option exists (e.g. only allow options, unknown option kinds, empty options array).
            // STRICT SAFETY RULE: NEVER automatically choose an approval option!
            // Terminate the permission request with a JSON-RPC error response.
            OrbitLogger.Warn(LogCategory, $"Permission request {id} for '{toolName}' contains no safe rejection option and was not interactively approved. Refusing approval.");
            await SendErrorResponseAsync(id, -32001, $"Permission denied: No safe rejection option was advertised for '{toolName}', and automatic approval is strictly prohibited.").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Error handling permission request: {ex.Message}", ex);
            await SendErrorResponseAsync(id, -32000, $"Internal error during permission handling: {ex.Message}").ConfigureAwait(false);
        }
    }

    private async Task SendResultResponseAsync(object id, object result)
    {
        string json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(json).ConfigureAwait(false);
            await _writer.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task SendErrorResponseAsync(object id, int code, string message)
    {
        string json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } });
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(json).ConfigureAwait(false);
            await _writer.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts.Cancel();
        _cts.Dispose();
        _writeLock.Dispose();

        foreach (var kvp in _pendingRequests)
        {
            kvp.Value.TrySetCanceled();
        }
        _pendingRequests.Clear();
    }
}
