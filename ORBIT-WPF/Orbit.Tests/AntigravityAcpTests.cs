using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Acp;
using Orbit.Services.Ai.Acp.Models;
using Orbit.Services.Ai.Providers;
using Xunit;

namespace Orbit.Tests;

public class AntigravityAcpTests
{
    [Fact]
    public void AcpProcessManager_LocateAgyExecutable_FindsBinaryIfInstalled()
    {
        string? path = AcpProcessManager.LocateAgyExecutable();
        if (path != null)
        {
            Assert.True(File.Exists(path), $"Path resolved ({path}) should exist.");
            Assert.EndsWith("agy.exe", path, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task AcpJsonRpcClient_MatchesRequestAndResponse()
    {
        var (client, serverWriter, serverReader) = CreateSimulatedClientAndServer();

        using (client)
        using (serverWriter)
        using (serverReader)
        {
            var serverTask = Task.Run(async () =>
            {
                string? requestLine = await serverReader.ReadLineAsync();
                Assert.NotNull(requestLine);

                using var doc = JsonDocument.Parse(requestLine!);
                long id = doc.RootElement.GetProperty("id").GetInt64();
                string method = doc.RootElement.GetProperty("method").GetString()!;

                Assert.Equal("initialize", method);

                string response = $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"protocolVersion\":1,\"agentCapabilities\":{{\"streaming\":true}}}}}}";
                await serverWriter.WriteLineAsync(response);
                await serverWriter.FlushAsync();
            });

            var resp = await client.SendRequestAsync("initialize", new { protocolVersion = 1 });
            await serverTask;

            Assert.True(resp.IsSuccess);
            Assert.NotNull(resp.Result);
            Assert.Equal(1, resp.Result.Value.GetProperty("protocolVersion").GetInt32());
        }
    }

    [Fact]
    public async Task AcpJsonRpcClient_DispatchesNotifications()
    {
        var (client, serverWriter, serverReader) = CreateSimulatedClientAndServer();

        var tcs = new TaskCompletionSource<(string method, string chunkText)>();

        client.NotificationReceived += (method, elem) =>
        {
            if (method == "session/update" &&
                elem.TryGetProperty("sessionUpdate", out var su) &&
                su.TryGetProperty("content", out var c) &&
                c.TryGetProperty("text", out var t))
            {
                tcs.TrySetResult((method, t.GetString() ?? ""));
            }
        };

        using (client)
        using (serverWriter)
        using (serverReader)
        {
            string notification = "{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"s123\",\"sessionUpdate\":{\"type\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"Chunk Hello!\"}}}}";
            await serverWriter.WriteLineAsync(notification);
            await serverWriter.FlushAsync();

            var received = await Task.WhenAny(tcs.Task, Task.Delay(2000));
            Assert.Same(tcs.Task, received);

            var (method, text) = await tcs.Task;
            Assert.Equal("session/update", method);
            Assert.Equal("Chunk Hello!", text);
        }
    }

    [Fact]
    public async Task AcpJsonRpcClient_Permission_AllowAndDeny_UserSelectsAllow()
    {
        var (client, serverWriter, serverReader) = CreateSimulatedClientAndServer();

        client.PermissionRequested += req =>
        {
            var allowOption = req.Options.FirstOrDefault(o => o.Kind == "allow_once") ?? req.Options[0];
            return Task.FromResult(allowOption.OptionId);
        };

        using (client)
        using (serverWriter)
        using (serverReader)
        {
            var serverTask = Task.Run(async () =>
            {
                string permReq = "{\"jsonrpc\":\"2.0\",\"id\":99,\"method\":\"session/request_permission\",\"params\":{\"toolCallId\":\"call_abc\",\"toolName\":\"write_file\",\"arguments\":{\"path\":\"test.txt\"},\"options\":[{\"optionId\":\"opt_dyn_123\",\"name\":\"Allow Once\",\"kind\":\"allow_once\"},{\"optionId\":\"opt_dyn_456\",\"name\":\"Deny\",\"kind\":\"deny\"}]}}";
                await serverWriter.WriteLineAsync(permReq);
                await serverWriter.FlushAsync();

                string? clientResp = await serverReader.ReadLineAsync();
                Assert.NotNull(clientResp);

                using var doc = JsonDocument.Parse(clientResp!);
                Assert.Equal(99, doc.RootElement.GetProperty("id").GetInt64());
                var res = doc.RootElement.GetProperty("result");
                var outcome = res.GetProperty("outcome");
                Assert.Equal("selected", outcome.GetProperty("outcome").GetString());
                Assert.Equal("opt_dyn_123", outcome.GetProperty("optionId").GetString());
            });

            await serverTask;
        }
    }

    [Fact]
    public async Task AcpJsonRpcClient_Permission_AllowAndDeny_AutoRejectsUsingExplicitDenyOption()
    {
        var (client, serverWriter, serverReader) = CreateSimulatedClientAndServer();

        // No UI delegate attached: must automatically pick the advertised deny option
        using (client)
        using (serverWriter)
        using (serverReader)
        {
            var serverTask = Task.Run(async () =>
            {
                string permReq = "{\"jsonrpc\":\"2.0\",\"id\":105,\"method\":\"session/request_permission\",\"params\":{\"toolCallId\":\"call_xyz\",\"toolName\":\"run_command\",\"arguments\":{\"command\":\"dir\"},\"options\":[{\"optionId\":\"opt_allow\",\"name\":\"Allow\",\"kind\":\"allow_once\"},{\"optionId\":\"opt_deny_safe\",\"name\":\"Reject\",\"kind\":\"reject_once\"}]}}";
                await serverWriter.WriteLineAsync(permReq);
                await serverWriter.FlushAsync();

                string? clientResp = await serverReader.ReadLineAsync();
                Assert.NotNull(clientResp);

                using var doc = JsonDocument.Parse(clientResp!);
                Assert.Equal(105, doc.RootElement.GetProperty("id").GetInt64());
                var res = doc.RootElement.GetProperty("result");
                var outcome = res.GetProperty("outcome");
                Assert.Equal("selected", outcome.GetProperty("outcome").GetString());
                Assert.Equal("opt_deny_safe", outcome.GetProperty("optionId").GetString());
            });

            await serverTask;
        }
    }

    [Fact]
    public async Task AcpJsonRpcClient_Permission_OnlyAllowOptions_NeverAutoApproves_ReturnsJsonRpcError()
    {
        var (client, serverWriter, serverReader) = CreateSimulatedClientAndServer();

        // No handler attached. Options contain ONLY allow options!
        using (client)
        using (serverWriter)
        using (serverReader)
        {
            var serverTask = Task.Run(async () =>
            {
                string permReq = "{\"jsonrpc\":\"2.0\",\"id\":200,\"method\":\"session/request_permission\",\"params\":{\"toolCallId\":\"call_danger\",\"toolName\":\"format_drive\",\"arguments\":{},\"options\":[{\"optionId\":\"opt_allow_once\",\"name\":\"Allow Once\",\"kind\":\"allow_once\"},{\"optionId\":\"opt_allow_always\",\"name\":\"Always Allow\",\"kind\":\"allow_always\"}]}}";
                await serverWriter.WriteLineAsync(permReq);
                await serverWriter.FlushAsync();

                string? clientResp = await serverReader.ReadLineAsync();
                Assert.NotNull(clientResp);

                using var doc = JsonDocument.Parse(clientResp!);
                Assert.Equal(200, doc.RootElement.GetProperty("id").GetInt64());
                // MUST contain error block and NO result block
                Assert.False(doc.RootElement.TryGetProperty("result", out _), "Must NEVER return result for auto-approval!");
                Assert.True(doc.RootElement.TryGetProperty("error", out var errProp), "Must return error response when no deny option exists.");
                Assert.Equal(-32001, errProp.GetProperty("code").GetInt32());
            });

            await serverTask;
        }
    }

    [Fact]
    public async Task AcpJsonRpcClient_Permission_UnknownOptionKinds_ReturnsJsonRpcError()
    {
        var (client, serverWriter, serverReader) = CreateSimulatedClientAndServer();

        using (client)
        using (serverWriter)
        using (serverReader)
        {
            var serverTask = Task.Run(async () =>
            {
                string permReq = "{\"jsonrpc\":\"2.0\",\"id\":201,\"method\":\"session/request_permission\",\"params\":{\"toolCallId\":\"call_mystery\",\"toolName\":\"custom_tool\",\"arguments\":{},\"options\":[{\"optionId\":\"opt_unknown_1\",\"name\":\"Unknown 1\",\"kind\":\"custom_action\"},{\"optionId\":\"opt_unknown_2\",\"name\":\"Unknown 2\",\"kind\":\"noop\"}]}}";
                await serverWriter.WriteLineAsync(permReq);
                await serverWriter.FlushAsync();

                string? clientResp = await serverReader.ReadLineAsync();
                Assert.NotNull(clientResp);

                using var doc = JsonDocument.Parse(clientResp!);
                Assert.Equal(201, doc.RootElement.GetProperty("id").GetInt64());
                Assert.False(doc.RootElement.TryGetProperty("result", out _));
                Assert.True(doc.RootElement.TryGetProperty("error", out var errProp));
                Assert.Equal(-32001, errProp.GetProperty("code").GetInt32());
            });

            await serverTask;
        }
    }

    [Fact]
    public async Task AcpJsonRpcClient_Permission_EmptyOptionArray_ReturnsJsonRpcError()
    {
        var (client, serverWriter, serverReader) = CreateSimulatedClientAndServer();

        using (client)
        using (serverWriter)
        using (serverReader)
        {
            var serverTask = Task.Run(async () =>
            {
                string permReq = "{\"jsonrpc\":\"2.0\",\"id\":202,\"method\":\"session/request_permission\",\"params\":{\"toolCallId\":\"call_empty\",\"toolName\":\"empty_tool\",\"arguments\":{},\"options\":[]}}";
                await serverWriter.WriteLineAsync(permReq);
                await serverWriter.FlushAsync();

                string? clientResp = await serverReader.ReadLineAsync();
                Assert.NotNull(clientResp);

                using var doc = JsonDocument.Parse(clientResp!);
                Assert.Equal(202, doc.RootElement.GetProperty("id").GetInt64());
                Assert.False(doc.RootElement.TryGetProperty("result", out _));
                Assert.True(doc.RootElement.TryGetProperty("error", out var errProp));
                Assert.Equal(-32001, errProp.GetProperty("code").GetInt32());
            });

            await serverTask;
        }
    }

    [Fact]
    public async Task AcpJsonRpcClient_Permission_MalformedRequest_ReturnsInvalidParamsError()
    {
        var (client, serverWriter, serverReader) = CreateSimulatedClientAndServer();

        using (client)
        using (serverWriter)
        using (serverReader)
        {
            var serverTask = Task.Run(async () =>
            {
                // params is a string instead of an object
                string permReq = "{\"jsonrpc\":\"2.0\",\"id\":203,\"method\":\"session/request_permission\",\"params\":\"not_an_object\"}";
                await serverWriter.WriteLineAsync(permReq);
                await serverWriter.FlushAsync();

                string? clientResp = await serverReader.ReadLineAsync();
                Assert.NotNull(clientResp);

                using var doc = JsonDocument.Parse(clientResp!);
                Assert.Equal(203, doc.RootElement.GetProperty("id").GetInt64());
                Assert.True(doc.RootElement.TryGetProperty("error", out var errProp));
                Assert.Equal(-32602, errProp.GetProperty("code").GetInt32());
            });

            await serverTask;
        }
    }

    [Fact]
    public async Task AcpJsonRpcClient_PreservesStringRequestId()
    {
        var (client, serverWriter, serverReader) = CreateSimulatedClientAndServer();

        using (client)
        using (serverWriter)
        using (serverReader)
        {
            var serverTask = Task.Run(async () =>
            {
                // Server sends id as string "req-str-99"
                string permReq = "{\"jsonrpc\":\"2.0\",\"id\":\"req-str-99\",\"method\":\"session/request_permission\",\"params\":{\"toolCallId\":\"c1\",\"toolName\":\"cmd\",\"options\":[{\"optionId\":\"opt_deny\",\"name\":\"Deny\",\"kind\":\"deny\"}]}}";
                await serverWriter.WriteLineAsync(permReq);
                await serverWriter.FlushAsync();

                string? clientResp = await serverReader.ReadLineAsync();
                Assert.NotNull(clientResp);

                using var doc = JsonDocument.Parse(clientResp!);
                Assert.Equal("req-str-99", doc.RootElement.GetProperty("id").GetString());
                var res = doc.RootElement.GetProperty("result");
                Assert.Equal("opt_deny", res.GetProperty("outcome").GetProperty("optionId").GetString());
            });

            await serverTask;
        }
    }

    [Fact]
    public void AntigravityAcpBackendProvider_Info_IsProperlyConfigured()
    {
        using var procMgr = new AcpProcessManager();
        using var provider = new AntigravityAcpBackendProvider(procMgr);

        Assert.Equal("antigravity-acp", provider.Info.BackendId);
        Assert.Equal("Google Antigravity", provider.Info.DisplayName);
        Assert.False(string.IsNullOrWhiteSpace(provider.Info.Description));
    }

    [Fact]
    public async Task Live_AntigravityAcp_EndToEnd_StreamingAndSession()
    {
        string? cliPath = AcpProcessManager.LocateAgyExecutable();
        if (string.IsNullOrEmpty(cliPath) || !File.Exists(cliPath))
        {
            return;
        }

        using var procMgr = new AcpProcessManager();
        using var provider = new AntigravityAcpBackendProvider(procMgr);

        var status = await provider.CheckHealthAsync();
        Assert.True(status.IsAvailable, $"ACP backend should be available. Details: {status.Message}");

        var messages = new List<AiChatMessage>
        {
            new("user", "Reply with exactly the word PONG and nothing else.")
        };

        var chunks = new List<AiResponseChunk>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (var chunk in provider.StreamChatAsync(messages, cts.Token))
        {
            chunks.Add(chunk);
        }

        Assert.NotEmpty(chunks);
        string fullText = string.Join("", chunks.Where(c => c.Kind == AiChunkKind.Text).Select(c => c.Content));
        Assert.Contains("PONG", fullText, StringComparison.OrdinalIgnoreCase);

        provider.Dispose();
        Assert.False(procMgr.IsRunning, "ACP process should be terminated after provider disposal.");
    }

    [Fact]
    public async Task Live_AntigravityAcp_MultiSession_Isolation_And_Cancellation()
    {
        string? cliPath = AcpProcessManager.LocateAgyExecutable();
        if (string.IsNullOrEmpty(cliPath) || !File.Exists(cliPath))
        {
            return;
        }

        using var procMgr = new AcpProcessManager();
        using var provider = new AntigravityAcpBackendProvider(procMgr);

        await provider.InitializeAsync();
        Assert.True(procMgr.IsRunning, "ACP process should be running.");

        // 1. Create two distinct ACP sessions
        string session1 = await provider.CreateSessionAsync();
        string session2 = await provider.CreateSessionAsync();
        Assert.NotEqual(session1, session2);

        // 2. Submit prompt to Session 2 and verify streaming
        var s2Messages = new List<AiChatMessage> { new("user", "Say 777") };
        var s2Chunks = new List<AiResponseChunk>();
        using var s2Cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (var chunk in provider.StreamChatAsync(s2Messages, s2Cts.Token))
        {
            s2Chunks.Add(chunk);
        }

        Assert.NotEmpty(s2Chunks);
        string s2Text = string.Join("", s2Chunks.Where(c => c.Kind == AiChunkKind.Text).Select(c => c.Content));
        Assert.Contains("777", s2Text);

        // 3. Cancel session 1 specifically -> Process MUST stay running!
        provider.CancelSession(session1);
        Assert.True(procMgr.IsRunning, "ACP process must remain running when one session is cancelled.");

        // 4. Close session 1 -> Process MUST stay running and session 2 remains functional
        await provider.CloseSessionAsync(session1);
        Assert.True(procMgr.IsRunning, "ACP process must remain running when session 1 is closed.");

        // 5. Submit another prompt to verify provider continues operating
        var s3Messages = new List<AiChatMessage> { new("user", "Say 888") };
        var s3Chunks = new List<AiResponseChunk>();
        using var s3Cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (var chunk in provider.StreamChatAsync(s3Messages, s3Cts.Token))
        {
            s3Chunks.Add(chunk);
        }

        Assert.NotEmpty(s3Chunks);
        string s3Text = string.Join("", s3Chunks.Where(c => c.Kind == AiChunkKind.Text).Select(c => c.Content));
        Assert.Contains("888", s3Text);

        // 6. Clean application shutdown -> process terminates
        provider.Dispose();
        Assert.False(procMgr.IsRunning, "ACP process must terminate cleanly on disposal.");
    }

    [Fact]
    public async Task Live_AntigravityAcp_PermissionRequest_CapturedAndRejected()
    {
        string? cliPath = AcpProcessManager.LocateAgyExecutable();
        if (string.IsNullOrEmpty(cliPath) || !File.Exists(cliPath))
        {
            return;
        }

        using var procMgr = new AcpProcessManager();
        using var provider = new AntigravityAcpBackendProvider(procMgr);

        await provider.InitializeAsync();

        bool permissionCaptured = false;
        string? capturedToolName = null;
        string? capturedDenyOptionId = null;

        provider.PermissionRequested += req =>
        {
            permissionCaptured = true;
            capturedToolName = req.ToolName;

            // Verify advertised options exist
            Assert.NotEmpty(req.Options);

            // Find explicit rejection option
            var denyOpt = req.Options.FirstOrDefault(o =>
                o.OptionId.Equals("deny", StringComparison.OrdinalIgnoreCase) ||
                (o.Kind != null && o.Kind.Contains("reject")));

            Assert.NotNull(denyOpt);
            capturedDenyOptionId = denyOpt!.OptionId;

            // Reject safely using the exact advertised optionId
            return Task.FromResult(denyOpt.OptionId);
        };

        // Harmless read-only command that triggers permission request under default ACP mode
        var messages = new List<AiChatMessage>
        {
            new("user", "Run whoami command and tell me the output.")
        };

        var chunks = new List<AiResponseChunk>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (var chunk in provider.StreamChatAsync(messages, cts.Token))
        {
            chunks.Add(chunk);
        }

        // Verify that permission request was captured and handled
        Assert.True(permissionCaptured, "PermissionRequested event should have been captured from live agy CLI.");
        Assert.Equal("run_command", capturedToolName);
        Assert.Equal("deny", capturedDenyOptionId);

        provider.Dispose();
    }

    private static (AcpJsonRpcClient client, StreamWriter serverWriter, StreamReader serverReader) CreateSimulatedClientAndServer()
    {
        var serverToClientOut = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
        var serverToClientIn = new AnonymousPipeClientStream(PipeDirection.In, serverToClientOut.ClientSafePipeHandle);

        var clientToServerIn = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        var clientToServerOut = new AnonymousPipeClientStream(PipeDirection.Out, clientToServerIn.ClientSafePipeHandle);

        var clientWriter = new StreamWriter(clientToServerOut, Encoding.UTF8) { AutoFlush = true };
        var clientReader = new StreamReader(serverToClientIn, Encoding.UTF8);
        var client = new AcpJsonRpcClient(clientWriter, clientReader);

        var serverWriter = new StreamWriter(serverToClientOut, Encoding.UTF8) { AutoFlush = true };
        var serverReader = new StreamReader(clientToServerIn, Encoding.UTF8);

        return (client, serverWriter, serverReader);
    }
}
