using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using Orbit.Core;
using Orbit.Models;
using Orbit.Services.Ai;
using Orbit.Services.AiObserver;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Image = System.Windows.Controls.Image;
using Size = System.Windows.Size;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;
using Clipboard = System.Windows.Clipboard;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Path = System.Windows.Shapes.Path;
using Cursors = System.Windows.Input.Cursors;
using DoubleAnimation = System.Windows.Media.Animation.DoubleAnimation;
using RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior;
using RotateTransform = System.Windows.Media.RotateTransform;
using Stretch = System.Windows.Media.Stretch;
using PenLineCap = System.Windows.Media.PenLineCap;

namespace Orbit.UI.Panels;

/// <summary>
/// Real data models for persisted chat conversations.
/// </summary>
public class AiChatSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "New chat";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime LastUpdatedAt { get; set; } = DateTime.Now;
    public List<AiChatMessageItem> Messages { get; set; } = [];
}

public class AiChatMessageItem
{
    public bool IsUser { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.Now;
}

/// <summary>
/// Interaction logic for AiAgentMonitorView.xaml.
/// Clean, grounded Material 3 Expressive Qwen AI companion interface featuring a two-pane workspace:
/// left sidebar with real conversation history, right chat pane with auto-scrolling, streamlined composer,
/// verified copy-to-clipboard, and Antigravity process switcher.
/// </summary>
public partial class AiAgentMonitorView : UserControl, IDisposable
{
    private const string LogCategory = "AI_AGENT_VIEW";

    public event Action? BackRequested;
    public event Action<double>? DesiredHeightChanged;

    private IAgentStateManager? _stateManager;
    private IOllamaServerManager? _ollamaManager;
    private IAiAssistantService? _aiAssistantService;
    private bool _disposed;

    // Auto-scroll management
    private bool _autoScrollEnabled = true;

    // Real Conversation History Management
    private readonly string _storageFilePath;
    private List<AiChatSession> _sessions = [];
    private AiChatSession? _currentSession;

    // Active AI streaming message reference
    private TextBlock? _currentAiStreamingTextBlock;
    private string _currentStreamingResponseText = string.Empty;
    private Button? _currentAiCopyButton;
    private FrameworkElement? _currentAiLoadingIndicator;
    private FrameworkElement? _currentAiActionToolbar;

    public AiAgentMonitorView()
    {
        InitializeComponent();

        string storageDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ORBIT");
        try
        {
            if (!Directory.Exists(storageDir)) Directory.CreateDirectory(storageDir);
        }
        catch { }
        _storageFilePath = System.IO.Path.Combine(storageDir, "ai_chat_sessions.json");

        Loaded += (s, e) =>
        {
            LoadSavedConversations();
            DesiredHeightChanged?.Invoke(GetDesiredHeight());
        };
    }

    public void Initialize(
        IAgentStateManager stateManager,
        IOllamaServerManager? ollamaManager = null,
        IAiAssistantService? aiAssistantService = null)
    {
        _stateManager = stateManager;
        _stateManager.StateUpdated += OnStateUpdated;

        _ollamaManager = ollamaManager;
        if (_ollamaManager != null)
        {
            _ollamaManager.StatusChanged += OnOllamaStatusChanged;
        }

        _aiAssistantService = aiAssistantService;
        if (_aiAssistantService != null)
        {
            _aiAssistantService.GenerationStarted += OnAiGenerationStarted;
            _aiAssistantService.TokenReceived += OnAiTokenReceived;
            _aiAssistantService.GenerationCompleted += OnAiGenerationCompleted;
            _aiAssistantService.GenerationFailed += OnAiGenerationFailed;
        }

        UpdateAntigravityDropdownUI(_stateManager.AntigravitySession, _stateManager.AntigravityIdeSession);
    }

    public double GetDesiredHeight()
    {
        return MainWindow.AiModeHeight;
    }

    private void OnViewBackgroundMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    #region Real Conversation History Persistence & Sidebar

