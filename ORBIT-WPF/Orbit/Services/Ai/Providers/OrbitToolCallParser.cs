using System.Text;
using System.Text.Json;

namespace Orbit.Services.Ai.Providers;

public sealed record OrbitToolCallStep(
    string Action,
    JsonElement? Arguments);

public sealed record OrbitToolCallEnvelope(
    string? RequestId,
    IReadOnlyList<OrbitToolCallStep> Steps,
    bool IsBatch)
{
    public string PrimaryToolName => Steps.Count > 0 ? Steps[0].Action : string.Empty;
    public JsonElement? PrimaryArguments => Steps.Count > 0 ? Steps[0].Arguments : null;
}

public enum OrbitToolCallParseStatus
{
    None,
    Parsed,
    InvalidSchema,
    MalformedJson,
    Oversized,
    DuplicateRequestId
}

public sealed record OrbitToolCallParseResult(
    OrbitToolCallParseStatus Status,
    OrbitToolCallEnvelope? Envelope = null,
    string? ErrorMessage = null);

/// <summary>
/// Extracts and validates structured <c>orbit_tool_call</c> envelopes from streamed or complete
/// Antigravity ACP responses without leaking raw tool-call JSON to the user.
/// </summary>
public static class OrbitToolCallParser
{
    public const int MaxPayloadBytes = 128 * 1024;
    public const int MaxStepsPerBatch = 50;

