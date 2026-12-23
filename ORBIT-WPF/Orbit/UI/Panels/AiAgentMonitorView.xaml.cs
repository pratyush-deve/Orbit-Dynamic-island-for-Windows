using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using Orbit.Core;
using Orbit.Models;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Acp.Models;
using Orbit.Services.Ai.Persistence;
using Orbit.Services.AiObserver;
using Orbit.Services.Commands;
using Orbit.UI.Controls;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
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
using Geometry = System.Windows.Media.Geometry;
using Panel = System.Windows.Controls.Panel;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace Orbit.UI.Panels;

/// <summary>
/// Real data models for persisted chat conversations with per-conversation backend affinity.
/// </summary>
public class AiChatSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "New chat";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime LastUpdatedAt { get; set; } = DateTime.Now;
    public string BackendId { get; set; } = "ollama-qwen";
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
/// Upgraded Material 3 conversation interface featuring:
/// - Conversation-aware Backend Selector (Antigravity ACP vs Local Qwen).
/// - Rich Markdown rendering with syntax-highlighted code blocks and copy actions.
/// - Meaningful Tool Execution Visibility cards.
/// - Inline ACP dynamic Permission Cards.
/// - Stop generation & Regenerate response actions.
/// - Pitch-black styling with purple accents and smart auto-scroll management.
/// </summary>
public partial class AiAgentMonitorView : UserControl, IDisposable
{
    private const string LogCategory = "AI_AGENT_VIEW";

    public event Action? BackRequested;
    public event Action<double>? DesiredHeightChanged;

    private static readonly Geometry AntigravityIconGeometry = Geometry.Parse("F1 M12,2 L2.5,21.5 L6.8,21.5 L9.2,16.2 L14.8,16.2 L17.2,21.5 L21.5,21.5 Z M12,7.2 L13.9,12.6 L10.1,12.6 Z");
    private static readonly Geometry QwenIconGeometry = Geometry.Parse("M12,2 L14.5,9.5 L22,12 L14.5,14.5 L12,22 L9.5,14.5 L2,12 L9.5,9.5 Z");

    private IAgentStateManager? _stateManager;
    private IOllamaServerManager? _ollamaManager;
    private IAiAssistantService? _aiAssistantService;
    private IAiConversationRepository? _conversationRepository;
    private bool _disposed;

    // Auto-scroll management
    private bool _autoScrollEnabled = true;

    // Real Conversation History Management
    private readonly List<AiChatSession> _sessions = []; // Retained for backwards-compatibility
    private List<AiConversationEntity> _activeConversations = [];
    private List<AiConversationEntity> _deletedConversations = [];
    private string? _currentConversationId;
    private string _stagedNewChatBackendId = "ollama-qwen";
    private bool _isTrashView;
    private string _searchQuery = string.Empty;
    private readonly DispatcherTimer _searchDebounceTimer;
    private int _selectionLoadSeq;
    private string? _pendingActionConversationId;

    // Active AI streaming message reference
    private TextBlock? _currentAiStreamingTextBlock;
    private string _currentStreamingResponseText = string.Empty;
    private Panel? _currentAiCardContentStack;
    private FrameworkElement? _currentAiLoadingIndicator;
    private Grid? _currentAiActionToolbar;
    private string? _currentAiUserPrompt;
    private FrameworkElement? _currentAiResponseContainer;

    // Active tool cards and permission prompts
    private readonly Dictionary<string, AiToolActivityCard> _activeToolCards = new();
    private TaskCompletionSource<string>? _pendingPermissionTcs;
    private AiPermissionCard? _currentPermissionCard;
    private AcpPermissionPopupWindow? _activePermissionPopup;

    public string CurrentBackendId
    {
        get
        {
            if (!string.IsNullOrEmpty(_currentConversationId))
            {
                var entity = _activeConversations.FirstOrDefault(c => c.Id == _currentConversationId)
                    ?? _deletedConversations.FirstOrDefault(c => c.Id == _currentConversationId);
                if (entity != null) return entity.BackendId;
            }
            return _stagedNewChatBackendId;
        }
    }

    public AiAgentMonitorView()
    {
        InitializeComponent();

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _searchDebounceTimer.Tick += (s, e) =>
        {
            _searchDebounceTimer.Stop();
            RenderSidebarConversations();
        };

        Loaded += async (s, e) =>
        {
            EnsureRepository();
            await LoadSavedConversationsAsync().ConfigureAwait(true);
            UpdateBackendSelectorUI();
            DesiredHeightChanged?.Invoke(GetDesiredHeight());
        };
    }

    public void Initialize(
        IAgentStateManager stateManager,
        IOllamaServerManager? ollamaManager = null,
        IAiAssistantService? aiAssistantService = null,
        IAiConversationRepository? conversationRepository = null)
    {
        _stateManager = stateManager;
        _stateManager.StateUpdated += OnStateUpdated;

        _ollamaManager = ollamaManager;
        if (_ollamaManager != null)
        {
            _ollamaManager.StatusChanged += OnOllamaStatusChanged;
        }

        _aiAssistantService = aiAssistantService;
        _conversationRepository = conversationRepository ?? _aiAssistantService?.ConversationRepository;

        if (_aiAssistantService != null)
        {
            _aiAssistantService.GenerationStarted += OnAiGenerationStarted;
            _aiAssistantService.TokenReceived += OnAiTokenReceived;
            _aiAssistantService.GenerationCompleted += OnAiGenerationCompleted;
            _aiAssistantService.GenerationFailed += OnAiGenerationFailed;
            _aiAssistantService.ToolActivityUpdated += OnToolActivityUpdated;
            _aiAssistantService.WorkingStateChanged += OnWorkingStateChanged;
            _aiAssistantService.PermissionRequested += OnPermissionRequestedAsync;
            _aiAssistantService.ClarificationRequested += OnClarificationRequested;

            var agp = _aiAssistantService.BackendRegistry?.GetProvider("antigravity-acp");
            if (agp != null) agp.StatusChanged += OnBackendProviderStatusChanged;

            var qp = _aiAssistantService.BackendRegistry?.GetProvider("ollama-qwen");
            if (qp != null) qp.StatusChanged += OnBackendProviderStatusChanged;
        }

        UpdateAntigravityDropdownUI(_stateManager.AntigravitySession, _stateManager.AntigravityIdeSession);
        UpdateBackendSelectorUI();
    }

    public void SetConversationRepository(IAiConversationRepository repository)
    {
        _conversationRepository = repository;
    }

