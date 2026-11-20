using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Acp;
using Orbit.Services.Ai.Persistence;
using Orbit.Services.Ai.Providers;
using Orbit.Services.Commands;
using Orbit.Services.FileSystem;
using Orbit.Services.Ai.Acp.Models;
using Orbit.UI.Controls;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace Orbit.Tests;

public class AiPhase6ReliabilityAndPolishTests : IDisposable
{
    private readonly string _testDbPath;
    private readonly SqliteAiConversationRepository _repository;
    private readonly string _testTempDir;
    private readonly FileSystemService _fileSystemService;

    public AiPhase6ReliabilityAndPolishTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"orbit_phase6_test_{Guid.NewGuid():N}.db");
        _repository = new SqliteAiConversationRepository(_testDbPath);
        _repository.InitializeAsync().GetAwaiter().GetResult();

        _testTempDir = Path.Combine(Path.GetTempPath(), $"orbit_phase6_fs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testTempDir);
        _fileSystemService = new FileSystemService(new[] { _testTempDir });
    }

    public void Dispose()
    {
        try { _repository.Dispose(); } catch { }
        try { if (File.Exists(_testDbPath)) File.Delete(_testDbPath); } catch { }
        try { if (Directory.Exists(_testTempDir)) Directory.Delete(_testTempDir, true); } catch { }
    }

    [Fact]
    public void AntigravityAcp_InitialStatus_IsUninitialized()
    {
        var procMgr = new AcpProcessManager(explicitCliPath: "non_existent_agy_binary.exe");
        using var provider = new AntigravityAcpBackendProvider(procMgr);

        var st = provider.GetStatus();
        Assert.Equal(AiBackendState.Uninitialized, st.State);
        Assert.False(st.IsAvailable);
    }

    private static void RunOnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error != null)
        {
            throw new Exception("STA test execution failed: " + error.Message, error);
        }
    }

    [Fact]
    public void LottieAnimationView_CanBeInstantiated()
    {
        RunOnSta(() =>
        {
            var lottie = new LottieSharp.WPF.LottieAnimationView();
            Assert.NotNull(lottie);
            lottie.AutoPlay = true;
            lottie.RepeatCount = -1;
            string assetPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "loading.json");
            Assert.True(File.Exists(assetPath), "Assets/loading.json should exist in output dir");
            lottie.FileName = assetPath;
            lottie.PlayAnimation();
            lottie.StopAnimation();
        });
    }

    [Fact]
    public void LottieAsset_IsValidJson_AndHasCorrectDimensions()
    {
        string assetPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "loading.json");
        Assert.True(File.Exists(assetPath));

        string json = File.ReadAllText(assetPath);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("v", out var v) && !string.IsNullOrEmpty(v.GetString()));
        Assert.True(root.TryGetProperty("w", out var w) && w.GetInt32() == 428);
        Assert.True(root.TryGetProperty("h", out var h) && h.GetInt32() == 428);
        Assert.True(root.TryGetProperty("layers", out var layers) && layers.GetArrayLength() > 0);
    }

    [Fact]
    public void AiPermissionCard_RendersWithoutDefaultButtonChrome_AndCollapsesOnDecision()
    {
        RunOnSta(() =>
        {
            var rawArgs = JsonDocument.Parse("{\"CommandLine\": \"Get-Process | Stop-Process\"}").RootElement;
            var request = new AcpPermissionRequest(
                RequestId: 1L,
                SessionId: "sess_1",
                ToolCallId: "call_1",
                ToolName: "run_command",
                RawArguments: rawArgs,
                Description: "Run command",
                Options: new List<AcpPermissionOption>
                {
                    new("allow", "Allow", "accept"),
                    new("deny", "Deny", "reject")
                }
            );

            string selectedOption = string.Empty;
            var card = new AiPermissionCard(request, opt => selectedOption = opt);

            Assert.False(card.IsResolved);
            Assert.False(card.IsCollapsed);

            // Locate buttons and verify no default chrome
            var mainStack = Assert.IsType<StackPanel>(card.Child);
            var btnContainer = Assert.IsType<StackPanel>(mainStack.Children[^1]);
            Assert.Equal(2, btnContainer.Children.Count);

            var allowBtn = Assert.IsType<Button>(btnContainer.Children[0]);
            var denyBtn = Assert.IsType<Button>(btnContainer.Children[1]);

            // Background & BorderThickness on Button must be Transparent and 0 (no default chrome box)
            Assert.Equal(System.Windows.Media.Brushes.Transparent, allowBtn.Background);
            Assert.Equal(0, allowBtn.BorderThickness.Left);
            Assert.NotNull(allowBtn.Template);

            // Simulate clicking Allow
            allowBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.True(card.IsResolved);
            Assert.True(card.IsCollapsed);
            Assert.Equal("allow", selectedOption);

            // Toggle collapse
            card.ToggleCollapse();
            Assert.False(card.IsCollapsed);

            card.ToggleCollapse();
            Assert.True(card.IsCollapsed);
        });
    }

    [Fact]
    public void AiToolActivityCard_SanitizesMultilineSummary_AndTogglesFullContent()
    {
        RunOnSta(() =>
        {
            string multilineScript = "$paths = @(\n  'C:\\Desktop',\n  'C:\\OneDrive'\n)\nforeach ($p in $paths) { Write-Output $p }";
            var card = new AiToolActivityCard("call_1", "run_command", "Run PowerShell script", "pending", multilineScript);

            Assert.False(card.IsExpanded);
            Assert.Equal("pending", card.CurrentStatus);

            var masterStack = Assert.IsType<StackPanel>(card.Child);
            var headerGrid = Assert.IsType<Grid>(masterStack.Children[0]);
            var centerStack = Assert.IsType<StackPanel>(headerGrid.Children[1]);
            var txtSummary = Assert.IsType<TextBlock>(centerStack.Children[1]);

            // Summary must not contain newlines in single-row collapsed header
            Assert.DoesNotContain("\n", txtSummary.Text);
            Assert.DoesNotContain("\r", txtSummary.Text);
            Assert.Equal(TextWrapping.NoWrap, txtSummary.TextWrapping);
            Assert.Equal(TextTrimming.CharacterEllipsis, txtSummary.TextTrimming);

            // Expandable details container
            var detailsContainer = Assert.IsType<Border>(masterStack.Children[1]);
            Assert.Equal(Visibility.Collapsed, detailsContainer.Visibility);

            var txtFull = Assert.IsType<TextBlock>(detailsContainer.Child);
            Assert.Equal(multilineScript, txtFull.Text);

            // Toggle expansion
            card.ToggleExpand();
            Assert.True(card.IsExpanded);
            Assert.Equal(Visibility.Visible, detailsContainer.Visibility);

            // Toggle back
            card.ToggleExpand();
            Assert.False(card.IsExpanded);
            Assert.Equal(Visibility.Collapsed, detailsContainer.Visibility);

            // Update status to completed
            card.UpdateStatus("completed");
            Assert.Equal("completed", card.CurrentStatus);
        });
    }

    [Fact]
    public async Task AntigravityAcp_CheckHealth_ReportsOfflineWhenCliMissing_AndFiresStatusChanged()
    {
        var procMgr = new AcpProcessManager(explicitCliPath: "non_existent_agy_binary.exe");
        using var provider = new AntigravityAcpBackendProvider(procMgr);

        AiBackendStatus? capturedStatus = null;
        provider.StatusChanged += s => capturedStatus = s;

        var st = await provider.CheckHealthAsync();

        Assert.Equal(AiBackendState.Offline, st.State);
        Assert.False(st.IsAvailable);
        Assert.Contains("not found", st.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(capturedStatus);
        Assert.Equal(AiBackendState.Offline, capturedStatus.State);
    }

    [Fact]
    public async Task ClarificationRequest_CompletesWithoutHanging_FiresCompletionAndPersists()
    {
        var appReg = new AppRegistry();
        var parser = new CommandParser(appReg);

        var service = new AiAssistantService(
            ollamaClient: new MockOllamaClient(),
            lifecycleManager: null,
            appRegistry: appReg,
            commandParser: parser,
            commandExecutor: null,
            codeGenService: null,
            fileSystemService: _fileSystemService,
            conversationRepository: _repository
        );

        string convId = Guid.NewGuid().ToString("N");
        bool tokenFired = false;
        bool completedFired = false;
        string? completedText = null;

        service.TokenReceived += t => tokenFired = true;
        service.GenerationCompleted += t =>
        {
            completedFired = true;
            completedText = t;
        };

        // Vague request that triggers CommandType.Clarification
        string result = await service.ProcessVoiceTranscriptionAsync("activate", preferredBackendId: "ollama-qwen", conversationId: convId);

        Assert.False(string.IsNullOrWhiteSpace(result));
        Assert.True(tokenFired, "TokenReceived must be invoked on clarification to update UI text");
        Assert.True(completedFired, "GenerationCompleted must be invoked on clarification to dismiss Working indicator and Stop button");
        Assert.Equal(result, completedText);
        Assert.False(service.IsGenerating, "IsGenerating must be reset to false");

        // Verify SQLite persistence of user turn and clarification turn
        var messages = await _repository.GetMessagesAsync(convId);
        Assert.Equal(2, messages.Count);
        Assert.Equal("user", messages[0].Role);
        Assert.Equal("activate", messages[0].Content);
        Assert.Equal("assistant", messages[1].Role);
        Assert.Equal(result, messages[1].Content);
        Assert.Equal(AiGenerationStatus.Completed, messages[1].GenerationStatus);
    }

    [Fact]
    public async Task FileSystem_CreateEmptyFile_StrictlyVerified_0Bytes_CleanConfirmation()
    {
        string filename = "empty_verify.txt";
        var res = await _fileSystemService.CreateFileAsync("desktop", filename, content: string.Empty);

        Assert.True(res.Success);
        Assert.NotNull(res.TargetPath);
        Assert.True(File.Exists(res.TargetPath));

        var fi = new FileInfo(res.TargetPath);
        Assert.Equal(0, fi.Length);

        Assert.StartsWith("✓ Created empty file:", res.Message);
        Assert.Contains(filename, res.Message);
    }

    [Fact]
    public async Task FileSystem_CreateFolder_CleanConfirmation()
    {
        string folderName = "Test_Polish_Folder";
        var res = await _fileSystemService.CreateDirectoryAsync("desktop", folderName);

        Assert.True(res.Success);
        Assert.NotNull(res.TargetPath);
        Assert.True(Directory.Exists(res.TargetPath));
        Assert.StartsWith("✓ Created folder:", res.Message);
        Assert.Contains(folderName, res.Message);
    }

    [Fact]
    public void CommandParser_CreatesEmptyTextFile_MatchesWithOrWithoutTxtExtension()
    {
        var parser = new CommandParser(new AppRegistry());

        // Without extension -> should auto-append .txt
        var intent1 = parser.Parse("create an empty text file named mynotes on desktop");
        Assert.Equal(CommandType.FileSystem, intent1.Type);
        Assert.Equal("mynotes.txt", intent1.Target);
        Assert.NotNull(intent1.FileSystemData);
        Assert.Equal("mynotes.txt", intent1.FileSystemData.Path);

        // With explicit extension
        var intent2 = parser.Parse("create an empty text file named todo.txt on desktop");
        Assert.Equal(CommandType.FileSystem, intent2.Type);
        Assert.Equal("todo.txt", intent2.Target);
        Assert.Equal("todo.txt", intent2.FileSystemData!.Path);

        // Folder creation
        var intent3 = parser.Parse("create a folder named Workspace on desktop");
        Assert.Equal(CommandType.FileSystem, intent3.Type);
        Assert.Equal("Workspace", intent3.Target);
        Assert.Equal(FileSystemOperationType.CreateDirectory, intent3.FileSystemData!.Operation);
    }

    [Fact]
    public async Task FileSystem_ActionSummary_StripsDanglingContainsArtifacts()
    {
        var appReg = new AppRegistry();
        var parser = new CommandParser(appReg);
        string convId = Guid.NewGuid().ToString("N");
        string userPrompt = "Make a file called hello.txt on desktop with content world";

        var mockOllama = new MockOllamaClient
        {
            CustomResponse = "I have created the file for you on desktop. contains:\n```filesystem\n{\n  \"operations\": [\n    {\n      \"action\": \"create_file\",\n      \"location\": \"desktop\",\n      \"path\": \"hello.txt\",\n      \"content\": \"world\"\n    }\n  ]\n}\n```"
        };

        var customService = new AiAssistantService(
            ollamaClient: mockOllama,
            lifecycleManager: null,
            appRegistry: appReg,
            commandParser: parser,
            commandExecutor: null,
            codeGenService: null,
            fileSystemService: _fileSystemService,
            conversationRepository: _repository
        );

        string response = await customService.ProcessVoiceTranscriptionAsync(userPrompt, preferredBackendId: "ollama-qwen", conversationId: convId);

        Assert.Contains("✓ Created file:", response);
        Assert.DoesNotContain("contains:", response);
    }

    private sealed class MockOllamaClient : IOllamaClient
    {
        public bool IsServiceAvailable => true;
        public string CustomResponse { get; set; } = "Mock response";

        public Task<bool> CheckServiceHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task StreamChatAsync(
            IEnumerable<AiChatMessage> messages,
            Action<string> onChunkReceived,
            string model = "qwen2.5:3b",
            CancellationToken cancellationToken = default,
            int numPredict = 150)
        {
            onChunkReceived(CustomResponse);
            return Task.CompletedTask;
        }

        public Task<bool> UnloadModelAsync(string model = "qwen2.5:3b", CancellationToken cancellationToken = default) => Task.FromResult(true);

        public void Dispose() { }
    }
}