    private void LoadSavedConversations()
    {
        _sessions.Clear();
        try
        {
            if (File.Exists(_storageFilePath))
            {
                string json = File.ReadAllText(_storageFilePath);
                var loaded = JsonSerializer.Deserialize<List<AiChatSession>>(json);
                if (loaded != null && loaded.Count > 0)
                {
                    _sessions = loaded.OrderByDescending(s => s.LastUpdatedAt).ToList();
                }
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to load chat history: {ex.Message}");
        }

        RenderSidebarConversations();

        // If sessions exist, open the most recent session; otherwise stay ready for a new chat
        if (_sessions.Count > 0)
        {
            SelectSession(_sessions[0]);
        }
        else
        {
            _currentSession = null;
            MessagesContainer.Children.Clear();
        }
    }

    private void SaveConversationsToDisk()
    {
        try
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            string json = JsonSerializer.Serialize(_sessions, options);
            File.WriteAllText(_storageFilePath, json);
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to save conversations to disk: {ex.Message}", ex);
        }
    }

    private void RenderSidebarConversations()
    {
        SessionHistoryContainer.Children.Clear();

        if (_sessions.Count == 0)
        {
            PanelEmptySessions.Visibility = Visibility.Visible;
            return;
        }

        PanelEmptySessions.Visibility = Visibility.Collapsed;

        // Group into Today vs Older
        DateTime today = DateTime.Today;
        var todaySessions = _sessions.Where(s => s.LastUpdatedAt.Date == today).ToList();
        var olderSessions = _sessions.Where(s => s.LastUpdatedAt.Date != today).ToList();

        if (todaySessions.Count > 0)
        {
            var txtToday = new TextBlock
            {
                Text = "Today",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8")),
                Margin = new Thickness(6, 4, 0, 4),
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
            };
            SessionHistoryContainer.Children.Add(txtToday);

            foreach (var session in todaySessions)
            {
                SessionHistoryContainer.Children.Add(CreateSessionSidebarButton(session));
            }
        }

        if (olderSessions.Count > 0)
        {
            var txtOlder = new TextBlock
            {
                Text = "Previous chats",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8")),
                Margin = new Thickness(6, 10, 0, 4),
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
            };
            SessionHistoryContainer.Children.Add(txtOlder);

            foreach (var session in olderSessions)
            {
                SessionHistoryContainer.Children.Add(CreateSessionSidebarButton(session));
            }
        }
    }

    private Button CreateSessionSidebarButton(AiChatSession session)
    {
        bool isSelected = _currentSession != null && _currentSession.Id == session.Id;

        var btn = new Button
        {
            Cursor = Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 1, 6, 1),
            Tag = session
        };