    private void EnsureRepository()
    {
        if (_conversationRepository != null) return;
        if (_aiAssistantService?.ConversationRepository != null)
        {
            _conversationRepository = _aiAssistantService.ConversationRepository;
            return;
        }

        try
        {
            string storageDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ORBIT");
            if (!Directory.Exists(storageDir)) Directory.CreateDirectory(storageDir);
            string dbPath = System.IO.Path.Combine(storageDir, "ai_conversations.db");
            var defaultRepo = new SqliteAiConversationRepository(dbPath);
            _ = defaultRepo.InitializeAsync();
            _conversationRepository = defaultRepo;
        }
        catch { }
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

    public async Task LoadSavedConversationsAsync()
    {
        await RefreshConversationListAsync().ConfigureAwait(true);

        if (!string.IsNullOrEmpty(_currentConversationId))
        {
            var curr = _activeConversations.FirstOrDefault(c => c.Id == _currentConversationId);
            if (curr != null)
            {
                await SelectSessionAsync(curr.Id).ConfigureAwait(true);
                return;
            }
        }

        if (_activeConversations.Count > 0)
        {
            await SelectSessionAsync(_activeConversations[0].Id).ConfigureAwait(true);
        }
        else
        {
            OnNewChatClicked(null, null);
        }
    }

    public async Task RefreshConversationListAsync()
    {
        EnsureRepository();
        if (_conversationRepository == null) return;

        try
        {
            if (_isTrashView)
            {
                var deleted = await _conversationRepository.GetDeletedConversationsAsync(limit: 100).ConfigureAwait(true);
                _deletedConversations = deleted.ToList();
            }
            else
            {
                var desktopConvs = await _conversationRepository.GetDesktopConversationsAsync(limit: 100).ConfigureAwait(true);
                var mobileConvs = await _conversationRepository.GetMobileConversationsAsync(limit: 50).ConfigureAwait(true);
                _activeConversations = desktopConvs.Concat(mobileConvs).ToList();
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to refresh conversation list: {ex.Message}");
        }

        RenderSidebarConversations();
    }

    private void RenderSidebarConversations()
    {
        SessionHistoryContainer.Children.Clear();

        var sourceList = _isTrashView ? _deletedConversations : _activeConversations;

        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            string q = _searchQuery.Trim();
            sourceList = sourceList.Where(c => c.Title.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (sourceList.Count == 0)
        {
            if (_isTrashView)
            {
                PanelEmptySessions.Visibility = Visibility.Collapsed;
                PanelEmptySearch.Visibility = Visibility.Collapsed;
                PanelEmptyTrash.Visibility = Visibility.Visible;
            }
            else if (!string.IsNullOrWhiteSpace(_searchQuery))
            {
                PanelEmptySessions.Visibility = Visibility.Collapsed;
                PanelEmptySearch.Visibility = Visibility.Visible;
                PanelEmptyTrash.Visibility = Visibility.Collapsed;
            }
            else
            {
                PanelEmptySessions.Visibility = Visibility.Visible;
                PanelEmptySearch.Visibility = Visibility.Collapsed;
                PanelEmptyTrash.Visibility = Visibility.Collapsed;
            }
            return;
        }

        PanelEmptySessions.Visibility = Visibility.Collapsed;
        PanelEmptySearch.Visibility = Visibility.Collapsed;
        PanelEmptyTrash.Visibility = Visibility.Collapsed;

        if (_isTrashView)
        {
            foreach (var session in sourceList)
            {
                SessionHistoryContainer.Children.Add(CreateSessionSidebarButton(session));
            }
            return;
        }

        // Grouping: Mobile Chats, Pinned, Today, Yesterday, Previous 7 Days, Older
        var mobileChats = sourceList.Where(s => string.Equals(s.Origin, "Mobile", StringComparison.OrdinalIgnoreCase)).ToList();
        var desktopChats = sourceList.Where(s => !string.Equals(s.Origin, "Mobile", StringComparison.OrdinalIgnoreCase)).ToList();

        if (mobileChats.Count > 0)
        {
            AddSectionHeader("MOBILE CHATS");
            foreach (var session in mobileChats) SessionHistoryContainer.Children.Add(CreateSessionSidebarButton(session));
        }

        var pinned = desktopChats.Where(s => s.IsPinned).ToList();
        var unpinned = desktopChats.Where(s => !s.IsPinned).ToList();

        DateTime today = DateTime.Today;
        DateTime yesterday = today.AddDays(-1);
        DateTime sevenDaysAgo = today.AddDays(-7);

        var todaySessions = unpinned.Where(s => s.UpdatedAtUtc.ToLocalTime().Date == today).ToList();
        var yesterdaySessions = unpinned.Where(s => s.UpdatedAtUtc.ToLocalTime().Date == yesterday).ToList();
        var prev7DaysSessions = unpinned.Where(s => s.UpdatedAtUtc.ToLocalTime().Date >= sevenDaysAgo && s.UpdatedAtUtc.ToLocalTime().Date < yesterday).ToList();
        var olderSessions = unpinned.Where(s => s.UpdatedAtUtc.ToLocalTime().Date < sevenDaysAgo).ToList();

        if (pinned.Count > 0)
        {
            AddSectionHeader("PINNED");
            foreach (var session in pinned) SessionHistoryContainer.Children.Add(CreateSessionSidebarButton(session));
        }

        if (todaySessions.Count > 0)
        {
            AddSectionHeader("TODAY");
            foreach (var session in todaySessions) SessionHistoryContainer.Children.Add(CreateSessionSidebarButton(session));
        }

        if (yesterdaySessions.Count > 0)
        {
            AddSectionHeader("YESTERDAY");
            foreach (var session in yesterdaySessions) SessionHistoryContainer.Children.Add(CreateSessionSidebarButton(session));
        }

        if (prev7DaysSessions.Count > 0)
        {
            AddSectionHeader("PREVIOUS 7 DAYS");
            foreach (var session in prev7DaysSessions) SessionHistoryContainer.Children.Add(CreateSessionSidebarButton(session));
        }

        if (olderSessions.Count > 0)
        {
            AddSectionHeader("OLDER");
            foreach (var session in olderSessions) SessionHistoryContainer.Children.Add(CreateSessionSidebarButton(session));
        }
    }

    private void AddSectionHeader(string title)
    {
        var txt = new TextBlock
        {
            Text = title,
            FontSize = 9,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8A8494")),
            Margin = new Thickness(6, 8, 0, 3),
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        SessionHistoryContainer.Children.Add(txt);
    }

    private FrameworkElement CreateSessionSidebarButton(AiConversationEntity session)
    {
        bool isSelected = _currentConversationId == session.Id;

        var bdr = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = isSelected
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#383144"))
                : Brushes.Transparent,
            BorderBrush = isSelected
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7B2CBF"))
                : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 5, 4, 5),
            Margin = new Thickness(0, 1, 4, 1),
            Cursor = Cursors.Hand
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        bool isAg = session.BackendId == "antigravity-acp";
        var icon = new Path
        {
            Data = isAg ? AntigravityIconGeometry : QwenIconGeometry,
            Fill = isSelected
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D0BCFF"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8")),
            Width = 11,
            Height = 11,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 6, 0)
        };
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (session.Origin.Equals("Mobile", StringComparison.OrdinalIgnoreCase))
        {
            var phonePath = new Path
            {
                Data = Geometry.Parse("M17,19H7V5H17M17,1H7C5.9,1 5,1.9 5,3V21C5,22.1 5.9,23 7,23H17C18.1,23 19,22.1 19,21V3C19,1.9 18.1,1 17,1Z"),
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#34D399")),
                Width = 8,
                Height = 8,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = "Mobile Conversation"
            };
            titleStack.Children.Add(phonePath);
        }

        if (session.IsPinned)
        {
            var pinPath = new Path
            {
                Data = Geometry.Parse("M16,12V4H17V2H7V4H8V12L6,14V16H11.2V22H12.8V16H18V14L16,12Z"),
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D0BCFF")),
                Width = 9,
                Height = 9,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            };
            titleStack.Children.Add(pinPath);
        }

        var text = new TextBlock
        {
            Text = session.Title,
            FontSize = 11,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = isSelected
                ? Brushes.White
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#CAC4D0")),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 120,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center
        };
        titleStack.Children.Add(text);
        Grid.SetColumn(titleStack, 1);
        grid.Children.Add(titleStack);

        var btnActions = new Button
        {
            Width = 20,
            Height = 20,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = "Conversation actions",
            Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed
        };
        var btnActionsPath = new Path
        {
            Data = Geometry.Parse("M12,16A2,2 0 0,1 14,18A2,2 0 0,1 12,20A2,2 0 0,1 10,18A2,2 0 0,1 12,16M12,10A2,2 0 0,1 14,12A2,2 0 0,1 12,14A2,2 0 0,1 10,12A2,2 0 0,1 12,10M12,4A2,2 0 0,1 14,6A2,2 0 0,1 12,8A2,2 0 0,1 10,6A2,2 0 0,1 12,4Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8")),
            Width = 10,
            Height = 10,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        btnActions.Content = btnActionsPath;
        Grid.SetColumn(btnActions, 2);
        grid.Children.Add(btnActions);

        bdr.MouseEnter += (s, e) =>
        {
            if (_currentConversationId != session.Id)
            {
                bdr.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2B2636"));
            }
            btnActions.Visibility = Visibility.Visible;
        };
        bdr.MouseLeave += (s, e) =>
        {
            if (_currentConversationId != session.Id)
            {
                bdr.Background = Brushes.Transparent;
                btnActions.Visibility = Visibility.Collapsed;
            }
        };

        bdr.MouseLeftButtonDown += async (s, e) =>
        {
            e.Handled = true;
            if (_currentConversationId != session.Id)
            {
                await SelectSessionAsync(session.Id).ConfigureAwait(true);
            }
        };

        var contextMenu = BuildConversationContextMenu(session);
        bdr.ContextMenu = contextMenu;
        btnActions.Click += (s, e) =>
        {
            e.Handled = true;
            contextMenu.PlacementTarget = btnActions;
            contextMenu.IsOpen = true;
        };

        bdr.Child = grid;
        return bdr;
    }

