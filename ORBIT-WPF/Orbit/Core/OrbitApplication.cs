using Microsoft.Extensions.DependencyInjection;
using Orbit.Integrations.Desktop;
using Orbit.Platform.Windows;
using Orbit.Services;
using Orbit.Services.AiObserver;
using Orbit.Services.Commands;
using Orbit.Services.Commands.Handlers;
using Orbit.Services.DevWorkspace;
using Orbit.Services.FileDock;
using Orbit.Services.Hubs;
using Orbit.Services.Notes;
using Orbit.Services.SystemControls;
using Orbit.Services.SystemMonitor;
using Orbit.Services.Voice;
using Orbit.Services.Ai;

namespace Orbit.Core;

/// <summary>
/// Root dependency injection container builder and application service coordinator.
/// </summary>
public sealed class OrbitApplication : IDisposable
{
    private readonly ServiceProvider _serviceProvider;
    private bool _disposed;

    public IServiceProvider Services => _serviceProvider;

    public OrbitApplication(ISingleInstanceService? singleInstanceService = null)
    {
        var services = new ServiceCollection();

        // 1. Core & Logging
        services.AddSingleton<ILoggingService, LoggingService>();

        // 2. Platform & Monitor Services
        services.AddSingleton<IMonitorService, MonitorService>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IWindowsOverlayService, WindowsOverlayService>();
        services.AddSingleton<IWindowPositionService, WindowPositionService>();
        services.AddSingleton<ISystemTrayService, SystemTrayService>();
        services.AddSingleton<IGlobalHotkeyService, GlobalHotkeyService>();

        // Reuse existing single-instance service if provided
        if (singleInstanceService != null)
        {
            services.AddSingleton<ISingleInstanceService>(singleInstanceService);
        }
        else
        {
            services.AddSingleton<ISingleInstanceService, SingleInstanceService>();
        }

        // 3. Application Lifecycle & Startup Registration
        services.AddSingleton<IWindowLifecycleService, WindowLifecycleService>();
        services.AddSingleton<IStartupRegistrationService, StartupRegistrationService>();

        // 4. Integrations & Controls
        services.AddSingleton<IWindowManager, WindowManager>();
        services.AddSingleton<ISystemControlsService, SystemControlsService>();

        // 5. Developer Workspace & Application Discovery
        services.AddSingleton<IIconExtractorService, IconExtractorService>();
        services.AddSingleton<IAppDiscoveryService, AppDiscoveryService>();
        services.AddSingleton<IDevWorkspaceService, DevWorkspaceService>();
        services.AddSingleton<IFileDockService, FileDockService>();

        // 6. Application Hubs (Social Hub & Work Hub)
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<ISocialHubService, SocialHubService>();
        services.AddSingleton<IWorkHubService, WorkHubService>();

        // 7. AI Agent Hub / Antigravity Observer
        services.AddSingleton<IAntigravityProcessMonitor, AntigravityProcessMonitor>();
        services.AddSingleton<IAntigravityDatabaseObserver, AntigravityDatabaseObserver>();
        services.AddSingleton<IAntigravityTranscriptWatcher, AntigravityTranscriptWatcher>();
        services.AddSingleton<IAntigravitySessionResolver, AntigravitySessionResolver>();
        services.AddSingleton<IAgentStateManager, AgentStateManager>();
        services.AddSingleton<IOrbitAttentionManager, OrbitAttentionManager>();

        // 8. Built-in Notes Service & System Hardware Monitor
        services.AddSingleton<INotesService, NotesService>();
        services.AddSingleton<ISystemMonitorService, SystemMonitorService>();
        services.AddSingleton<IBatteryMonitorService, BatteryMonitorService>();

        // 8.5 Voice Assistant (WASAPI Audio Capture & Streaming Sherpa-ONNX Transcription)
        services.AddSingleton<IAudioCaptureService, WasapiAudioCaptureService>();
        services.AddSingleton<ISherpaModelManager, SherpaOnnxModelManager>();
        services.AddSingleton<ISherpaTranscriptionService, SherpaOnnxTranscriptionService>();
        services.AddSingleton<IVoiceSessionManager, VoiceSessionManager>();
        services.AddSingleton<VoiceConversationCoordinator>();

        // 8.6 Voice Assistant Command Parsing & Execution
        services.AddSingleton<AppRegistry>();
        services.AddSingleton<ICommandParser, CommandParser>();
        services.AddSingleton<ICommandHandler, AppLaunchHandler>();
        services.AddSingleton<ICommandHandler, WebSearchHandler>();
        services.AddSingleton<ICommandHandler, WebsiteSearchHandler>();
        services.AddSingleton<ICommandHandler, FileSearchHandler>();
        services.AddSingleton<ICommandHandler, SystemControlHandler>();
        services.AddSingleton<ICommandHandler, SystemMetricsHandler>();
        services.AddSingleton<ICommandHandler, ScreenshotHandler>();
        services.AddSingleton<ICommandHandler, NotesHandler>();
        services.AddSingleton<ICommandHandler, ActivateWorkspaceHandler>();
        services.AddSingleton<Orbit.Services.CodeGeneration.ICodeGenerationService, Orbit.Services.CodeGeneration.CodeGenerationService>();
        services.AddSingleton<ICommandHandler, GenerateCodeHandler>();
        services.AddSingleton<Orbit.Services.FileSystem.IFileSystemService, Orbit.Services.FileSystem.FileSystemService>();
        services.AddSingleton<ICommandHandler, Orbit.Services.Commands.Handlers.FileSystemCommandHandler>();
        services.AddSingleton<IVoiceCommandExecutor, CommandExecutionService>();

        // 8.7 AI Assistant (Ollama, Model Lifecycle, Antigravity ACP, AI Backend Registry & Providers)
        services.AddSingleton<Orbit.Services.Ai.Persistence.IAiConversationRepository, Orbit.Services.Ai.Persistence.SqliteAiConversationRepository>();
        services.AddSingleton<IOllamaServerManager, OllamaServerManager>();
        services.AddSingleton<IOllamaClient, OllamaClient>();
        services.AddSingleton<IModelLifecycleManager, ModelLifecycleManager>();
        services.AddSingleton<Orbit.Services.Ai.Acp.AcpProcessManager>();
        services.AddSingleton<Orbit.Services.Ai.Providers.OllamaBackendProvider>();
        services.AddSingleton<Orbit.Services.Ai.Providers.AntigravityAcpBackendProvider>(sp =>
            new Orbit.Services.Ai.Providers.AntigravityAcpBackendProvider(
                processManager: sp.GetRequiredService<Orbit.Services.Ai.Acp.AcpProcessManager>(),
                desktopToolProvider: sp.GetService<Orbit.Services.DesktopAwareness.IDesktopAwarenessToolProvider>(),
                interactionToolProvider: sp.GetService<Orbit.Services.DesktopInteraction.IDesktopInteractionToolProvider>(),
                desktopAwarenessService: sp.GetService<Orbit.Services.DesktopAwareness.IDesktopAwarenessService>()));
        services.AddSingleton<IAiBackendRegistry>(sp =>
        {
            var registry = new AiBackendRegistry();
            // Default active provider: Local Qwen 2.5
            registry.RegisterProvider(sp.GetRequiredService<Orbit.Services.Ai.Providers.OllamaBackendProvider>());
            // Register independent Antigravity ACP provider
            registry.RegisterProvider(sp.GetRequiredService<Orbit.Services.Ai.Providers.AntigravityAcpBackendProvider>());
            return registry;
        });
        services.AddSingleton<IAiAssistantService>(sp =>
        {
            var repo = sp.GetRequiredService<Orbit.Services.Ai.Persistence.IAiConversationRepository>();
            // Asynchronously initialize repository in background
            _ = repo.InitializeAsync();

            return new AiAssistantService(
                sp.GetRequiredService<IAiBackendRegistry>(),
                sp.GetRequiredService<AppRegistry>(),
                sp.GetService<ICommandParser>(),
                sp.GetService<IVoiceCommandExecutor>(),
                sp.GetService<Orbit.Services.SystemMonitor.ISystemMonitorService>(),
                sp.GetService<Orbit.Services.CodeGeneration.ICodeGenerationService>(),
                sp.GetService<Orbit.Services.FileSystem.IFileSystemService>(),
                sp.GetService<IOllamaClient>(),
                sp.GetService<IModelLifecycleManager>(),
                repo,
                sp.GetService<Orbit.Services.DesktopInteraction.IDesktopAppService>()
            );
        });

        // 8.8 ORBIT Mobile Integration Services
        services.AddSingleton<Orbit.Services.Mobile.IPairedDeviceRepository, Orbit.Services.Mobile.PairedDeviceRepository>();
        services.AddSingleton<Orbit.Services.Mobile.IWindowsDeviceIdentityService>(_ => new Orbit.Services.Mobile.WindowsDeviceIdentityService());
        services.AddSingleton<Orbit.Services.Mobile.Firebase.IFirebaseAuthService, Orbit.Services.Mobile.Firebase.FirebaseAuthService>();
        services.AddSingleton<Orbit.Services.Mobile.Firebase.IFirestoreAclMirrorService, Orbit.Services.Mobile.Firebase.FirestoreAclMirrorService>();
        services.AddSingleton<Orbit.Services.Mobile.Firebase.IFirebasePresenceService, Orbit.Services.Mobile.Firebase.FirebasePresenceService>();
        services.AddSingleton<Orbit.Services.Mobile.IMobileFileTransferService, Orbit.Services.Mobile.MobileFileTransferService>();
        services.AddSingleton<Orbit.Services.Mobile.Firebase.IFirebaseFileTransferSyncService, Orbit.Services.Mobile.Firebase.FirebaseFileTransferSyncService>();
        services.AddSingleton<Orbit.Services.Mobile.Firebase.IFirebaseAiSyncService, Orbit.Services.Mobile.Firebase.FirebaseAiSyncService>();
        services.AddSingleton<Orbit.Services.Mobile.Firebase.IFirebaseRemoteSyncService, Orbit.Services.Mobile.Firebase.FirebaseRemoteSyncService>();
        services.AddSingleton<Orbit.Services.Mobile.IPairingQrService, Orbit.Services.Mobile.PairingQrService>();
        services.AddSingleton<Orbit.Services.Mobile.IMobileDeviceInfoService, Orbit.Services.Mobile.MobileDeviceInfoService>();
        services.AddSingleton<Orbit.Services.Mobile.IMobileClipboardService, Orbit.Services.Mobile.MobileClipboardService>();
        services.AddSingleton<Orbit.Services.Mobile.IWindowsClipboardMonitorService, Orbit.Services.Mobile.WindowsClipboardMonitorService>();
        services.AddSingleton<Orbit.Services.Mobile.IMobilePairingService, Orbit.Services.Mobile.MobilePairingService>();
        services.AddSingleton<Orbit.Services.Mobile.IMobileConnectionManager, Orbit.Services.Mobile.MobileConnectionManager>();
        services.AddSingleton<Orbit.Services.Mobile.ITrackpadInputService, Orbit.Services.Mobile.TrackpadInputService>();
        services.AddSingleton<Orbit.Services.Mobile.IMobileAiService, Orbit.Services.Mobile.MobileAiService>();
        services.AddSingleton<Orbit.Services.Mobile.RemotePc.IRemotePcSessionManager, Orbit.Services.Mobile.RemotePc.RemotePcSessionManager>();

        // 8.9 Desktop Awareness & Native Desktop Interaction Engine
        services.AddSingleton<Orbit.Services.DesktopAwareness.IUiAutomationProvider, Orbit.Services.DesktopAwareness.WindowsUiAutomationProvider>();
        services.AddSingleton<Orbit.Services.DesktopAwareness.IScreenCaptureProvider, Orbit.Services.DesktopAwareness.GdiScreenCaptureProvider>();
        services.AddSingleton<Orbit.Services.DesktopAwareness.IDesktopAwarenessService, Orbit.Services.DesktopAwareness.DesktopAwarenessService>();
        services.AddSingleton<Orbit.Services.DesktopAwareness.IDesktopAwarenessToolProvider, Orbit.Services.DesktopAwareness.DesktopAwarenessToolProvider>();
        services.AddSingleton<Orbit.Services.DesktopInteraction.IAiCursorOverlayService, Orbit.Services.DesktopInteraction.AiCursorOverlayService>();
        services.AddSingleton<Orbit.Services.DesktopInteraction.IDesktopVisualOverlayService, Orbit.Services.DesktopInteraction.DesktopVisualOverlayService>();
        services.AddSingleton<Orbit.Services.DesktopInteraction.IDesktopAppService, Orbit.Services.DesktopInteraction.DesktopAppService>();
        services.AddSingleton<Orbit.Services.DesktopInteraction.IUserTakeoverMonitor, Orbit.Services.DesktopInteraction.UserTakeoverMonitor>();
        services.AddSingleton<Orbit.Services.DesktopInteraction.IInputSimulator>(sp =>
            new Orbit.Services.DesktopInteraction.WindowsInputSimulator(sp.GetRequiredService<Orbit.Services.DesktopInteraction.IUserTakeoverMonitor>()));
        services.AddSingleton<Orbit.Services.DesktopInteraction.IUiAutomationInteractionProvider, Orbit.Services.DesktopInteraction.WindowsUiAutomationInteractionProvider>();
        services.AddSingleton<Orbit.Services.DesktopInteraction.IDesktopInteractionService>(sp =>
            new Orbit.Services.DesktopInteraction.DesktopInteractionService(
                sp.GetRequiredService<Orbit.Services.DesktopInteraction.IInputSimulator>(),
                sp.GetRequiredService<Orbit.Services.DesktopInteraction.IUiAutomationInteractionProvider>(),
                cursorOverlay: sp.GetRequiredService<Orbit.Services.DesktopInteraction.IAiCursorOverlayService>(),
                appService: sp.GetService<Orbit.Services.DesktopInteraction.IDesktopAppService>(),
                visualOverlay: sp.GetService<Orbit.Services.DesktopInteraction.IDesktopVisualOverlayService>()));
        services.AddSingleton<Orbit.Services.DesktopInteraction.IDesktopPermissionService, Orbit.Services.DesktopInteraction.DesktopPermissionService>();
        services.AddSingleton<Orbit.Services.DesktopInteraction.IDesktopActionExecutor>(sp =>
            new Orbit.Services.DesktopInteraction.DesktopActionExecutor(
                sp.GetRequiredService<Orbit.Services.DesktopInteraction.IDesktopInteractionService>(),
                sp.GetRequiredService<Orbit.Services.DesktopInteraction.IDesktopPermissionService>(),
                sp.GetRequiredService<Orbit.Services.DesktopInteraction.IUserTakeoverMonitor>(),
                sp.GetService<Orbit.Services.DesktopAwareness.IDesktopAwarenessService>(),
                sp.GetRequiredService<Orbit.Services.DesktopInteraction.IInputSimulator>(),
                cursorOverlay: sp.GetRequiredService<Orbit.Services.DesktopInteraction.IAiCursorOverlayService>()));
        services.AddSingleton<Orbit.Services.DesktopInteraction.IDesktopInteractionToolProvider, Orbit.Services.DesktopInteraction.DesktopInteractionToolProvider>();
        services.AddSingleton<Orbit.Services.Mobile.Voice.IMobileVoiceService>(sp =>
            new Orbit.Services.Mobile.Voice.MobileVoiceService(
                sp.GetService<IAiAssistantService>(),
                sp.GetService<Orbit.Services.DesktopInteraction.IDesktopActionExecutor>()));
        services.AddSingleton<Orbit.Services.Mobile.IMobileLanServer, Orbit.Services.Mobile.MobileLanServer>();
        services.AddSingleton<Orbit.UI.Panels.MobileDeviceViewModel>();

        // 9. Windows
        services.AddSingleton<MainWindow>();

        _serviceProvider = services.BuildServiceProvider();

        // Start mobile LAN communication server
        try
        {
            _serviceProvider.GetRequiredService<Orbit.Services.Mobile.IMobileLanServer>().Start(8765);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn("ORBIT_APP", $"Failed to auto-start Mobile LAN server: {ex.Message}");
        }
    }

