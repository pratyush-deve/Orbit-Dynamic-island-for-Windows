using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Media;
using Orbit.Models;
using Orbit.Services.Mobile;

namespace Orbit.UI.Panels;

public sealed class MobileDeviceViewModel : INotifyPropertyChanged
{
    private readonly IMobilePairingService _pairingService;
    private readonly IPairingQrService _qrService;
    private readonly IMobileConnectionManager _connectionManager;
    private readonly IPairedDeviceRepository _deviceRepository;
    private readonly IMobileDeviceInfoService _deviceInfoService;
    private readonly IMobileClipboardService _clipboardService;
    private readonly IMobileFileTransferService _fileTransferService;

    private bool _isConnected;
    private MobileConnectionState _connectionState = MobileConnectionState.Disconnected;
    private MobileDevice? _activeDevice;
    private MobileTelemetry _telemetry = new();
    private MobilePairingSession? _currentSession;
    private ImageSource? _qrCodeImage;
    private PairingState _pairingState = PairingState.WaitingForScan;
    private IncomingPairingRequest? _pendingRequest;
    private bool _isClipboardExpanded;
    private string _qrExpirationString = "Expires in 02:00";
    private double _qrExpirationProgress = 1.0;
    private string _copyFeedbackMessage = string.Empty;
    private bool _isShowingPairNewDeviceView;
    private bool _isFileSystemActive;
    private bool _isForgettingDevice;

    private readonly object _pairedDevicesLock = new();
    private readonly object _clipboardItemsLock = new();
    private readonly object _receivedFilesLock = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<MobileDevice> PairedDevices { get; } = new();
    public ObservableCollection<MobileClipboardItem> ClipboardItems { get; } = new();
    public ObservableCollection<ReceivedFileItem> ReceivedFiles { get; } = new();

    public bool IsFileSystemActive
    {
        get => _isFileSystemActive;
        set
        {
            if (SetField(ref _isFileSystemActive, value))
            {
                OnPropertyChanged(nameof(IsClipboardActive));
            }
        }
    }

    public bool IsClipboardActive => !_isFileSystemActive;

    public int FilesCount
    {
        get
        {
            lock (_receivedFilesLock) return ReceivedFiles.Count;
        }
    }

    public string FilesTotalSizeFormatted
    {
        get
        {
            lock (_receivedFilesLock)
            {
                long total = ReceivedFiles.Sum(f => f.FileSize);
                return FormatBytes(total);
            }
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (SetField(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(IsTelemetryStale));
                OnPropertyChanged(nameof(CanPerformDeviceActions));
            }
        }
    }

    public MobileConnectionState ConnectionState
    {
        get => _connectionState;
        set
        {
            if (SetField(ref _connectionState, value))
            {
                OnPropertyChanged(nameof(IsConnected));
                OnPropertyChanged(nameof(IsTelemetryStale));
                OnPropertyChanged(nameof(CanPerformDeviceActions));
                OnPropertyChanged(nameof(ConnectionStatusText));
            }
        }
    }

    public MobileDevice? ActiveDevice
    {
        get => _activeDevice;
        set
        {
            if (SetField(ref _activeDevice, value))
            {
                OnPropertyChanged(nameof(HasActiveDevice));
            }
        }
    }

    public bool HasActiveDevice => _activeDevice != null;

    private static bool IsEffectivelyConnected(MobileConnectionState state) =>
        state == MobileConnectionState.Connected || state == MobileConnectionState.ConnectedRemote;

    public bool IsTelemetryStale => _telemetry.IsStale || !IsEffectivelyConnected(_connectionState);

    public bool CanPerformDeviceActions => IsEffectivelyConnected(_connectionState);

    public string ConnectionStatusText => _connectionState switch
    {
        MobileConnectionState.Connected => "Connected (LAN)",
        MobileConnectionState.ConnectedRemote => "Connected (Remote)",
        MobileConnectionState.LanReachable => "LAN Reachable",
        MobileConnectionState.Connecting => "Connecting...",
        MobileConnectionState.Reconnecting => "Reconnecting...",
        MobileConnectionState.TemporarilyUnavailable => "Temporarily unavailable",
        MobileConnectionState.ConnectionError => "Connection error",
        MobileConnectionState.Paired => "Paired",
        _ => "Offline"
    };