    private ContextMenu BuildConversationContextMenu(AiConversationEntity session)
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenuStyle")
        };

        if (!_isTrashView)
        {
            var miPin = new MenuItem
            {
                Header = session.IsPinned ? "Unpin chat" : "Pin chat",
                Style = (Style)FindResource("DarkMenuItemStyle")
            };
            miPin.Click += async (s, e) =>
            {
                EnsureRepository();
                if (_conversationRepository != null)
                {
                    await _conversationRepository.SetConversationPinnedAsync(session.Id, !session.IsPinned).ConfigureAwait(true);
                    await RefreshConversationListAsync().ConfigureAwait(true);
                }
            };
            menu.Items.Add(miPin);

            var miRename = new MenuItem
            {
                Header = "Rename",
                Style = (Style)FindResource("DarkMenuItemStyle")
            };
            miRename.Click += (s, e) =>
            {
                OpenRenameModal(session.Id, session.Title);
            };
            menu.Items.Add(miRename);

            var miDelete = new MenuItem
            {
                Header = "Delete",
                Style = (Style)FindResource("DarkMenuItemStyle")
            };
            miDelete.Click += async (s, e) =>
            {
                EnsureRepository();
                if (_conversationRepository != null)
                {
                    if (_currentConversationId == session.Id)
                    {
                        _aiAssistantService?.CancelActiveGeneration();
                        OnNewChatClicked(null, null);
                    }
                    await _conversationRepository.SoftDeleteConversationAsync(session.Id).ConfigureAwait(true);
                    await RefreshConversationListAsync().ConfigureAwait(true);
                }
            };
            menu.Items.Add(miDelete);
        }
        else
        {
            var miRestore = new MenuItem
            {
                Header = "Restore chat",
                Style = (Style)FindResource("DarkMenuItemStyle")
            };
            miRestore.Click += async (s, e) =>
            {
                EnsureRepository();
                if (_conversationRepository != null)
                {
                    await _conversationRepository.RestoreConversationAsync(session.Id).ConfigureAwait(true);
                    await RefreshConversationListAsync().ConfigureAwait(true);
                }
            };
            menu.Items.Add(miRestore);

            var miHardDelete = new MenuItem
            {
                Header = "Delete permanently",
                Style = (Style)FindResource("DarkMenuItemStyle")
            };
            miHardDelete.Click += (s, e) =>
            {
                OpenPermanentDeleteModal(session.Id);
            };
            menu.Items.Add(miHardDelete);
        }

        return menu;
    }

    public async Task SelectSessionAsync(string conversationId)
    {
        int token = Interlocked.Increment(ref _selectionLoadSeq);
        StopCurrentLoadingIndicator();
        _currentConversationId = conversationId;
        _aiAssistantService?.SetActiveConversation(conversationId);

        RenderSidebarConversations();
        UpdateBackendSelectorUI();

        MessagesContainer.Children.Clear();
        _activeToolCards.Clear();

        EnsureRepository();
        if (_conversationRepository == null) return;

        try
        {
            var messages = await _conversationRepository.GetMessagesAsync(conversationId).ConfigureAwait(true);
            if (token != _selectionLoadSeq) return;

            string? lastUserMsg = null;
            foreach (var msg in messages)
            {
                if (token != _selectionLoadSeq) return;

                if (msg.Role == "user")
                {
                    lastUserMsg = msg.Content;
                    RenderUserMessageBubble(msg.Content);
                }
                else
                {
                    try
                    {
                        var toolActivities = await _conversationRepository.GetToolActivitiesAsync(msg.Id).ConfigureAwait(true);
                        if (token != _selectionLoadSeq) return;

                        foreach (var tool in toolActivities)
                        {
                            var card = new AiToolActivityCard(
                                tool.ToolCallId,
                                tool.ToolName,
                                tool.Description,
                                tool.Status,
                                tool.ArgumentsSummary
                            );
                            _activeToolCards[tool.ToolCallId] = card;
                            MessagesContainer.Children.Add(card);
                        }
                    }
                    catch { }

                    RenderAiResponseBubble(
                        msg.Content,
                        isStreaming: false,
                        timestamp: msg.TimestampUtc.ToLocalTime().ToString("h:mm tt"),
                        previousUserPrompt: lastUserMsg
                    );

                    if (msg.GenerationStatus == AiGenerationStatus.Interrupted)
                    {
                        RenderInterruptedIndicator();
                    }
                    else if (msg.GenerationStatus == AiGenerationStatus.Failed)
                    {
                        RenderFailedIndicator(msg.MetadataJson);
                    }
                }
            }

            ScrollChatToBottom();
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to load messages for conversation '{conversationId}': {ex.Message}");
        }
    }

    private void RenderInterruptedIndicator()
    {
        var badge = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2E201B")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(36, 2, 8, 6),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new Path
        {
            Data = Geometry.Parse("M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M13,17 H11 V15 H13 V17 Z M13,13 H11 V7 H13 V13 Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B")),
            Width = 11,
            Height = 11,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };
        var txt = new TextBlock
        {
            Text = "Generation interrupted",
            FontSize = 9.5,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FBBF24")),
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        sp.Children.Add(icon);
        sp.Children.Add(txt);
        badge.Child = sp;
        MessagesContainer.Children.Add(badge);
    }

    private void RenderFailedIndicator(string? metadataJson)
    {
        string errDetail = "Generation failed";
        if (!string.IsNullOrEmpty(metadataJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(metadataJson);
                if (doc.RootElement.TryGetProperty("error", out var eProp))
                {
                    errDetail = eProp.GetString() ?? errDetail;
                }
            }
            catch { }
        }

        var badge = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2E191E")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(36, 2, 8, 6),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new Path
        {
            Data = Geometry.Parse("M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M13,17 H11 V15 H13 V17 Z M13,13 H11 V7 H13 V13 Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444")),
            Width = 11,
            Height = 11,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };
        var txt = new TextBlock
        {
            Text = errDetail,
            FontSize = 9.5,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F87171")),
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 300
        };
        sp.Children.Add(icon);
        sp.Children.Add(txt);
        badge.Child = sp;
        MessagesContainer.Children.Add(badge);
    }

    private void OnNewChatClicked(object? sender, RoutedEventArgs? e)
    {
        StopCurrentLoadingIndicator();
        _currentConversationId = null;
        _aiAssistantService?.SetActiveConversation(null);
        _activeToolCards.Clear();
        _currentAiResponseContainer = null;
        MessagesContainer.Children.Clear();
        RenderSidebarConversations();
        UpdateBackendSelectorUI();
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

    private void OnSearchConversationsTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = TxtSearchConversations.Text;
        bool hasText = !string.IsNullOrWhiteSpace(_searchQuery);
        TxtSearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        BtnClearSearch.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void OnClearSearchClicked(object sender, RoutedEventArgs e)
    {
        TxtSearchConversations.Text = string.Empty;
        _searchQuery = string.Empty;
        TxtSearchPlaceholder.Visibility = Visibility.Visible;
        BtnClearSearch.Visibility = Visibility.Collapsed;
        RenderSidebarConversations();
    }

    private async void OnToggleTrashClicked(object sender, RoutedEventArgs e)
    {
        _isTrashView = !_isTrashView;
        TxtSidebarHeader.Text = _isTrashView ? "DELETED CHATS" : "RECENT CHATS";
        BtnToggleTrash.ToolTip = _isTrashView ? "Back to active chats" : "View deleted chats";

        var txtLabel = BtnToggleTrash.Template?.FindName("TxtTrashLabel", BtnToggleTrash) as TextBlock;
        if (txtLabel != null) txtLabel.Text = _isTrashView ? "Back" : "Trash";

        await RefreshConversationListAsync().ConfigureAwait(true);
    }

    private void OpenRenameModal(string conversationId, string currentTitle)
    {
        _pendingActionConversationId = conversationId;
        TxtRenameTitle.Text = currentTitle;
        CardDeleteModal.Visibility = Visibility.Collapsed;
        CardRenameModal.Visibility = Visibility.Visible;
        OverlayModal.Visibility = Visibility.Visible;
        TxtRenameTitle.Focus();
        TxtRenameTitle.SelectAll();
    }

    private void OnCancelRenameClicked(object sender, RoutedEventArgs e)
    {
        OverlayModal.Visibility = Visibility.Collapsed;
        CardRenameModal.Visibility = Visibility.Collapsed;
        _pendingActionConversationId = null;
    }

    private async void OnSaveRenameClicked(object sender, RoutedEventArgs e)
    {
        string newTitle = TxtRenameTitle.Text.Trim();
        if (!string.IsNullOrEmpty(newTitle) && !string.IsNullOrEmpty(_pendingActionConversationId))
        {
            EnsureRepository();
            if (_conversationRepository != null)
            {
                await _conversationRepository.UpdateConversationTitleAsync(_pendingActionConversationId, newTitle).ConfigureAwait(true);
                await RefreshConversationListAsync().ConfigureAwait(true);
            }
        }
        OverlayModal.Visibility = Visibility.Collapsed;
        CardRenameModal.Visibility = Visibility.Collapsed;
        _pendingActionConversationId = null;
    }

    private void OnRenameTitleKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnSaveRenameClicked(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            OnCancelRenameClicked(sender, e);
        }
    }

    private void OpenPermanentDeleteModal(string conversationId)
    {
        _pendingActionConversationId = conversationId;
        CardRenameModal.Visibility = Visibility.Collapsed;
        CardDeleteModal.Visibility = Visibility.Visible;
        OverlayModal.Visibility = Visibility.Visible;
    }

    private void OnCancelDeleteClicked(object sender, RoutedEventArgs e)
    {
        OverlayModal.Visibility = Visibility.Collapsed;
        CardDeleteModal.Visibility = Visibility.Collapsed;
        _pendingActionConversationId = null;
    }

    private async void OnConfirmPermanentDeleteClicked(object sender, RoutedEventArgs e)
    {
        string? targetId = _pendingActionConversationId;
        OverlayModal.Visibility = Visibility.Collapsed;
        CardDeleteModal.Visibility = Visibility.Collapsed;
        _pendingActionConversationId = null;

        if (!string.IsNullOrEmpty(targetId))
        {
            EnsureRepository();
            if (_conversationRepository != null)
            {
                if (_currentConversationId == targetId)
                {
                    _aiAssistantService?.CancelActiveGeneration();
                    OnNewChatClicked(null, null);
                }

                if (_aiAssistantService?.BackendRegistry?.GetProvider("antigravity-acp") is Orbit.Services.Ai.Providers.AntigravityAcpBackendProvider acp)
                {
                    _ = acp.CloseConversationSessionAsync(targetId);
                }

                await _conversationRepository.HardDeleteConversationAsync(targetId).ConfigureAwait(true);
                await RefreshConversationListAsync().ConfigureAwait(true);
            }
        }
    }

    private void OnOverlayModalBackgroundMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == OverlayModal)
        {
            OverlayModal.Visibility = Visibility.Collapsed;
            CardRenameModal.Visibility = Visibility.Collapsed;
            CardDeleteModal.Visibility = Visibility.Collapsed;
            _pendingActionConversationId = null;
        }
    }

    #endregion

    #region Backend Selector & Status

    private void OnBackendSelectorClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        UpdateBackendSelectorMenuUI();
        PopupBackendSelector.IsOpen = !PopupBackendSelector.IsOpen;
    }

    private void OnSelectQwenBackendClicked(object sender, RoutedEventArgs e)
    {
        PopupBackendSelector.IsOpen = false;
        SetCurrentBackend("ollama-qwen");
    }

    private void OnSelectAntigravityBackendClicked(object sender, RoutedEventArgs e)
    {
        PopupBackendSelector.IsOpen = false;
        SetCurrentBackend("antigravity-acp");
    }

    public void SetCurrentBackend(string backendId)
    {
        if (!string.IsNullOrEmpty(_currentConversationId))
        {
            EnsureRepository();
            if (_conversationRepository != null)
            {
                _ = _conversationRepository.UpdateConversationBackendAsync(_currentConversationId, backendId);
            }

            var entity = _activeConversations.FirstOrDefault(c => c.Id == _currentConversationId);
            if (entity != null)
            {
                int idx = _activeConversations.IndexOf(entity);
                _activeConversations[idx] = entity with { BackendId = backendId };
            }
            RenderSidebarConversations();
        }
        else
        {
            _stagedNewChatBackendId = backendId;
        }

        UpdateBackendSelectorUI();
    }

    private void UpdateBackendSelectorUI()
    {
        string backend = CurrentBackendId;
        bool isAg = backend == "antigravity-acp";

        TxtModelName.Text = isAg ? "Google Antigravity" : "Local Qwen (Ollama)";
        TxtInputPlaceholder.Text = isAg ? "Message Antigravity..." : "Message Qwen...";

        if (TxtPanelTitle != null)
        {
            TxtPanelTitle.Text = isAg ? "AI Assistant (Antigravity)" : "AI Assistant (Qwen)";
        }
        if (TxtPanelSubtitle != null)
        {
            TxtPanelSubtitle.Text = isAg ? "Google Antigravity Agent" : "Your local AI companion";
        }

        var icon = IconBackend;
        if (icon != null)
        {
            icon.Data = isAg ? AntigravityIconGeometry : QwenIconGeometry;
        }

        if (isAg)
        {
            var agProvider = _aiAssistantService?.BackendRegistry?.GetProvider("antigravity-acp");
            var st = agProvider?.GetStatus();
            if (st == null || st.State == AiBackendState.Uninitialized)
            {
                // Trigger health check in background if uninitialized
                _ = Task.Run(async () =>
                {
                    if (agProvider != null)
                    {
                        await agProvider.CheckHealthAsync().ConfigureAwait(false);
                    }
                });
                DotBackendStatus.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B"));
                TxtBackendStatusText.Text = "Starting (ACP)...";
            }
            else
            {
                switch (st.State)
                {
                    case AiBackendState.Ready:
                        DotBackendStatus.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
                        TxtBackendStatusText.Text = "Ready (ACP)";
                        break;
                    case AiBackendState.Initializing:
                        DotBackendStatus.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B"));
                        TxtBackendStatusText.Text = "Starting (ACP)...";
                        break;
                    default:
                        DotBackendStatus.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444"));
                        TxtBackendStatusText.Text = st.State == AiBackendState.Error ? "Error" : "Offline";
                        break;
                }
            }
        }
        else
        {
            bool running = _ollamaManager?.Status == OllamaServerStatus.Running;
            DotBackendStatus.Fill = running
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444"));
            TxtBackendStatusText.Text = running ? "Ready (Local)" : "Offline";
        }

        UpdateBackendSelectorMenuUI();
    }

    private void UpdateBackendSelectorMenuUI()
    {
        bool isAg = CurrentBackendId == "antigravity-acp";
        IconQwenActiveCheck.Visibility = !isAg ? Visibility.Visible : Visibility.Collapsed;
        IconAntigravityActiveCheck.Visibility = isAg ? Visibility.Visible : Visibility.Collapsed;

        bool qwenRunning = _ollamaManager?.Status == OllamaServerStatus.Running;
        TxtQwenStatusDesc.Text = qwenRunning ? "Running (localhost:11434)" : "Server Offline";
        TxtQwenStatusDesc.Foreground = qwenRunning
            ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"))
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8"));

        var agProvider = _aiAssistantService?.BackendRegistry?.GetProvider("antigravity-acp");
        var st = agProvider?.GetStatus();
        bool agReady = st?.State == AiBackendState.Ready;
        bool agStarting = st?.State == AiBackendState.Initializing;

        if (agReady)
        {
            TxtAntigravityStatusDesc.Text = "Ready (agy stdio)";
            TxtAntigravityStatusDesc.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
        }
        else if (agStarting)
        {
            TxtAntigravityStatusDesc.Text = "Starting ACP...";
            TxtAntigravityStatusDesc.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B"));
        }
        else
        {
            TxtAntigravityStatusDesc.Text = "CLI Offline / Not Initialized";
            TxtAntigravityStatusDesc.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8"));
        }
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
                iconAction.Data = Geometry.Parse("M7,10 L12,15 L17,10 Z");
                iconAction.Visibility = Visibility.Visible;
            }
            BtnAntigravityDropdown.ToolTip = "Switch between active Antigravity applications";
        }
        else if (ideRunning)
        {
            if (txtLabel != null) txtLabel.Text = "Antigravity IDE Open";
            if (iconAction != null)
            {
                iconAction.Data = Geometry.Parse("M19,19 H5 V5 H12 V3 H5 C3.89,3 3,3.9 3,5 V19 C3,20.1 3.89,21 5,21 H19 C20.1,21 21,20.1 21,19 V12 H19 V19 Z M14,3 V5 H17.59 L7.76,14.83 L9.17,16.24 L19,6.41 V10 H21 V3 H14 Z");
                iconAction.Visibility = Visibility.Visible;
            }
            BtnAntigravityDropdown.ToolTip = "Switch to Antigravity IDE";
        }
        else if (agRunning)
        {
            if (txtLabel != null) txtLabel.Text = "Antigravity Open";
            if (iconAction != null)
            {
                iconAction.Data = Geometry.Parse("M19,19 H5 V5 H12 V3 H5 C3.89,3 3,3.9 3,5 V19 C3,20.1 3.89,21 5,21 H19 C20.1,21 21,20.1 21,19 V12 H19 V19 Z M14,3 V5 H17.59 L7.76,14.83 L9.17,16.24 L19,6.41 V10 H21 V3 H14 Z");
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

    #region AI Messaging & Flow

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
                int caret = TxtChatInput.CaretIndex;
                TxtChatInput.SelectedText = Environment.NewLine;
                TxtChatInput.CaretIndex = caret + Environment.NewLine.Length;
                e.Handled = true;
            }
            else
            {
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

    private void SendMessage(string? retryPrompt = null)
    {
        if (_aiAssistantService != null && _aiAssistantService.IsGenerating)
        {
            _aiAssistantService.CancelActiveGeneration();
            StopCurrentLoadingIndicator();
            _currentPermissionCard?.MarkDenied("Cancelled by user.");
            _activePermissionPopup?.DismissWithoutDecision();
            _activePermissionPopup = null;
            _pendingPermissionTcs?.TrySetResult("deny");
            _pendingPermissionTcs = null;
            _currentPermissionCard = null;
            _currentAiResponseContainer = null;
            UpdateSendButtonState(isGenerating: false);
            return;
        }

        string text = retryPrompt ?? TxtChatInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        if (retryPrompt == null)
        {
            TxtChatInput.Text = string.Empty;
        }

        string backendId = CurrentBackendId;
        string activeConvId = _currentConversationId ?? Guid.NewGuid().ToString("N");
        bool isNewConv = string.IsNullOrEmpty(_currentConversationId);
        _currentConversationId = activeConvId;

        // 2. Add User Message if not a retry
        if (retryPrompt == null)
        {
            RenderUserMessageBubble(text);
        }

        // 3. Prepare AI streaming bubble
        _currentAiStreamingTextBlock = null;
        _currentStreamingResponseText = string.Empty;
        _currentAiCardContentStack = null;
        _currentAiLoadingIndicator = null;
        _currentAiActionToolbar = null;
        _currentAiResponseContainer = null;
        _currentAiUserPrompt = text;

        RenderAiResponseBubble(string.Empty, isStreaming: true, previousUserPrompt: text);

        // 4. Dispatch to AI service with conversation-bound backend and SQLite persistence
        _ = Task.Run(async () =>
        {
            try
            {
                EnsureRepository();
                if (isNewConv && _conversationRepository != null)
                {
                    var created = await _conversationRepository.CreateConversationAsync(new AiConversationEntity(
                        activeConvId,
                        GenerateTitleFromPrompt(text),
                        backendId,
                        null,
                        DateTime.UtcNow,
                        DateTime.UtcNow,
                        Origin: "Desktop"
                    )).ConfigureAwait(false);

                    _activeConversations.Insert(0, created);
                    _ = Dispatcher.InvokeAsync(RenderSidebarConversations);
                }

                if (_aiAssistantService != null)
                {
                    await _aiAssistantService.ProcessVoiceTranscriptionAsync(
                        text,
                        preferredBackendId: backendId,
                        conversationId: activeConvId
                    ).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(400);
                    Dispatcher.Invoke(() =>
                    {
                        OnAiGenerationStarted();
                        string mock = $"I received your query: \"{text}\". Backend '{backendId}' is standing by.";
                        OnAiTokenReceived(mock);
                        OnAiGenerationCompleted(mock);
                    });
                }
            }
            catch (Exception ex)
            {
                OrbitLogger.Error(LogCategory, $"AI execution failed: {ex.Message}", ex);
                Dispatcher.Invoke(() => OnAiGenerationFailed($"Error: {ex.Message}"));
            }
        });
    }

    private void RegenerateResponse(string userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt)) return;
        SendMessage(retryPrompt: userPrompt);
    }

    private void RenderUserMessageBubble(string message)
    {
        var container = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(2, 6, 8, 6)
        };
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var bubbleBorder = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E8DEF8")),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14, 8, 14, 8),
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Right,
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
        Grid.SetColumn(bubbleBorder, 0);
        container.Children.Add(bubbleBorder);

        var avatarBorder = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2E2838")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#483F57")),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8, 4, 0, 0),
            VerticalAlignment = VerticalAlignment.Top
        };

        var avatarPath = new Path
        {
            Data = Geometry.Parse("M12,12 C14.21,12 16,10.21 16,8 C16,5.79 14.21,4 12,4 C9.79,4 8,5.79 8,8 C8,10.21 9.79,12 12,12 Z M12,14 C9.33,14 4,15.34 4,18 V20 H20 V18 C20,15.34 14.67,14 12,14 Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#CAC4D0")),
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        avatarBorder.Child = avatarPath;
        Grid.SetColumn(avatarBorder, 1);
        container.Children.Add(avatarBorder);

        MessagesContainer.Children.Add(container);

        ScrollChatToBottom();
    }

    private FrameworkElement CreateLottieLoadingIndicator()
    {
        var container = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 4)
        };

        var lottieView = new LottieSharp.WPF.LottieAnimationView
        {
            Width = 26,
            Height = 26,
            AutoPlay = true,
            RepeatCount = -1,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        string localAsset = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "loading.json");
        if (System.IO.File.Exists(localAsset))
        {
            lottieView.FileName = localAsset;
        }
        else
        {
            try
            {
                lottieView.ResourcePath = "pack://application:,,,/Assets/loading.json";
            }
            catch { }
        }

        var txtWorking = new TextBlock
        {
            Text = "Working...",
            FontSize = 11,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D0BCFF")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };

        container.Children.Add(lottieView);
        container.Children.Add(txtWorking);
        return container;
    }

    private void StopCurrentLoadingIndicator()
    {
        if (_currentAiLoadingIndicator != null)
        {
            _currentAiLoadingIndicator.Visibility = Visibility.Collapsed;
            if (_currentAiLoadingIndicator is StackPanel sp && sp.Children.Count > 0 && sp.Children[0] is LottieSharp.WPF.LottieAnimationView lottie)
            {
                try { lottie.StopAnimation(); } catch { }
            }
            _currentAiLoadingIndicator = null;
        }
    }

    private void RenderAiResponseBubble(string initialText, bool isStreaming, string? timestamp = null, string? previousUserPrompt = null)
    {
        var container = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(2, 6, 8, 6)
        };
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        bool isAg = CurrentBackendId == "antigravity-acp";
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
            Data = isAg ? AntigravityIconGeometry : QwenIconGeometry,
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D0BCFF")),
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        avatarBorder.Child = sparklePath;
        Grid.SetColumn(avatarBorder, 0);
        container.Children.Add(avatarBorder);

        var cardBorder = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#25212D")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3A3345")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14, 12, 14, 10),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxWidth = 520
        };
        Grid.SetColumn(cardBorder, 1);

        var cardContentStack = new StackPanel();

        // Lottie Loading Animation Indicator (lavender/purple accent)
        var loadingContainer = CreateLottieLoadingIndicator();
        loadingContainer.Visibility = isStreaming ? Visibility.Visible : Visibility.Collapsed;
        cardContentStack.Children.Add(loadingContainer);

        // Streaming text placeholder OR full rich markdown render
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

        if (!isStreaming)
        {
            var markdownPanel = MarkdownRenderer.RenderMarkdown(initialText);
            cardContentStack.Children.Add(markdownPanel);
        }
        else
        {
            cardContentStack.Children.Add(textBlock);
        }

        // Action Toolbar: Copy to clipboard + Regenerate + Timestamp
        var actionToolbar = new Grid
        {
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = isStreaming ? Visibility.Collapsed : Visibility.Visible
        };
        actionToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var buttonStack = new StackPanel { Orientation = Orientation.Horizontal };

        // 1. Copy button with feedback
        var btnCopy = new Button
        {
            Style = (Style)Resources["MessageActionBtnStyle"],
            ToolTip = "Copy response"
        };

        var copyPath = new Path
        {
            Data = Geometry.Parse("M16,1 H4 C2.9,1 2,1.9 2,3 V17 H4 V3 H16 V1 Z M19,5 H8 C6.9,5 6,5.9 6,7 V21 C6,22.1 6.9,23 8,23 H19 C20.1,23 21,22.1 21,21 V7 C21,5.9 20.1,5 19,5 Z M19,21 H8 V7 H19 V21 Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8")),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        btnCopy.Content = copyPath;

        btnCopy.Click += (s, e) =>
        {
            try
            {
                Clipboard.SetText(initialText);
                copyPath.Data = Geometry.Parse("M9,16.17 L4.83,12 L3.41,13.41 L9,19 L21,7 L19.59,5.59 Z");
                copyPath.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
                btnCopy.ToolTip = "Copied!";

                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                timer.Tick += (ts, te) =>
                {
                    timer.Stop();
                    copyPath.Data = Geometry.Parse("M16,1 H4 C2.9,1 2,1.9 2,3 V17 H4 V3 H16 V1 Z M19,5 H8 C6.9,5 6,5.9 6,7 V21 C6,22.1 6.9,23 8,23 H19 C20.1,23 21,22.1 21,21 V7 C21,5.9 20.1,5 19,5 Z M19,21 H8 V7 H19 V21 Z");
                    copyPath.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8"));
                    btnCopy.ToolTip = "Copy response";
                };
                timer.Start();
            }
            catch { }
        };
        buttonStack.Children.Add(btnCopy);

        // 2. Regenerate button
        if (!string.IsNullOrWhiteSpace(previousUserPrompt))
        {
            var btnRegen = new Button
            {
                Style = (Style)Resources["MessageActionBtnStyle"],
                ToolTip = "Regenerate response",
                Margin = new Thickness(4, 0, 0, 0)
            };
            var regenPath = new Path
            {
                Data = Geometry.Parse("M17.65,6.35 C16.2,4.9 14.21,4 12,4 C7.58,4 4.01,7.58 4.01,12 C4.01,16.42 7.58,20 12,20 C15.73,20 18.84,17.45 19.73,14 H17.65 C16.83,16.33 14.61,18 12,18 C8.69,18 6,15.31 6,12 C6,8.69 8.69,6 12,6 C13.66,6 15.14,6.69 16.22,7.78 L13,11 H20 V4 L17.65,6.35 Z"),
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8")),
                Width = 11,
                Height = 11,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            btnRegen.Content = regenPath;
            btnRegen.Click += (s, e) =>
            {
                if (_aiAssistantService != null && _aiAssistantService.IsGenerating) return;
                RegenerateResponse(previousUserPrompt);
            };
            buttonStack.Children.Add(btnRegen);
        }

        Grid.SetColumn(buttonStack, 0);
        actionToolbar.Children.Add(buttonStack);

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
            _currentAiResponseContainer = container;
            _currentAiStreamingTextBlock = textBlock;
            _currentStreamingResponseText = string.Empty;
            _currentAiCardContentStack = cardContentStack;
            _currentAiLoadingIndicator = loadingContainer;
            _currentAiActionToolbar = actionToolbar;
        }

        ScrollChatToBottom();
    }

    private void UpdateSendButtonState(bool isGenerating)
    {
        var icon = BtnSendMessage.Template?.FindName("IconSend", BtnSendMessage) as Path;
        if (isGenerating)
        {
            BtnSendMessage.ToolTip = "Stop generation";
            if (icon != null)
            {
                icon.Data = Geometry.Parse("M6,6 H18 V18 H6 Z");
                icon.Width = 12;
                icon.Height = 12;
            }
        }
        else
        {
            BtnSendMessage.ToolTip = "Send message";
            if (icon != null)
            {
                icon.Data = Geometry.Parse("M2.01,21 L23,12 L2.01,3 L2,10 L17,12 L2,14 Z");
                icon.Width = 14;
                icon.Height = 14;
            }
        }
    }

    private void OnAiGenerationStarted()
    {
        Dispatcher.Invoke(() =>
        {
            UpdateSendButtonState(isGenerating: true);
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
            StopCurrentLoadingIndicator();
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

    private void OnWorkingStateChanged(string state)
    {
        Dispatcher.Invoke(() =>
        {
            if (_currentAiLoadingIndicator is StackPanel sp && sp.Children.Count > 1 && sp.Children[1] is TextBlock tb)
            {
                tb.Text = state;
            }
        });
    }

    private void OnToolActivityUpdated(AiToolActivity activity)
    {
        Dispatcher.Invoke(() =>
        {
            if (_activeToolCards.TryGetValue(activity.ToolCallId, out var existingCard))
            {
                existingCard.UpdateStatus(activity.Status, activity.ArgumentsSummary);
            }
            else
            {
                var card = new AiToolActivityCard(activity.ToolCallId, activity.ToolName, activity.Description, activity.Status, activity.ArgumentsSummary);
                _activeToolCards[activity.ToolCallId] = card;

                if (_currentAiResponseContainer != null && MessagesContainer.Children.Contains(_currentAiResponseContainer))
                {
                    int idx = MessagesContainer.Children.IndexOf(_currentAiResponseContainer);
                    MessagesContainer.Children.Insert(idx, card);
                }
                else
                {
                    MessagesContainer.Children.Add(card);
                }
                ScrollChatToBottom();
            }
        });
    }

    private bool IsMonitorChatActivelyVisible()
    {
        if (!IsVisible) return false;
        var host = Window.GetWindow(this);
        return host is { IsVisible: true, ActualHeight: > 120, WindowState: not WindowState.Minimized };
    }

    private Task<string> OnPermissionRequestedAsync(AcpPermissionRequest request)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            _activePermissionPopup?.DismissWithoutDecision();
            _activePermissionPopup = null;

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingPermissionTcs = tcs;

            // When AI Monitor chat panel is collapsed/hidden (e.g. Copilot voice mode),
            // show a visible topmost approval popup with auto-deny countdown instead of
            // hiding the card inside MessagesContainer where it deadlocks silently.
            if (!IsMonitorChatActivelyVisible())
            {
                var popup = new AcpPermissionPopupWindow(request, optionId =>
                {
                    if (ReferenceEquals(_pendingPermissionTcs, tcs))
                    {
                        _pendingPermissionTcs = null;
                    }
                    _activePermissionPopup = null;
                    tcs.TrySetResult(optionId);
                });
                _activePermissionPopup = popup;
                popup.Show();
                return tcs.Task;
            }

            var card = new AiPermissionCard(request, optionId =>
            {
                _pendingPermissionTcs?.TrySetResult(optionId);
                _pendingPermissionTcs = null;
                _currentPermissionCard = null;
            });

            _currentPermissionCard = card;
            if (_currentAiResponseContainer != null && MessagesContainer.Children.Contains(_currentAiResponseContainer))
            {
                int idx = MessagesContainer.Children.IndexOf(_currentAiResponseContainer);
                MessagesContainer.Children.Insert(idx, card);
            }
            else
            {
                MessagesContainer.Children.Add(card);
            }
            ScrollChatToBottom();

            return tcs.Task;
        }).Task.Unwrap();
    }

    private void OnAiGenerationCompleted(string fullResponse)
    {
        Dispatcher.Invoke(() =>
        {
            StopCurrentLoadingIndicator();

            string finalText = !string.IsNullOrWhiteSpace(fullResponse) ? fullResponse : _currentStreamingResponseText;

            // Replace streaming plain TextBlock with rich Markdown View
            if (_currentAiCardContentStack != null && _currentAiStreamingTextBlock != null)
            {
                int index = _currentAiCardContentStack.Children.IndexOf(_currentAiStreamingTextBlock);
                if (index >= 0)
                {
                    _currentAiCardContentStack.Children.RemoveAt(index);
                    var markdownElement = MarkdownRenderer.RenderMarkdown(finalText);
                    _currentAiCardContentStack.Children.Insert(index, markdownElement);
                }
                _currentAiStreamingTextBlock = null;
            }

            if (_currentAiActionToolbar != null)
            {
                _currentAiActionToolbar.Visibility = Visibility.Visible;

                // Wire up Regenerate button for this completed message
                if (!string.IsNullOrWhiteSpace(_currentAiUserPrompt) &&
                    _currentAiActionToolbar.Children.Count > 0 &&
                    _currentAiActionToolbar.Children[0] is StackPanel btnStack)
                {
                    var btnRegen = new Button
                    {
                        Style = (Style)Resources["MessageActionBtnStyle"],
                        ToolTip = "Regenerate response",
                        Margin = new Thickness(4, 0, 0, 0)
                    };
                    var regenPath = new Path
                    {
                        Data = Geometry.Parse("M17.65,6.35 C16.2,4.9 14.21,4 12,4 C7.58,4 4.01,7.58 4.01,12 C4.01,16.42 7.58,20 12,20 C15.73,20 18.84,17.45 19.73,14 H17.65 C16.83,16.33 14.61,18 12,18 C8.69,18 6,15.31 6,12 C6,8.69 8.69,6 12,6 C13.66,6 15.14,6.69 16.22,7.78 L13,11 H20 V4 L17.65,6.35 Z"),
                        Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9E98A8")),
                        Width = 11,
                        Height = 11,
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    btnRegen.Content = regenPath;
                    string userPromptCopy = _currentAiUserPrompt;
                    btnRegen.Click += (s, e) =>
                    {
                        if (_aiAssistantService != null && _aiAssistantService.IsGenerating) return;
                        RegenerateResponse(userPromptCopy);
                    };
                    btnStack.Children.Add(btnRegen);
                }

                _currentAiActionToolbar = null;
            }

            _currentAiCardContentStack = null;
            _currentAiUserPrompt = null;
            _currentAiResponseContainer = null;

            UpdateSendButtonState(isGenerating: false);
            ScrollChatToBottom();

            _ = RefreshConversationListAsync();
        });
    }

    private void OnAiGenerationFailed(string error)
    {
        Dispatcher.Invoke(() =>
        {
            UpdateSendButtonState(isGenerating: false);
            StopCurrentLoadingIndicator();

            _currentPermissionCard?.MarkDenied("Failed or cancelled.");
            _activePermissionPopup?.DismissWithoutDecision();
            _activePermissionPopup = null;
            _pendingPermissionTcs?.TrySetResult("deny");
            _pendingPermissionTcs = null;
            _currentPermissionCard = null;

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

            _currentAiResponseContainer = null;

            ScrollChatToBottom();
            _ = RefreshConversationListAsync();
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
            UpdateBackendSelectorUI();
        });
    }

    #endregion

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _activePermissionPopup?.DismissWithoutDecision();
        _activePermissionPopup = null;
        _pendingPermissionTcs?.TrySetResult("deny");
        _pendingPermissionTcs = null;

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
            _aiAssistantService.ToolActivityUpdated -= OnToolActivityUpdated;
            _aiAssistantService.WorkingStateChanged -= OnWorkingStateChanged;
            _aiAssistantService.PermissionRequested -= OnPermissionRequestedAsync;
            _aiAssistantService.ClarificationRequested -= OnClarificationRequested;

            var agp = _aiAssistantService.BackendRegistry?.GetProvider("antigravity-acp");
            if (agp != null) agp.StatusChanged -= OnBackendProviderStatusChanged;

            var qp = _aiAssistantService.BackendRegistry?.GetProvider("ollama-qwen");
            if (qp != null) qp.StatusChanged -= OnBackendProviderStatusChanged;
        }
    }

    private void OnBackendProviderStatusChanged(AiBackendStatus status)
    {
        Dispatcher.Invoke(UpdateBackendSelectorUI);
    }

    private void OnClarificationRequested(CommandIntent intent)
    {
        Dispatcher.Invoke(() =>
        {
            UpdateSendButtonState(isGenerating: false);
            StopCurrentLoadingIndicator();
        });
    }
}