        var border = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(8, 6, 8, 6),
            Background = isSelected
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#383144"))
                : Brushes.Transparent,
            BorderBrush = isSelected
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4E465B"))
                : Brushes.Transparent,
            BorderThickness = new Thickness(isSelected ? 1 : 0)
        };

        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        // Chat bubble icon
        var icon = new Path
        {
            Data = System.Windows.Media.Geometry.Parse("M20,2 H4 C2.9,2 2,2.9 2,4 V22 L6,18 H20 C21.1,18 22,17.1 22,16 V4 C22,2.9 21.1,2 20,2 Z"),
            Fill = isSelected
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D0BCFF"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8")),
            Width = 12,
            Height = 12,
            Stretch = System.Windows.Media.Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };

        var text = new TextBlock
        {
            Text = session.Title,
            FontSize = 11,
            FontWeight = isSelected ? FontWeights.Medium : FontWeights.Normal,
            Foreground = isSelected
                ? Brushes.White
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#CAC4D0")),
            Margin = new Thickness(8, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 130,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };

        stack.Children.Add(icon);
        stack.Children.Add(text);
        border.Child = stack;

        var template = new ControlTemplate(typeof(Button));
        var factory = new FrameworkElementFactory(typeof(Border));
        factory.Name = "bdr";
        factory.SetValue(Border.CornerRadiusProperty, new CornerRadius(14));
        factory.SetValue(Border.PaddingProperty, new Thickness(8, 6, 8, 6));
        factory.SetValue(Border.BackgroundProperty, isSelected ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#383144")) : Brushes.Transparent);
        if (isSelected)
        {
            factory.SetValue(Border.BorderBrushProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4E465B")));
            factory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        }

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        factory.AppendChild(cp);
        template.VisualTree = factory;

        var triggerOver = new Trigger { Property = IsMouseOverProperty, Value = true };
        triggerOver.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString(isSelected ? "#433B52" : "#2B2636")), "bdr"));
        template.Triggers.Add(triggerOver);

        btn.Template = template;
        btn.Content = stack;
        btn.Click += (s, e) => SelectSession(session);

        return btn;
    }

    private void SelectSession(AiChatSession session)
    {
        _currentSession = session;
        RenderSidebarConversations();

        // Render this session's real message history
        MessagesContainer.Children.Clear();
        foreach (var msg in session.Messages)
        {
            if (msg.IsUser)
            {
                RenderUserMessageBubble(msg.Content);
            }
            else
            {
                RenderAiResponseBubble(msg.Content, isStreaming: false, timestamp: msg.Timestamp.ToString("h:mm tt"));
            }
        }

        ScrollChatToBottom();
    }

    private void OnNewChatClicked(object sender, RoutedEventArgs e)
    {
        _currentSession = null;
        _aiAssistantService?.ResetConversation();
        MessagesContainer.Children.Clear();
        RenderSidebarConversations();
        TxtChatInput.Text = string.Empty;
        TxtChatInput.Focus();
    }

    private static string GenerateTitleFromPrompt(string prompt)
    {
        string clean = prompt.Trim().Replace("\r", " ").Replace("\n", " ");
        if (clean.Length > 28)
        {
            return clean.Substring(0, 26).Trim() + "...";
        }
        return clean;
    }

    #endregion

    #region Antigravity Header Dropdown & Window Activation

    private void OnStateUpdated(AgentSessionInfo ag, AgentSessionInfo ide)
    {
        Dispatcher.Invoke(() => UpdateAntigravityDropdownUI(ag, ide));
    }

    private void UpdateAntigravityDropdownUI(AgentSessionInfo ag, AgentSessionInfo ide)
    {
        bool agRunning = ag.IsProcessRunning;
        bool ideRunning = ide.IsProcessRunning;

        TxtMenuAgStatus.Text = agRunning ? "Running" : "Closed";
        TxtMenuAgStatus.Foreground = agRunning ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#34D399")) : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8"));
        IconMenuAgCheck.Visibility = agRunning ? Visibility.Visible : Visibility.Collapsed;

        TxtMenuAgIdeStatus.Text = ideRunning ? "Running" : "Closed";
        TxtMenuAgIdeStatus.Foreground = ideRunning ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#34D399")) : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8"));
        IconMenuAgIdeCheck.Visibility = ideRunning ? Visibility.Visible : Visibility.Collapsed;

        var txtLabel = BtnAntigravityDropdown.Template?.FindName("TxtAntigravityAppLabel", BtnAntigravityDropdown) as TextBlock;
        var iconAction = BtnAntigravityDropdown.Template?.FindName("IconAntigravityAction", BtnAntigravityDropdown) as Path;

        if (agRunning && ideRunning)
        {
            if (txtLabel != null) txtLabel.Text = "Antigravity ▾";
            if (iconAction != null)
            {
                iconAction.Data = System.Windows.Media.Geometry.Parse("M7,10 L12,15 L17,10 Z");
                iconAction.Visibility = Visibility.Visible;
            }
            BtnAntigravityDropdown.ToolTip = "Switch between active Antigravity applications";
        }
        else if (ideRunning)
        {
            if (txtLabel != null) txtLabel.Text = "Antigravity IDE Open";
            if (iconAction != null)
            {
                iconAction.Data = System.Windows.Media.Geometry.Parse("M19,19 H5 V5 H12 V3 H5 C3.89,3 3,3.9 3,5 V19 C3,20.1 3.89,21 5,21 H19 C20.1,21 21,20.1 21,19 V12 H19 V19 Z M14,3 V5 H17.59 L7.76,14.83 L9.17,16.24 L19,6.41 V10 H21 V3 H14 Z");
                iconAction.Visibility = Visibility.Visible;
            }
            BtnAntigravityDropdown.ToolTip = "Switch to Antigravity IDE";
        }
        else if (agRunning)
        {
            if (txtLabel != null) txtLabel.Text = "Antigravity Open";
            if (iconAction != null)
            {
                iconAction.Data = System.Windows.Media.Geometry.Parse("M19,19 H5 V5 H12 V3 H5 C3.89,3 3,3.9 3,5 V19 C3,20.1 3.89,21 5,21 H19 C20.1,21 21,20.1 21,19 V12 H19 V19 Z M14,3 V5 H17.59 L7.76,14.83 L9.17,16.24 L19,6.41 V10 H21 V3 H14 Z");
                iconAction.Visibility = Visibility.Visible;
            }
            BtnAntigravityDropdown.ToolTip = "Switch to Antigravity";
        }
        else
        {
            if (txtLabel != null) txtLabel.Text = "Antigravity (Offline)";
            if (iconAction != null) iconAction.Visibility = Visibility.Collapsed;
            BtnAntigravityDropdown.ToolTip = "No Antigravity applications currently detected";
        }
    }

    private void OnAntigravityDropdownClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_stateManager == null) return;

        bool agRunning = _stateManager.AntigravitySession.IsProcessRunning;
        bool ideRunning = _stateManager.AntigravityIdeSession.IsProcessRunning;

        if (agRunning && ideRunning)
        {
            PopupAntigravityMenu.IsOpen = !PopupAntigravityMenu.IsOpen;
        }
        else if (ideRunning)
        {
            _stateManager.ActivateApplication(AntigravityAppType.AntigravityIde);
        }
        else if (agRunning)
        {
            _stateManager.ActivateApplication(AntigravityAppType.Antigravity);
        }
        else
        {
            PopupAntigravityMenu.IsOpen = !PopupAntigravityMenu.IsOpen;
        }
    }

    private void OnSelectAntigravityClicked(object sender, RoutedEventArgs e)
    {
        PopupAntigravityMenu.IsOpen = false;
        _stateManager?.ActivateApplication(AntigravityAppType.Antigravity);
    }

    private void OnSelectAntigravityIdeClicked(object sender, RoutedEventArgs e)
    {
        PopupAntigravityMenu.IsOpen = false;
        _stateManager?.ActivateApplication(AntigravityAppType.AntigravityIde);
    }

    #endregion

    #region Chat Scrolling & Auto-Scroll

    private void OnChatScrollViewerScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0)
        {
            double distanceFromBottom = ChatScrollViewer.ScrollableHeight - ChatScrollViewer.VerticalOffset;
            _autoScrollEnabled = distanceFromBottom <= 24.0;
        }
    }

    private void ScrollChatToBottom()
    {
        if (_autoScrollEnabled)
        {
            ChatScrollViewer.ScrollToBottom();
        }
    }

    #endregion

    #region AI Messaging & Qwen Flow

    private void OnChatInputTextChanged(object sender, TextChangedEventArgs e)
    {
        TxtInputPlaceholder.Visibility = string.IsNullOrWhiteSpace(TxtChatInput.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnChatInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                // Shift + Enter: Insert a newline at caret position
                int caret = TxtChatInput.CaretIndex;
                TxtChatInput.SelectedText = Environment.NewLine;
                TxtChatInput.CaretIndex = caret + Environment.NewLine.Length;
                e.Handled = true;
            }
            else
            {
                // Enter: Send request!
                e.Handled = true;
                SendMessage();
            }
        }
    }

    private void OnChatInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            SendMessage();
        }
    }

    private void OnSendMessageClicked(object sender, RoutedEventArgs e)
    {
        SendMessage();
    }

    private void SendMessage()
    {
        string text = TxtChatInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        if (_aiAssistantService != null && _aiAssistantService.IsGenerating)
        {
            _aiAssistantService.CancelActiveGeneration();
            return;
        }

        TxtChatInput.Text = string.Empty;

        // 1. Ensure an active session exists
        if (_currentSession == null)
        {
            _currentSession = new AiChatSession
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = GenerateTitleFromPrompt(text),
                CreatedAt = DateTime.Now,
                LastUpdatedAt = DateTime.Now
            };
            _sessions.Insert(0, _currentSession);
            RenderSidebarConversations();
        }
        else
        {
            _currentSession.LastUpdatedAt = DateTime.Now;
        }

        // 2. Add User Message
        var userMsg = new AiChatMessageItem
        {
            IsUser = true,
            Content = text,
            Timestamp = DateTime.Now
        };
        _currentSession.Messages.Add(userMsg);
        RenderUserMessageBubble(text);

        // 3. Prepare AI streaming bubble
        _currentAiStreamingTextBlock = null;
        _currentStreamingResponseText = string.Empty;
        _currentAiCopyButton = null;
        _currentAiLoadingIndicator = null;
        _currentAiActionToolbar = null;
        RenderAiResponseBubble(string.Empty, isStreaming: true);

        // 4. Dispatch to AI service
        if (_aiAssistantService != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _aiAssistantService.ProcessVoiceTranscriptionAsync(text).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OrbitLogger.Error(LogCategory, $"AI execution failed: {ex.Message}", ex);
                    Dispatcher.Invoke(() => OnAiGenerationFailed($"Error: {ex.Message}"));
                }
            });
        }
        else
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(400);
                Dispatcher.Invoke(() =>
                {
                    OnAiGenerationStarted();
                    string mock = $"I received your query: \"{text}\". Ollama engine is standing by.";
                    OnAiTokenReceived(mock);
                    OnAiGenerationCompleted(mock);
                });
            });
        }
    }

    private void RenderUserMessageBubble(string message)
    {
        var container = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(30, 6, 8, 6)
        };

        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var bubbleBorder = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E8DEF8")),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14, 8, 14, 8),
            MaxWidth = 340,
            VerticalAlignment = VerticalAlignment.Center
        };

        var textBlock = new TextBlock
        {
            Text = message,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1D192B")),
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };

        bubbleBorder.Child = textBlock;
        stack.Children.Add(bubbleBorder);

        var avatarBorder = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2E2838")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#483F57")),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var avatarPath = new Path
        {
            Data = System.Windows.Media.Geometry.Parse("M12,12 C14.21,12 16,10.21 16,8 C16,5.79 14.21,4 12,4 C9.79,4 8,5.79 8,8 C8,10.21 9.79,12 12,12 Z M12,14 C9.33,14 4,15.34 4,18 V20 H20 V18 C20,15.34 14.67,14 12,14 Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#CAC4D0")),
            Width = 13,
            Height = 13,
            Stretch = System.Windows.Media.Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        avatarBorder.Child = avatarPath;
        stack.Children.Add(avatarBorder);

        container.Children.Add(stack);
        MessagesContainer.Children.Add(container);

        ScrollChatToBottom();
    }

    private void RenderAiResponseBubble(string initialText, bool isStreaming, string? timestamp = null)
    {
        var container = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(2, 6, 8, 6)
        };
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Sparkle avatar circle
        var avatarBorder = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2E2838")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#483F57")),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 4, 8, 0),
            VerticalAlignment = VerticalAlignment.Top
        };

        var sparklePath = new Path
        {
            Data = System.Windows.Media.Geometry.Parse("M12,2 L14.5,9.5 L22,12 L14.5,14.5 L12,22 L9.5,14.5 L2,12 L9.5,9.5 Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D0BCFF")),
            Width = 13,
            Height = 13,
            Stretch = System.Windows.Media.Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        avatarBorder.Child = sparklePath;
        Grid.SetColumn(avatarBorder, 0);
        container.Children.Add(avatarBorder);

        // Charcoal AI Card Container
        var cardBorder = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#25212D")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3A3345")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14, 12, 14, 10),
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = 360
        };
        Grid.SetColumn(cardBorder, 1);

        var cardContentStack = new StackPanel();

        // Google Material Symbols loading indicator (progress_activity spinner + "Thinking...")
        var loadingContainer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2),
            Visibility = isStreaming ? Visibility.Visible : Visibility.Collapsed
        };

        var spinnerPath = new Path
        {
            Data = System.Windows.Media.Geometry.Parse("M12,2 A10,10 0 0,1 22,12"),
            Stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D0BCFF")),
            StrokeThickness = 2.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };

        var rotateTransform = new RotateTransform();
        spinnerPath.RenderTransform = rotateTransform;
        var rotateAnim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        rotateTransform.BeginAnimation(RotateTransform.AngleProperty, rotateAnim);

        var txtThinking = new TextBlock
        {
            Text = "Thinking...",
            FontSize = 11,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#CAC4D0")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };

        loadingContainer.Children.Add(spinnerPath);
        loadingContainer.Children.Add(txtThinking);
        cardContentStack.Children.Add(loadingContainer);

        // Message text
        var textBlock = new TextBlock
        {
            Text = initialText,
            FontSize = 11.5,
            LineHeight = 18,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F3EFF9")),
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            Visibility = isStreaming ? Visibility.Collapsed : Visibility.Visible
        };

        cardContentStack.Children.Add(textBlock);

        // Action Toolbar: ONLY Copy to clipboard + Timestamp
        var actionToolbar = new Grid
        {
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = isStreaming ? Visibility.Collapsed : Visibility.Visible
        };
        actionToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Copy button with subtle Material 3 feedback
        var btnCopy = new Button
        {
            Style = (Style)Resources["MessageActionBtnStyle"],
            ToolTip = "Copy response"
        };

        var copyPath = new Path
        {
            Data = System.Windows.Media.Geometry.Parse("M16,1 H4 C2.9,1 2,1.9 2,3 V17 H4 V3 H16 V1 Z M19,5 H8 C6.9,5 6,5.9 6,7 V21 C6,22.1 6.9,23 8,23 H19 C20.1,23 21,22.1 21,21 V7 C21,5.9 20.1,5 19,5 Z M19,21 H8 V7 H19 V21 Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8")),
            Width = 12,
            Height = 12,
            Stretch = System.Windows.Media.Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        btnCopy.Content = copyPath;

        btnCopy.Click += (s, e) =>
        {
            try
            {
                string textToCopy = textBlock.Text;
                Clipboard.SetText(textToCopy);

                // Subtle Material 3 success feedback: change icon to green checkmark
                copyPath.Data = System.Windows.Media.Geometry.Parse("M9,16.17 L4.83,12 L3.41,13.41 L9,19 L21,7 L19.59,5.59 Z");
                copyPath.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
                btnCopy.ToolTip = "Copied!";

                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                timer.Tick += (ts, te) =>
                {
                    timer.Stop();
                    copyPath.Data = System.Windows.Media.Geometry.Parse("M16,1 H4 C2.9,1 2,1.9 2,3 V17 H4 V3 H16 V1 Z M19,5 H8 C6.9,5 6,5.9 6,7 V21 C6,22.1 6.9,23 8,23 H19 C20.1,23 21,22.1 21,21 V7 C21,5.9 20.1,5 19,5 Z M19,21 H8 V7 H19 V21 Z");
                    copyPath.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8"));
                    btnCopy.ToolTip = "Copy response";
                };
                timer.Start();
            }
            catch { }
        };

        Grid.SetColumn(btnCopy, 0);
        actionToolbar.Children.Add(btnCopy);

        // Timestamp
        string timeStr = timestamp ?? DateTime.Now.ToString("h:mm tt");
        var txtTime = new TextBlock
        {
            Text = timeStr,
            FontSize = 9.5,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8C8696")),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        Grid.SetColumn(txtTime, 2);
        actionToolbar.Children.Add(txtTime);

        cardContentStack.Children.Add(actionToolbar);
        cardBorder.Child = cardContentStack;

        container.Children.Add(cardBorder);
        MessagesContainer.Children.Add(container);

        if (isStreaming)
        {
            _currentAiStreamingTextBlock = textBlock;
            _currentStreamingResponseText = string.Empty;
            _currentAiCopyButton = btnCopy;
            _currentAiLoadingIndicator = loadingContainer;
            _currentAiActionToolbar = actionToolbar;
        }

        ScrollChatToBottom();
    }

    private void OnAiGenerationStarted()
    {
        Dispatcher.Invoke(() =>
        {
            if (_currentAiStreamingTextBlock != null)
            {
                _currentAiStreamingTextBlock.Text = string.Empty;
                _currentStreamingResponseText = string.Empty;
            }
        });
    }

    private void OnAiTokenReceived(string token)
    {
        Dispatcher.Invoke(() =>
        {
            if (_currentAiLoadingIndicator != null && _currentAiLoadingIndicator.Visibility == Visibility.Visible)
            {
                _currentAiLoadingIndicator.Visibility = Visibility.Collapsed;
            }
            if (_currentAiStreamingTextBlock != null)
            {
                if (_currentAiStreamingTextBlock.Visibility != Visibility.Visible)
                {
                    _currentAiStreamingTextBlock.Visibility = Visibility.Visible;
                }
                _currentStreamingResponseText += token;
                _currentAiStreamingTextBlock.Text = _currentStreamingResponseText;
                ScrollChatToBottom();
            }
        });
    }

    private void OnAiGenerationCompleted(string fullResponse)
    {
        Dispatcher.Invoke(() =>
        {
            if (_currentAiLoadingIndicator != null)
            {
                _currentAiLoadingIndicator.Visibility = Visibility.Collapsed;
                _currentAiLoadingIndicator = null;
            }

            string finalText = !string.IsNullOrWhiteSpace(fullResponse) ? fullResponse : _currentStreamingResponseText;

            if (_currentAiStreamingTextBlock != null)
            {
                _currentAiStreamingTextBlock.Visibility = Visibility.Visible;
                _currentAiStreamingTextBlock.Text = finalText;
                _currentAiStreamingTextBlock = null;
            }

            if (_currentAiActionToolbar != null)
            {
                _currentAiActionToolbar.Visibility = Visibility.Visible;
                _currentAiActionToolbar = null;
            }
            _currentAiCopyButton = null;

            // Save completed AI response into active session
            if (_currentSession != null && !string.IsNullOrWhiteSpace(finalText))
            {
                _currentSession.Messages.Add(new AiChatMessageItem
                {
                    IsUser = false,
                    Content = finalText,
                    Timestamp = DateTime.Now
                });
                _currentSession.LastUpdatedAt = DateTime.Now;
                SaveConversationsToDisk();
                RenderSidebarConversations();
            }

            ScrollChatToBottom();
        });
    }

    private void OnAiGenerationFailed(string error)
    {
        Dispatcher.Invoke(() =>
        {
            if (_currentAiLoadingIndicator != null)
            {
                _currentAiLoadingIndicator.Visibility = Visibility.Collapsed;
                _currentAiLoadingIndicator = null;
            }

            string errMsg = $"Sorry, something went wrong: {error}";
            if (_currentAiStreamingTextBlock != null)
            {
                _currentAiStreamingTextBlock.Visibility = Visibility.Visible;
                _currentAiStreamingTextBlock.Text = errMsg;
                _currentAiStreamingTextBlock.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F87171"));
                _currentAiStreamingTextBlock = null;
            }

            if (_currentAiActionToolbar != null)
            {
                _currentAiActionToolbar.Visibility = Visibility.Visible;
                _currentAiActionToolbar = null;
            }
            _currentAiCopyButton = null;

            if (_currentSession != null)
            {
                _currentSession.Messages.Add(new AiChatMessageItem
                {
                    IsUser = false,
                    Content = errMsg,
                    Timestamp = DateTime.Now
                });
                SaveConversationsToDisk();
            }

            ScrollChatToBottom();
        });
    }

    #endregion

    #region Navigation & Ollama Status

    private void OnBackClicked(object sender, RoutedEventArgs e)
    {
        BackRequested?.Invoke();
    }

    private void OnOllamaStatusChanged(OllamaServerStatus status, string? diagnosticMessage)
    {
        Dispatcher.Invoke(() =>
        {
            TxtModelName.Text = status == OllamaServerStatus.Running ? "Qwen 2.5" : "Qwen 2.5 (Offline)";
        });
    }

    #endregion

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_stateManager != null)
        {
            _stateManager.StateUpdated -= OnStateUpdated;
        }

        if (_ollamaManager != null)
        {
            _ollamaManager.StatusChanged -= OnOllamaStatusChanged;
        }

        if (_aiAssistantService != null)
        {
            _aiAssistantService.GenerationStarted -= OnAiGenerationStarted;
            _aiAssistantService.TokenReceived -= OnAiTokenReceived;
            _aiAssistantService.GenerationCompleted -= OnAiGenerationCompleted;
            _aiAssistantService.GenerationFailed -= OnAiGenerationFailed;
        }
    }
}
