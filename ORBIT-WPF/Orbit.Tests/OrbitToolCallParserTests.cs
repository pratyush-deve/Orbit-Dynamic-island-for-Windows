using System.Text;
using Orbit.Services.Ai.Providers;
using Xunit;

namespace Orbit.Tests;

public sealed class OrbitToolCallParserTests
{
    [Fact]
    public void Parse_PlainJsonEnvelope_Succeeds()
    {
        const string json = """
            {"orbit_tool_call":{"request_id":"req-1","name":"get_active_window","arguments":{}}}
            """;

        var result = OrbitToolCallParser.Parse(json);

        Assert.Equal(OrbitToolCallParseStatus.Parsed, result.Status);
        Assert.NotNull(result.Envelope);
        Assert.Equal("req-1", result.Envelope!.RequestId);
        Assert.Equal("get_active_window", result.Envelope.PrimaryToolName);
        Assert.False(result.Envelope.IsBatch);
    }

    [Fact]
    public void Parse_BatchedStepsEnvelope_Succeeds()
    {
        const string json = """
            {
              "type": "orbit_tool_call",
              "request_id": "batch-1",
              "steps": [
                { "action": "launch_app", "arguments": { "app": "notepad" } },
                { "action": "type_text", "arguments": { "text": "Hello from ORBIT." } }
              ]
            }
            """;

        var result = OrbitToolCallParser.Parse(json);

        Assert.Equal(OrbitToolCallParseStatus.Parsed, result.Status);
        Assert.NotNull(result.Envelope);
        Assert.True(result.Envelope!.IsBatch);
        Assert.Equal(2, result.Envelope.Steps.Count);
        Assert.Equal("launch_app", result.Envelope.Steps[0].Action);
        Assert.Equal("type_text", result.Envelope.Steps[1].Action);
    }

    [Fact]
    public void StreamAccumulator_LeadingProseFollowedByJson_StreamsProseAndCapturesToolCall()
    {
        var acc = new OrbitToolCallStreamAccumulator();
        var emitted = new StringBuilder();

        foreach (string s in acc.AppendDelta("Sure, let me open Notepad.\n{\"orbit_tool_call\":{\"name\":\"launch_app\",\"arguments\":{\"app\":\"notepad\"}}}"))
        {
            emitted.Append(s);
        }
        foreach (string s in acc.Complete())
        {
            emitted.Append(s);
        }

        Assert.Equal("Sure, let me open Notepad.\n", emitted.ToString());
        Assert.NotNull(acc.ParsedResult);
        Assert.Equal(OrbitToolCallParseStatus.Parsed, acc.ParsedResult!.Status);
        Assert.Equal("launch_app", acc.ParsedResult.Envelope!.PrimaryToolName);
    }

    [Fact]
    public void StreamAccumulator_FencedJsonWithLeadingWhitespace_CapturesWithoutLeaking()
    {
        var acc = new OrbitToolCallStreamAccumulator();
        var emitted = new StringBuilder();

        string input = "  \n\n```json\n{\"orbit_tool_call\":{\"name\":\"capture_desktop\",\"arguments\":{}}}\n```";
        foreach (string s in acc.AppendDelta(input))
        {
            emitted.Append(s);
        }
        foreach (string s in acc.Complete())
        {
            emitted.Append(s);
        }

        Assert.Equal("  \n\n", emitted.ToString());
        Assert.Equal(OrbitToolCallParseStatus.Parsed, acc.ParsedResult?.Status);
        Assert.Equal("capture_desktop", acc.ParsedResult?.Envelope?.PrimaryToolName);
    }

    [Fact]
    public void StreamAccumulator_JsonSplitAcrossSingleCharChunks_CapturesCleanly()
    {
        var acc = new OrbitToolCallStreamAccumulator();
        var emitted = new StringBuilder();
        string payload = "Checking...\n```json\n{\"orbit_tool_call\":{\"request_id\":\"split-1\",\"steps\":[{\"action\":\"wait\",\"arguments\":{\"ms\":200}}]}}\n```";

        foreach (char c in payload)
        {
            foreach (string s in acc.AppendDelta(c.ToString()))
            {
                emitted.Append(s);
            }
        }
        foreach (string s in acc.Complete())
        {
            emitted.Append(s);
        }

        Assert.Equal("Checking...\n", emitted.ToString());
        Assert.Equal(OrbitToolCallParseStatus.Parsed, acc.ParsedResult?.Status);
        Assert.Equal("split-1", acc.ParsedResult?.Envelope?.RequestId);
        Assert.Equal("wait", acc.ParsedResult?.Envelope?.PrimaryToolName);
    }

    [Fact]
    public void StreamAccumulator_OrdinaryJsonExample_StreamsNormallyWithoutExecuting()
    {
        var acc = new OrbitToolCallStreamAccumulator();
        var emitted = new StringBuilder();
        string prose = "Here is an example config:\n```json\n{\"action\":\"not_orbit\",\"foo\":\"bar\"}\n```\nHope that helps!";

        foreach (string s in acc.AppendDelta(prose))
        {
            emitted.Append(s);
        }
        foreach (string s in acc.Complete())
        {
            emitted.Append(s);
        }

        Assert.Equal(prose, emitted.ToString());
        Assert.Null(acc.ParsedResult);
        Assert.False(acc.HasCapturedToolCall);
    }