    public bool IsShowingPairNewDeviceView
    {
        get => _isShowingPairNewDeviceView;
        set => SetField(ref _isShowingPairNewDeviceView, value);
    }

    public MobileTelemetry Telemetry
    {
        get => _telemetry;
        set
        {
            if (SetField(ref _telemetry, value))
            {
                OnPropertyChanged(nameof(IsTelemetryStale));
            }
        }
    }

    public MobilePairingSession? CurrentSession
    {
        get => _currentSession;
        set => SetField(ref _currentSession, value);
    }

    public ImageSource? QrCodeImage
    {
        get => _qrCodeImage;
        set => SetField(ref _qrCodeImage, value);
    }

    public PairingState PairingState
    {
        get => _pairingState;
        set => SetField(ref _pairingState, value);
    }

    public IncomingPairingRequest? PendingRequest
    {
        get => _pendingRequest;
        set => SetField(ref _pendingRequest, value);
    }

    public bool IsClipboardExpanded
    {
        get => _isClipboardExpanded;
        set => SetField(ref _isClipboardExpanded, value);
    }

    private bool _isClipboardSyncEnabled = false;
    public bool IsClipboardSyncEnabled
    {
        get => _isClipboardSyncEnabled;
        set => SetField(ref _isClipboardSyncEnabled, value);
    }

    public string QrExpirationString
    {
        get => _qrExpirationString;
        set => SetField(ref _qrExpirationString, value);
    }

    public double QrExpirationProgress
    {
        get => _qrExpirationProgress;
        set => SetField(ref _qrExpirationProgress, value);
    }

    public string CopyFeedbackMessage
    {
        get => _copyFeedbackMessage;
        set => SetField(ref _copyFeedbackMessage, value);
    }

    public MobileDeviceViewModel(
        IMobilePairingService pairingService,
        IPairingQrService qrService,
        IMobileConnectionManager connectionManager,
        IPairedDeviceRepository deviceRepository,
        IMobileDeviceInfoService deviceInfoService,
        IMobileClipboardService clipboardService,
        IMobileFileTransferService? fileTransferService = null)
    {
        _pairingService = pairingService ?? throw new ArgumentNullException(nameof(pairingService));
        _qrService = qrService ?? throw new ArgumentNullException(nameof(qrService));
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _deviceInfoService = deviceInfoService ?? throw new ArgumentNullException(nameof(deviceInfoService));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _fileTransferService = fileTransferService ?? new MobileFileTransferService();

        // Sync connection state
        _connectionState = _connectionManager.ConnectionState;
        _isConnected = _connectionManager.IsConnected;
        _activeDevice = _connectionManager.ActiveDevice;
        _telemetry = _deviceInfoService.CurrentTelemetry;

        // If no paired device exists, start in QR pair view; otherwise, start in Device Dashboard view
        _isShowingPairNewDeviceView = _activeDevice == null;

        // Enable thread-safe collection synchronization for WPF
        try
        {
            System.Windows.Data.BindingOperations.EnableCollectionSynchronization(PairedDevices, _pairedDevicesLock);
            System.Windows.Data.BindingOperations.EnableCollectionSynchronization(ClipboardItems, _clipboardItemsLock);
            System.Windows.Data.BindingOperations.EnableCollectionSynchronization(ReceivedFiles, _receivedFilesLock);
        }
        catch { }

        // Wire service events with safe UI thread marshaling
        _connectionManager.ConnectionStateChanged += (state, dev) => RunOnUi(() => OnConnectionStateChanged(state, dev));
        _deviceInfoService.TelemetryUpdated += t => RunOnUi(() => Telemetry = t);
        _pairingService.SessionUpdated += s => RunOnUi(() => OnPairingSessionUpdated(s));
        _pairingService.StateChanged += state => RunOnUi(() => PairingState = state);
        _pairingService.PendingRequestChanged += req => RunOnUi(() => PendingRequest = req);
        _isClipboardSyncEnabled = _clipboardService.IsSyncEnabled;
        _clipboardService.SyncStateChanged += enabled => RunOnUi(() => IsClipboardSyncEnabled = enabled);
        _clipboardService.ItemReceived += item => RunOnUi(() =>
        {
            lock (_clipboardItemsLock)
            {
                ClipboardItems.Insert(0, item);
            }
        });
        _clipboardService.HistoryCleared += () => RunOnUi(() =>
        {
            lock (_clipboardItemsLock)
            {
                ClipboardItems.Clear();
            }
        });

        // Wire file transfer events
        _fileTransferService.FileReceived += item => RunOnUi(() =>
        {
            lock (_receivedFilesLock)
            {
                ReceivedFiles.Insert(0, item);
            }
            OnPropertyChanged(nameof(FilesCount));
            OnPropertyChanged(nameof(FilesTotalSizeFormatted));
        });

        _fileTransferService.FileDeleted += id => RunOnUi(() =>
        {
            lock (_receivedFilesLock)
            {
                var found = ReceivedFiles.FirstOrDefault(f => f.Id == id);
                if (found != null) ReceivedFiles.Remove(found);
            }
            OnPropertyChanged(nameof(FilesCount));
            OnPropertyChanged(nameof(FilesTotalSizeFormatted));
        });

        _fileTransferService.FilesCleared += () => RunOnUi(() =>
        {
            lock (_receivedFilesLock)
            {
                ReceivedFiles.Clear();
            }
            OnPropertyChanged(nameof(FilesCount));
            OnPropertyChanged(nameof(FilesTotalSizeFormatted));
        });

        RefreshPairedDevicesList();
        RefreshClipboardList();
        RefreshReceivedFilesList();

        // If no paired device exists, start pairing session
        if (_activeDevice == null)
        {
            _ = StartPairingAsync();
        }
    }

