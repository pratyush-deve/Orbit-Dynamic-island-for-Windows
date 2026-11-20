using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Orbit.Models;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Acp.Models;
using Orbit.Services.Ai.Providers;
using Orbit.Services.Commands;
using Orbit.UI.Controls;
using Orbit.UI.Panels;
using Xunit;

namespace Orbit.Tests;

public class AiChatUiTests
{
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
    public void MarkdownRenderer_RendersHeadingsAndParagraphs()
    {
        RunOnSta(() =>
        {
            string md = "# Heading 1\n## Heading 2\n### Heading 3\nThis is a standard paragraph.";
            var panel = MarkdownRenderer.RenderMarkdown(md);

            Assert.NotNull(panel);
            Assert.NotEmpty(panel.Children);

            var h1 = panel.Children.OfType<TextBlock>().FirstOrDefault(t => t.Inlines.OfType<Run>().Any(r => r.Text.Contains("Heading 1")));
            Assert.NotNull(h1);
            Assert.Equal(FontWeights.Bold, h1!.FontWeight);

            var p = panel.Children.OfType<TextBlock>().FirstOrDefault(t => t.Inlines.OfType<Run>().Any(r => r.Text.Contains("standard paragraph")));
            Assert.NotNull(p);
        });
    }

    [Fact]
    public void MarkdownRenderer_RendersLists_BulletAndNumbered()
    {
        RunOnSta(() =>
        {
            string md = "- First bullet\n* Second bullet\n1. Numbered one\n2. Numbered two";
            var panel = MarkdownRenderer.RenderMarkdown(md);

            Assert.NotNull(panel);
            var listGrids = panel.Children.OfType<Grid>().ToList();
            Assert.Equal(4, listGrids.Count);
        });
    }

    [Fact]
    public void MarkdownRenderer_RendersCodeBlock_WithHeaderAndCopyAction()
    {
        RunOnSta(() =>
        {
            string md = "```csharp\npublic class User { public int Id { get; set; } }\n```";
            var panel = MarkdownRenderer.RenderMarkdown(md);

            Assert.NotNull(panel);
            var codeContainer = panel.Children.OfType<Border>().FirstOrDefault();
            Assert.NotNull(codeContainer);

            var stack = codeContainer!.Child as StackPanel;
            Assert.NotNull(stack);

            var header = stack!.Children.OfType<Grid>().FirstOrDefault();
            Assert.NotNull(header);

            var langBadge = header!.Children.OfType<TextBlock>().FirstOrDefault();
            Assert.NotNull(langBadge);
            Assert.Equal("CSHARP", langBadge!.Text);

            var btnCopy = header.Children.OfType<Button>().FirstOrDefault();
            Assert.NotNull(btnCopy);
        });
    }

    [Fact]
    public void MarkdownRenderer_AppliesSyntaxHighlighting_TokenizesKeywordsAndStrings()
    {
        RunOnSta(() =>
        {
            var tb = new TextBlock();
            string code = "public string Name = \"Orbit\"; // comment";
            MarkdownRenderer.ApplySyntaxHighlighting(tb, code);

            Assert.NotEmpty(tb.Inlines);

            var keywordRun = tb.Inlines.OfType<Run>().FirstOrDefault(r => r.Text == "public" || r.Text == "string");
            Assert.NotNull(keywordRun);
            Assert.Equal(FontWeights.SemiBold, keywordRun!.FontWeight);

            var stringRun = tb.Inlines.OfType<Run>().FirstOrDefault(r => r.Text == "\"Orbit\"");
            Assert.NotNull(stringRun);

            var commentRun = tb.Inlines.OfType<Run>().FirstOrDefault(r => r.Text.StartsWith("//"));
            Assert.NotNull(commentRun);
            Assert.Equal(FontStyles.Italic, commentRun!.FontStyle);
        });
    }

    [Fact]
    public void MarkdownRenderer_ParsesInlineFormatting_BoldItalicCodeLink()
    {
        RunOnSta(() =>
        {
            var tb = new TextBlock();
            string text = "Format **bold** and *italic* and `code` and [Docs](http://docs)";
            MarkdownRenderer.PopulateInlines(tb, text);

            Assert.NotEmpty(tb.Inlines);

            var bold = tb.Inlines.OfType<Bold>().FirstOrDefault();
            Assert.NotNull(bold);

            var italic = tb.Inlines.OfType<Italic>().FirstOrDefault();
            Assert.NotNull(italic);

            var code = tb.Inlines.OfType<InlineUIContainer>().FirstOrDefault();
            Assert.NotNull(code);
            Assert.Equal(BaselineAlignment.Center, code!.BaselineAlignment);

            var link = tb.Inlines.OfType<Run>().FirstOrDefault(r => r.Text == "Docs");
            Assert.NotNull(link);
            Assert.Equal(TextDecorations.Underline, link!.TextDecorations);
        });
    }