    public static OrbitToolCallParseResult Parse(
        string rawText,
        ISet<string>? seenRequestIds = null,
        int maxPayloadBytes = MaxPayloadBytes)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new OrbitToolCallParseResult(OrbitToolCallParseStatus.None);
        }

        if (Encoding.UTF8.GetByteCount(rawText) > maxPayloadBytes)
        {
            return new OrbitToolCallParseResult(
                OrbitToolCallParseStatus.Oversized,
                ErrorMessage: $"Tool call payload exceeds maximum allowed size ({maxPayloadBytes} bytes).");
        }

        string? candidateJson = ExtractCandidateJson(rawText);
        if (candidateJson == null)
        {
            return new OrbitToolCallParseResult(OrbitToolCallParseStatus.None);
        }

        if (Encoding.UTF8.GetByteCount(candidateJson) > maxPayloadBytes)
        {
            return new OrbitToolCallParseResult(
                OrbitToolCallParseStatus.Oversized,
                ErrorMessage: $"Tool call JSON exceeds maximum allowed size ({maxPayloadBytes} bytes).");
        }

        try
        {
            using var doc = JsonDocument.Parse(candidateJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new OrbitToolCallParseResult(OrbitToolCallParseStatus.None);
            }

            var root = doc.RootElement;
            JsonElement payloadObj = default;
            bool isOrbitEnvelope = false;

            if (root.TryGetProperty("orbit_tool_call", out var callObj) &&
                callObj.ValueKind == JsonValueKind.Object)
            {
                payloadObj = callObj;
                isOrbitEnvelope = true;
            }
            else if (root.TryGetProperty("type", out var typeProp) &&
                     typeProp.ValueKind == JsonValueKind.String &&
                     string.Equals(typeProp.GetString(), "orbit_tool_call", StringComparison.OrdinalIgnoreCase))
            {
                payloadObj = root;
                isOrbitEnvelope = true;
            }

            if (!isOrbitEnvelope)
            {
                return new OrbitToolCallParseResult(OrbitToolCallParseStatus.None);
            }

            string? requestId = null;
            if (payloadObj.TryGetProperty("request_id", out var reqIdProp) &&
                reqIdProp.ValueKind == JsonValueKind.String)
            {
                requestId = reqIdProp.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(requestId)) requestId = null;
            }

            if (requestId != null && seenRequestIds != null && !seenRequestIds.Add(requestId))
            {
                return new OrbitToolCallParseResult(
                    OrbitToolCallParseStatus.DuplicateRequestId,
                    ErrorMessage: $"Duplicate orbit_tool_call request_id '{requestId}' ignored.");
            }

            var steps = new List<OrbitToolCallStep>();
            bool isBatch = false;

            if (payloadObj.TryGetProperty("steps", out var stepsProp))
            {
                if (stepsProp.ValueKind != JsonValueKind.Array)
                {
                    return new OrbitToolCallParseResult(
                        OrbitToolCallParseStatus.InvalidSchema,
                        ErrorMessage: "'steps' must be an array.");
                }

                isBatch = true;
                int count = stepsProp.GetArrayLength();
                if (count == 0 || count > MaxStepsPerBatch)
                {
                    return new OrbitToolCallParseResult(
                        OrbitToolCallParseStatus.InvalidSchema,
                        ErrorMessage: $"'steps' must contain between 1 and {MaxStepsPerBatch} actions (got {count}).");
                }

                foreach (var stepEl in stepsProp.EnumerateArray())
                {
                    if (stepEl.ValueKind != JsonValueKind.Object)
                    {
                        return new OrbitToolCallParseResult(
                            OrbitToolCallParseStatus.InvalidSchema,
                            ErrorMessage: "Each step must be a JSON object.");
                    }

                    string? action = null;
                    if (stepEl.TryGetProperty("action", out var actionProp) && actionProp.ValueKind == JsonValueKind.String)
                    {
                        action = actionProp.GetString()?.Trim();
                    }
                    else if (stepEl.TryGetProperty("name", out var stepNameProp) && stepNameProp.ValueKind == JsonValueKind.String)
                    {
                        action = stepNameProp.GetString()?.Trim();
                    }

                    if (string.IsNullOrWhiteSpace(action))
                    {
                        return new OrbitToolCallParseResult(
                            OrbitToolCallParseStatus.InvalidSchema,
                            ErrorMessage: "Each step must specify a non-empty 'action' string.");
                    }

                    JsonElement? args = null;
                    if (stepEl.TryGetProperty("arguments", out var argsProp))
                    {
                        if (argsProp.ValueKind != JsonValueKind.Object && argsProp.ValueKind != JsonValueKind.Null)
                        {
                            return new OrbitToolCallParseResult(
                                OrbitToolCallParseStatus.InvalidSchema,
                                ErrorMessage: "Step 'arguments' must be an object.");
                        }

                        if (argsProp.ValueKind == JsonValueKind.Object)
                        {
                            args = argsProp.Clone();
                        }
                    }

                    steps.Add(new OrbitToolCallStep(action, args));
                }
            }
            else if (payloadObj.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
            {
                string toolName = nameProp.GetString()?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(toolName))
                {
                    return new OrbitToolCallParseResult(
                        OrbitToolCallParseStatus.InvalidSchema,
                        ErrorMessage: "'name' must be a non-empty string.");
                }

                JsonElement? args = null;
                if (payloadObj.TryGetProperty("arguments", out var argsProp))
                {
                    if (argsProp.ValueKind != JsonValueKind.Object && argsProp.ValueKind != JsonValueKind.Null)
                    {
                        return new OrbitToolCallParseResult(
                            OrbitToolCallParseStatus.InvalidSchema,
                            ErrorMessage: "'arguments' must be an object.");
                    }

                    if (argsProp.ValueKind == JsonValueKind.Object)
                    {
                        args = argsProp.Clone();
                    }
                }

                steps.Add(new OrbitToolCallStep(toolName, args));
            }
            else
            {
                return new OrbitToolCallParseResult(
                    OrbitToolCallParseStatus.InvalidSchema,
                    ErrorMessage: "orbit_tool_call must specify either 'steps' or 'name'.");
            }

            return new OrbitToolCallParseResult(
                OrbitToolCallParseStatus.Parsed,
                new OrbitToolCallEnvelope(requestId, steps, isBatch));
        }
        catch (JsonException ex)
        {
            // Only report MalformedJson if the candidate actually looks like an orbit_tool_call
            if (candidateJson.Contains("orbit_tool_call", StringComparison.Ordinal))
            {
                return new OrbitToolCallParseResult(
                    OrbitToolCallParseStatus.MalformedJson,
                    ErrorMessage: $"Malformed orbit_tool_call JSON: {ex.Message}");
            }

            return new OrbitToolCallParseResult(OrbitToolCallParseStatus.None);
        }
    }

    internal static string? ExtractCandidateJson(string text)
    {
        // Scan for balanced JSON objects; return the first object that contains "orbit_tool_call"
        // (or the first balanced JSON object if we're checking a fenced/isolated block).
        int i = 0;
        string? firstJson = null;

        while (i < text.Length)
        {
            int start = text.IndexOf('{', i);
            if (start < 0) break;

            int end = FindMatchingBrace(text, start);
            if (end < 0)
            {
                // Incomplete JSON object starting at 'start'
                string tail = text.Substring(start);
                if (tail.Contains("orbit_tool_call", StringComparison.Ordinal))
                {
                    return tail; // Let JsonDocument.Parse flag MalformedJson cleanly
                }
                break;
            }

            string slice = text.Substring(start, end - start + 1);
            firstJson ??= slice;

            if (slice.Contains("orbit_tool_call", StringComparison.Ordinal))
            {
                return slice;
            }

            i = end + 1;
        }

        return firstJson;
    }

    internal static int FindMatchingBrace(string text, int openIndex)
    {
        int depth = 0;
        bool inString = false;
        bool escaped = false;

        for (int i = openIndex; i < text.Length; i++)
        {
            char c = text[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }
}

/// <summary>
/// Stateful streaming accumulator that emits safe prose immediately while holding potential
/// fenced or unfenced <c>orbit_tool_call</c> JSON blocks until verified.
/// </summary>
public sealed class OrbitToolCallStreamAccumulator
{
    private readonly StringBuilder _buffer = new();
    private readonly ISet<string>? _seenRequestIds;
    private readonly int _maxBufferBytes;
    private bool _capturedToolCall;

    public OrbitToolCallStreamAccumulator(
        ISet<string>? seenRequestIds = null,
        int maxBufferBytes = OrbitToolCallParser.MaxPayloadBytes)
    {
        _seenRequestIds = seenRequestIds;
        _maxBufferBytes = maxBufferBytes;
    }

    public OrbitToolCallParseResult? ParsedResult { get; private set; }
    public bool HasCapturedToolCall => _capturedToolCall;

    /// <summary>
    /// Appends a streamed text delta and returns any safe-to-display prose chunks.
    /// </summary>
    public IReadOnlyList<string> AppendDelta(string delta)
    {
        var output = new List<string>();
        if (string.IsNullOrEmpty(delta) || _capturedToolCall)
        {
            return output;
        }

        _buffer.Append(delta);

        while (_buffer.Length > 0 && !_capturedToolCall)
        {
            string current = _buffer.ToString();

            if (Encoding.UTF8.GetByteCount(current) > _maxBufferBytes)
            {
                // Oversized buffer: if it looks like an orbit_tool_call, stop and flag Oversized;
                // otherwise flush as normal prose.
                if (current.Contains("orbit_tool_call", StringComparison.Ordinal))
                {
                    ParsedResult = new OrbitToolCallParseResult(
                        OrbitToolCallParseStatus.Oversized,
                        ErrorMessage: $"Streamed tool call exceeded {_maxBufferBytes} bytes.");
                    _capturedToolCall = true;
                    _buffer.Clear();
                    break;
                }

                output.Add(current);
                _buffer.Clear();
                break;
            }

            int fenceIdx = current.IndexOf("```", StringComparison.Ordinal);
            int braceIdx = current.IndexOf('{');

            int markerIdx = (fenceIdx >= 0 && braceIdx >= 0)
                ? Math.Min(fenceIdx, braceIdx)
                : Math.Max(fenceIdx, braceIdx);

            if (markerIdx < 0)
            {
                // Keep a tiny 2-char tail in case "```" is split across chunks ("`" + "``")
                int safeLen = current.EndsWith("``", StringComparison.Ordinal) ? current.Length - 2
                    : current.EndsWith('`') ? current.Length - 1
                    : current.Length;

                if (safeLen > 0)
                {
                    output.Add(current.Substring(0, safeLen));
                    _buffer.Remove(0, safeLen);
                }
                break;
            }

            // Flush any prose strictly before the marker
            if (markerIdx > 0)
            {
                output.Add(current.Substring(0, markerIdx));
                _buffer.Remove(0, markerIdx);
                current = _buffer.ToString();
            }

            // Now buffer starts with either "```" or "{"
            if (current.StartsWith("```", StringComparison.Ordinal))
            {
                int closeFence = current.IndexOf("```", 3, StringComparison.Ordinal);
                if (closeFence < 0)
                {
                    // Wait for closing fence
                    break;
                }

                string block = current.Substring(0, closeFence + 3);
                var result = OrbitToolCallParser.Parse(block, _seenRequestIds, _maxBufferBytes);
                if (result.Status == OrbitToolCallParseStatus.Parsed ||
                    result.Status == OrbitToolCallParseStatus.InvalidSchema ||
                    result.Status == OrbitToolCallParseStatus.MalformedJson ||
                    result.Status == OrbitToolCallParseStatus.DuplicateRequestId)
                {
                    ParsedResult = result;
                    _capturedToolCall = true;
                    _buffer.Remove(0, block.Length);
                    break;
                }

                // Ordinary code block (e.g. JSON example) -> flush to UI and continue
                output.Add(block);
                _buffer.Remove(0, block.Length);
                continue;
            }

            // Starts with '{'
            int matchEnd = OrbitToolCallParser.FindMatchingBrace(current, 0);
            if (matchEnd < 0)
            {
                // Wait for closing brace
                break;
            }

            string jsonSlice = current.Substring(0, matchEnd + 1);
            var jsonResult = OrbitToolCallParser.Parse(jsonSlice, _seenRequestIds, _maxBufferBytes);
            if (jsonResult.Status == OrbitToolCallParseStatus.Parsed ||
                jsonResult.Status == OrbitToolCallParseStatus.InvalidSchema ||
                jsonResult.Status == OrbitToolCallParseStatus.MalformedJson ||
                jsonResult.Status == OrbitToolCallParseStatus.DuplicateRequestId)
            {
                ParsedResult = jsonResult;
                _capturedToolCall = true;
                _buffer.Remove(0, jsonSlice.Length);
                break;
            }

            // Ordinary JSON object -> flush to UI and continue
            output.Add(jsonSlice);
            _buffer.Remove(0, jsonSlice.Length);
        }

        return output;
    }

    /// <summary>
    /// Finalizes the stream at end-of-turn or ACP completion/error.
    /// Returns any remaining safe prose (never leaking incomplete <c>orbit_tool_call</c> JSON).
    /// </summary>
    public IReadOnlyList<string> Complete(bool streamErrored = false)
    {
        var output = new List<string>();
        if (_buffer.Length == 0 || _capturedToolCall)
        {
            _buffer.Clear();
            return output;
        }

        string remaining = _buffer.ToString();
        _buffer.Clear();

        if (remaining.Contains("orbit_tool_call", StringComparison.Ordinal))
        {
            if (streamErrored)
            {
                ParsedResult = new OrbitToolCallParseResult(
                    OrbitToolCallParseStatus.MalformedJson,
                    ErrorMessage: "Incomplete orbit_tool_call received before stream error.");
            }
            else
            {
                ParsedResult = OrbitToolCallParser.Parse(remaining, _seenRequestIds, _maxBufferBytes);
                if (ParsedResult.Status == OrbitToolCallParseStatus.None)
                {
                    ParsedResult = new OrbitToolCallParseResult(
                        OrbitToolCallParseStatus.MalformedJson,
                        ErrorMessage: "Incomplete orbit_tool_call at end of turn.");
                }
            }
            _capturedToolCall = true;
            return output;
        }

        output.Add(remaining);
        return output;
    }
}