    [Fact]
    public void Parse_MalformedJson_ReturnsMalformedJson()
    {
        var result = OrbitToolCallParser.Parse("{\"orbit_tool_call\":{\"name\":\"launch_app\",");
        Assert.Equal(OrbitToolCallParseStatus.MalformedJson, result.Status);
    }

    [Fact]
    public void Parse_MissingRequiredFieldsOrTooManySteps_ReturnsInvalidSchema()
    {
        var emptySteps = OrbitToolCallParser.Parse("{\"orbit_tool_call\":{\"steps\":[]}}");
        Assert.Equal(OrbitToolCallParseStatus.InvalidSchema, emptySteps.Status);

        var twentySteps = OrbitToolCallParser.Parse(
            "{\"orbit_tool_call\":{\"steps\":[" +
            string.Join(",", Enumerable.Repeat("{\"action\":\"wait\"}", 20)) +
            "]}}");
        Assert.Equal(OrbitToolCallParseStatus.Parsed, twentySteps.Status);
        Assert.Equal(20, twentySteps.Envelope!.Steps.Count);

        var twentyOneSteps = OrbitToolCallParser.Parse(
            "{\"orbit_tool_call\":{\"steps\":[" +
            string.Join(",", Enumerable.Repeat("{\"action\":\"wait\"}", 21)) +
            "]}}");
        Assert.Equal(OrbitToolCallParseStatus.InvalidSchema, twentyOneSteps.Status);

        var missingName = OrbitToolCallParser.Parse("{\"orbit_tool_call\":{\"arguments\":{}}}");
        Assert.Equal(OrbitToolCallParseStatus.InvalidSchema, missingName.Status);
    }

    [Fact]
    public void Parse_OversizedPayload_ReturnsOversized()
    {
        string huge = "{\"orbit_tool_call\":{\"name\":\"type_text\",\"arguments\":{\"text\":\"" +
                      new string('a', OrbitToolCallParser.MaxPayloadBytes + 100) + "\"}}}";
        var result = OrbitToolCallParser.Parse(huge);
        Assert.Equal(OrbitToolCallParseStatus.Oversized, result.Status);
    }

    [Fact]
    public void Parse_DuplicateRequestId_IsRejected()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        const string json = "{\"orbit_tool_call\":{\"request_id\":\"dup-1\",\"name\":\"get_active_window\"}}";

        var first = OrbitToolCallParser.Parse(json, seen);
        var second = OrbitToolCallParser.Parse(json, seen);

        Assert.Equal(OrbitToolCallParseStatus.Parsed, first.Status);
        Assert.Equal(OrbitToolCallParseStatus.DuplicateRequestId, second.Status);
    }

    [Fact]
    public void StreamAccumulator_MultipleToolCallsInResponse_CapturesFirstAndDoesNotLeakSecond()
    {
        var acc = new OrbitToolCallStreamAccumulator();
        var emitted = new StringBuilder();
        const string twoCalls =
            "{\"orbit_tool_call\":{\"request_id\":\"c1\",\"name\":\"get_active_window\"}}" +
            "\n{\"orbit_tool_call\":{\"request_id\":\"c2\",\"name\":\"capture_desktop\"}}";

        foreach (string s in acc.AppendDelta(twoCalls))
        {
            emitted.Append(s);
        }
        foreach (string s in acc.Complete())
        {
            emitted.Append(s);
        }

        Assert.Equal(string.Empty, emitted.ToString());
        Assert.Equal(OrbitToolCallParseStatus.Parsed, acc.ParsedResult?.Status);
        Assert.Equal("c1", acc.ParsedResult?.Envelope?.RequestId);
    }

    [Fact]
    public void StreamAccumulator_PartialToolCallFollowedByError_DoesNotLeakOrExecute()
    {
        var acc = new OrbitToolCallStreamAccumulator();
        var emitted = new StringBuilder();

        foreach (string s in acc.AppendDelta("Working...\n{\"orbit_tool_call\":{\"name\":\"launch_app\""))
        {
            emitted.Append(s);
        }
        foreach (string s in acc.Complete(streamErrored: true))
        {
            emitted.Append(s);
        }

        Assert.Equal("Working...\n", emitted.ToString());
        Assert.Equal(OrbitToolCallParseStatus.MalformedJson, acc.ParsedResult?.Status);
    }

    [Fact]
    public void StreamAccumulator_NormalProse_StreamsIncrementallyBeforeComplete()
    {
        var acc = new OrbitToolCallStreamAccumulator();
        var first = acc.AppendDelta("Hello ");
        var second = acc.AppendDelta("world!");

        Assert.Equal(new[] { "Hello " }, first);
        Assert.Equal(new[] { "world!" }, second);
        Assert.Empty(acc.Complete());
    }
}