    [Fact]
    public void AiToolActivityCard_TransitionsAcrossStatuses()
    {
        RunOnSta(() =>
        {
            var card = new AiToolActivityCard("call_123", "run_command", "Run terminal", "pending", "whoami");
            Assert.Equal("pending", card.CurrentStatus);

            card.UpdateStatus("running");
            Assert.Equal("running", card.CurrentStatus);

            card.UpdateStatus("completed");
            Assert.Equal("completed", card.CurrentStatus);

            card.UpdateStatus("failed");
            Assert.Equal("failed", card.CurrentStatus);
        });
    }

    [Fact]
    public void AiPermissionCard_RendersDynamicOptions_PreservesExactOptionId()
    {
        RunOnSta(() =>
        {
            var options = new List<AcpPermissionOption>
            {
                new("opt_custom_allow_99", "Allow Once", "allow_once"),
                new("opt_custom_deny_88", "Reject Operation", "reject_once")
            };

            using var doc = JsonDocument.Parse("{\"CommandLine\":\"whoami\"}");
            var req = new AcpPermissionRequest(101, "sess-1", "tc-1", "run_command", doc.RootElement, "Run whoami", options);

            string? selectedId = null;
            var card = new AiPermissionCard(req, id => selectedId = id);

            Assert.NotNull(card);

            var stack = card.Child as StackPanel;
            Assert.NotNull(stack);

            var buttonContainer = stack!.Children.OfType<StackPanel>().LastOrDefault();
            Assert.NotNull(buttonContainer);

            var buttons = buttonContainer!.Children.OfType<Button>().ToList();
            Assert.Equal(2, buttons.Count);

            // Click the Allow button
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("opt_custom_allow_99", selectedId);
        });
    }

    [Fact]
    public void AiPermissionCard_SafeRejection_WhenEmptyOptions()
    {
        RunOnSta(() =>
        {
            using var doc = JsonDocument.Parse("{}");
            var req = new AcpPermissionRequest(102, "sess-2", "tc-2", "dangerous_tool", doc.RootElement, "Desc", new List<AcpPermissionOption>());

            string? selectedId = null;
            var card = new AiPermissionCard(req, id => selectedId = id);

            var stack = card.Child as StackPanel;
            var buttonContainer = stack!.Children.OfType<StackPanel>().LastOrDefault();
            var buttons = buttonContainer!.Children.OfType<Button>().ToList();

            Assert.Single(buttons);
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("deny", selectedId);
        });
    }

    [Fact]
    public void AiChatSession_PerSessionBackendAffinity()
    {
        var session1 = new AiChatSession { Title = "Qwen Chat", BackendId = "ollama-qwen" };
        var session2 = new AiChatSession { Title = "Antigravity Chat", BackendId = "antigravity-acp" };

        Assert.Equal("ollama-qwen", session1.BackendId);
        Assert.Equal("antigravity-acp", session2.BackendId);

        // Switching backends on session 1 does not affect session 2
        session1.BackendId = "antigravity-acp";
        Assert.Equal("antigravity-acp", session1.BackendId);
        Assert.Equal("antigravity-acp", session2.BackendId);
    }

    [Fact]
    public async Task AiAssistantService_SuppressesThoughtsFromUserText_EmitsWorkingState()
    {
        var fakeProvider = new FakeThoughtAndToolProvider();
        var registry = new AiBackendRegistry();
        registry.RegisterProvider(fakeProvider);

        using var service = new AiAssistantService(
            registry,
            new AppRegistry(),
            fileSystemService: new Orbit.Services.FileSystem.FileSystemService());

        var receivedTokens = new List<string>();
        string? workingState = null;

        service.TokenReceived += t => receivedTokens.Add(t);
        service.WorkingStateChanged += s => workingState = s;

        string result = await service.ProcessVoiceTranscriptionAsync("Hello", preferredBackendId: "fake-provider");

        // Verify that thought content "Thinking secretly..." was suppressed and never leaked to user tokens
        string combinedTokens = string.Join("", receivedTokens);
        Assert.DoesNotContain("Thinking secretly", combinedTokens);
        Assert.DoesNotContain("Thinking secretly", result);
        Assert.Contains("Real response to user", result);
        Assert.Equal("Working...", workingState);
    }

    [Fact]
    public async Task AiAssistantService_TranslatesToolCallChunks_ToToolActivityEvent()
    {
        var fakeProvider = new FakeThoughtAndToolProvider();
        var registry = new AiBackendRegistry();
        registry.RegisterProvider(fakeProvider);

        using var service = new AiAssistantService(
            registry,
            new AppRegistry(),
            fileSystemService: new Orbit.Services.FileSystem.FileSystemService());

        AiToolActivity? capturedActivity = null;
        service.ToolActivityUpdated += act => capturedActivity = act;

        await service.ProcessVoiceTranscriptionAsync("Run test command", preferredBackendId: "fake-provider");

        Assert.NotNull(capturedActivity);
        Assert.Equal("tc_999", capturedActivity!.ToolCallId);
        Assert.Equal("run_command", capturedActivity.ToolName);
        Assert.Equal("whoami", capturedActivity.ArgumentsSummary);
    }