    public async Task StartPairingAsync()
    {
        var session = await _pairingService.StartNewPairingSessionAsync();
        UpdateQrFromSession(session);
    }

    public void RefreshQr()
    {
        _pairingService.RefreshPairing();
        if (_pairingService.CurrentSession != null)
        {
            UpdateQrFromSession(_pairingService.CurrentSession);
        }
    }

    public void CancelPairing()
    {
        _pairingService.CancelPairing();
        if (_activeDevice != null)
        {
            IsShowingPairNewDeviceView = false;
        }
    }

    public void ShowPairNewDevice()
    {
        IsShowingPairNewDeviceView = true;
        _ = StartPairingAsync();
    }

    public void ReturnToDeviceDashboard()
    {
        if (_activeDevice != null)
        {
            IsShowingPairNewDeviceView = false;
        }
    }

    public void SelectDevice(string deviceId)
    {
        var dev = _deviceRepository.GetDevice(deviceId);
        if (dev != null)
        {
            ActiveDevice = dev;
            IsShowingPairNewDeviceView = false;
        }
    }

    public async Task ApproveRequestAsync()
    {
        if (PendingRequest != null)
        {
            await _pairingService.ApproveIncomingRequestAsync(PendingRequest.RequestId);
            IsShowingPairNewDeviceView = false;
            RefreshPairedDevicesList();
        }
    }

    public async Task RejectRequestAsync()
    {
        if (PendingRequest != null)
        {
            await _pairingService.RejectIncomingRequestAsync(PendingRequest.RequestId);
        }
    }

    public async Task ReconnectDeviceAsync(string deviceId)
    {
        await _connectionManager.ReconnectAsync(deviceId);
        RefreshPairedDevicesList();
    }