    public T GetService<T>() where T : notnull
    {
        return _serviceProvider.GetRequiredService<T>();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _serviceProvider.GetService<ISingleInstanceService>()?.Dispose();
            _serviceProvider.GetService<ISystemTrayService>()?.Dispose();
            _serviceProvider.GetService<IGlobalHotkeyService>()?.Dispose();
            _serviceProvider.GetService<IWindowManager>()?.Dispose();
            _serviceProvider.GetService<ISystemControlsService>()?.Dispose();
            _serviceProvider.GetService<IDevWorkspaceService>()?.Dispose();
            _serviceProvider.GetService<ISocialHubService>()?.Dispose();
            _serviceProvider.GetService<IWorkHubService>()?.Dispose();
            _serviceProvider.GetService<IAgentStateManager>()?.Dispose();
            _serviceProvider.GetService<IAntigravityDatabaseObserver>()?.Dispose();
            _serviceProvider.GetService<IAntigravityProcessMonitor>()?.Dispose();
            _serviceProvider.GetService<IAntigravityTranscriptWatcher>()?.Dispose();
            _serviceProvider.GetService<Orbit.Services.Ai.Persistence.IAiConversationRepository>()?.Dispose();
            _serviceProvider.GetService<IOllamaServerManager>()?.Dispose();
            _serviceProvider.GetService<IAiBackendRegistry>()?.Dispose();
            _serviceProvider.GetService<VoiceConversationCoordinator>()?.Dispose();
            _serviceProvider.GetService<IVoiceSessionManager>()?.Dispose();
            _serviceProvider.GetService<ISherpaTranscriptionService>()?.Dispose();
            _serviceProvider.GetService<Orbit.Services.Mobile.IWindowsClipboardMonitorService>()?.Dispose();
            _serviceProvider.GetService<Orbit.Services.Mobile.ITrackpadInputService>()?.Dispose();
            _serviceProvider.GetService<Orbit.Services.Mobile.IMobileLanServer>()?.Dispose();
            _serviceProvider.GetService<Orbit.Services.Mobile.RemotePc.IRemotePcSessionManager>()?.Dispose();
            _serviceProvider.GetService<Orbit.Services.Mobile.Firebase.IFirebaseRemoteSyncService>()?.Dispose();
            _serviceProvider.GetService<Orbit.Services.Mobile.Firebase.IFirebaseAiSyncService>()?.Dispose();
            _serviceProvider.GetService<Orbit.Services.Mobile.Firebase.IFirebasePresenceService>()?.Dispose();
            _serviceProvider.GetService<Orbit.Services.Mobile.Firebase.IFirebaseAuthService>()?.Dispose();
            _serviceProvider.GetService<ISystemMonitorService>()?.Dispose();
            _serviceProvider.GetService<IBatteryMonitorService>()?.Dispose();
            _serviceProvider.Dispose();
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn("ORBIT_APP", $"Error disposing services: {ex.Message}");
        }
    }
}