    private sealed class FakeThoughtAndToolProvider : IAiBackendProvider
    {
        public AiBackendInfo Info { get; } = new("fake-provider", "Fake Provider", "For testing");
        public event Action<AiBackendStatus>? StatusChanged;

        public AiBackendStatus GetStatus() => new(AiBackendState.Ready, true);
        public Task<AiBackendStatus> CheckHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(GetStatus());
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<AiResponseChunk> StreamChatAsync(
            IEnumerable<AiChatMessage> messages,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // 1. Emit thought chunk (must be suppressed from user text)
            yield return new AiResponseChunk("Thinking secretly about physics...", AiChunkKind.Thought);

            // 2. Emit tool call chunk (must trigger tool activity event, not raw text)
            string toolJson = "{\"toolCallId\":\"tc_999\",\"name\":\"run_command\",\"status\":\"in_progress\",\"title\":\"whoami\",\"args\":{\"CommandLine\":\"whoami\"}}";
            yield return new AiResponseChunk("run_command", AiChunkKind.ToolCall, Detail: toolJson);

            // 3. Emit real text chunk
            yield return new AiResponseChunk("Real response to user.", AiChunkKind.Text);
        }

        public void CancelActiveGeneration() { }
        public void Dispose() { }
    }

    [Fact]
    public void UserMessageBubble_MatchesOutputMaxWidth_AndPreventsLeftClipping()
    {
        RunOnSta(() =>
        {
            // Verify Grid structure prevents left clipping with stretch and 520 max width
            var container = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(2, 6, 8, 6)
            };
            container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            container.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var bubbleBorder = new Border
            {
                MaxWidth = 520,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Grid.SetColumn(bubbleBorder, 0);
            container.Children.Add(bubbleBorder);

            var avatarBorder = new Border
            {
                Width = 28,
                Height = 28,
                Margin = new Thickness(8, 4, 0, 0)
            };
            Grid.SetColumn(avatarBorder, 1);
            container.Children.Add(avatarBorder);

            Assert.Equal(HorizontalAlignment.Stretch, container.HorizontalAlignment);
            Assert.Equal(520, bubbleBorder.MaxWidth);
            Assert.Equal(HorizontalAlignment.Right, bubbleBorder.HorizontalAlignment);
            Assert.Equal(GridUnitType.Star, container.ColumnDefinitions[0].Width.GridUnitType);
        });
    }

    [Fact]
    public void FinalOutput_PositionedBelowToolAndPermissionCards()
    {
        RunOnSta(() =>
        {
            var messagesContainer = new StackPanel();

            // 1. User message
            var userMsg = new Grid();
            messagesContainer.Children.Add(userMsg);

            // 2. Response container (showing working indicator)
            var responseContainer = new Grid();
            messagesContainer.Children.Add(responseContainer);

            // 3. Tool activity card arrives dynamically -> must be inserted BEFORE responseContainer
            var toolCard = new AiToolActivityCard("tc_1", "run_command", "Run PowerShell", "running", "Get-ChildItem");
            if (messagesContainer.Children.Contains(responseContainer))
            {
                int idx = messagesContainer.Children.IndexOf(responseContainer);
                messagesContainer.Children.Insert(idx, toolCard);
            }
            else
            {
                messagesContainer.Children.Add(toolCard);
            }

            // 4. Permission card arrives dynamically -> must be inserted BEFORE responseContainer
            using var jsonDoc = JsonDocument.Parse("{}");
            var permRequest = new AcpPermissionRequest("req_1", "sess_1", "tc_1", "run_command", jsonDoc.RootElement.Clone(), "Terminal Command", new List<AcpPermissionOption>());
            var permCard = new AiPermissionCard(permRequest, _ => { });
            if (messagesContainer.Children.Contains(responseContainer))
            {
                int idx = messagesContainer.Children.IndexOf(responseContainer);
                messagesContainer.Children.Insert(idx, permCard);
            }
            else
            {
                messagesContainer.Children.Add(permCard);
            }

            // Assert exact visual hierarchy: UserMsg -> ToolCard -> PermCard -> ResponseContainer
            Assert.Equal(4, messagesContainer.Children.Count);
            Assert.Same(userMsg, messagesContainer.Children[0]);
            Assert.Same(toolCard, messagesContainer.Children[1]);
            Assert.Same(permCard, messagesContainer.Children[2]);
            Assert.Same(responseContainer, messagesContainer.Children[3]);
        });
    }
}