    public void ForgetDevice(string deviceId)
    {
        bool wasActive =
            (_activeDevice != null && string.Equals(_activeDevice.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) ||
            (_connectionManager.ActiveDevice != null && string.Equals(_connectionManager.ActiveDevice.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));

        _isForgettingDevice = true;
        try
        {
            _connectionManager.ForgetDevice(deviceId);
        }
        finally
        {
            _isForgettingDevice = false;
        }

        RefreshPairedDevicesList();

        if (wasActive)
        {
            // The forgotten device is gone from every store: drop it from the UI and show the QR pairing screen.
            ActiveDevice = _connectionManager.ActiveDevice;
            IsShowingPairNewDeviceView = true;
            _ = StartPairingAsync();
        }
    }

    public async Task DisconnectAsync()
    {
        await _connectionManager.DisconnectAsync();
        RefreshPairedDevicesList();
    }

    public void ToggleClipboardExpanded()
    {
        IsClipboardExpanded = !IsClipboardExpanded;
    }

    public void ToggleClipboardSync()
    {
        _clipboardService.SetSyncEnabled(!_clipboardService.IsSyncEnabled);
        IsClipboardSyncEnabled = _clipboardService.IsSyncEnabled;
    }

    public bool CopyItem(MobileClipboardItem item)
    {
        bool success = _clipboardService.CopyToWindowsClipboard(item);
        if (success)
        {
            CopyFeedbackMessage = "Copied to clipboard!";
            Task.Delay(1800).ContinueWith(_ => CopyFeedbackMessage = string.Empty, TaskScheduler.FromCurrentSynchronizationContext());
        }
        return success;
    }

    public void ClearClipboardHistory()
    {
        _clipboardService.ClearHistory();
    }

    public void RefreshPairedDevicesList()
    {
        RunOnUi(() =>
        {
            lock (_pairedDevicesLock)
            {
                PairedDevices.Clear();
                foreach (var dev in _deviceRepository.GetPairedDevices())
                {
                    PairedDevices.Add(dev);
                }
            }
        });
    }

    public void RefreshClipboardList()
    {
        RunOnUi(() =>
        {
            lock (_clipboardItemsLock)
            {
                ClipboardItems.Clear();
                foreach (var item in _clipboardService.GetHistory())
                {
                    ClipboardItems.Add(item);
                }
            }
        });
    }

    private void OnConnectionStateChanged(MobileConnectionState state, MobileDevice? device)
    {
        RunOnUi(() =>
        {
            ConnectionState = state;
            IsConnected = IsEffectivelyConnected(state);

            if (device != null)
            {
                ActiveDevice = device;
                IsShowingPairNewDeviceView = false;
            }
            else if (_connectionManager.ActiveDevice != null)
            {
                ActiveDevice = _connectionManager.ActiveDevice;
            }
            else
            {
                // No active device remains in the connection manager (forgotten): clear stale UI state.
                ActiveDevice = null;
            }

            RefreshPairedDevicesList();

            if (ActiveDevice == null && !_isForgettingDevice)
            {
                IsShowingPairNewDeviceView = true;
                _ = StartPairingAsync();
            }
        });
    }

    private void OnPairingSessionUpdated(MobilePairingSession session)
    {
        RunOnUi(() =>
        {
            CurrentSession = session;
            var rem = session.RemainingTime;
            QrExpirationString = $"Expires in {rem:mm\\:ss}";
            QrExpirationProgress = Math.Clamp(rem.TotalSeconds / 120.0, 0.0, 1.0);

            if (QrCodeImage == null)
            {
                UpdateQrFromSession(session);
            }
        });
    }

    public void RefreshReceivedFilesList()
    {
        var files = _fileTransferService.GetReceivedFiles();
        RunOnUi(() =>
        {
            lock (_receivedFilesLock)
            {
                ReceivedFiles.Clear();
                foreach (var f in files)
                {
                    ReceivedFiles.Add(f);
                }
            }
            OnPropertyChanged(nameof(FilesCount));
            OnPropertyChanged(nameof(FilesTotalSizeFormatted));
        });
    }

    public async Task<bool> DeleteReceivedFileAsync(string fileId)
    {
        return await _fileTransferService.DeleteFileAsync(fileId);
    }

    public async Task<int> ClearAllReceivedFilesAsync()
    {
        return await _fileTransferService.ClearAllFilesAsync();
    }

    public string GetTransfersDirectoryPath() => _fileTransferService.GetTransfersDirectoryPath();

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F1} GB";
    }

    private void UpdateQrFromSession(MobilePairingSession session)
    {
        RunOnUi(() =>
        {
            CurrentSession = session;
            QrCodeImage = _qrService.GenerateQrImage(session, 280);
        });
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (!Equals(field, value))
        {
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }
        return false;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        RunOnUi(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName)));
    }

    private void RunOnUi(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(action);
        }
        else
        {
            action();
        }
    }
}
