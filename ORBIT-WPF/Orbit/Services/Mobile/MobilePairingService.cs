using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Orbit.Core;
using Orbit.Models;

namespace Orbit.Services.Mobile;

public interface IMobilePairingService
{
    MobilePairingSession? CurrentSession { get; }
    PairingState CurrentState { get; }
    IncomingPairingRequest? PendingRequest { get; }

    event Action<MobilePairingSession>? SessionUpdated;
    event Action<PairingState>? StateChanged;
    event Action<IncomingPairingRequest?>? PendingRequestChanged;
    event Action<MobileDevice>? DevicePairedSuccessfully;

    Task<MobilePairingSession> StartNewPairingSessionAsync();
    void CancelPairing();
    void RefreshPairing();
    Task<bool> RequestIncomingPairingAsync(IncomingPairingRequest request);
    Task ApproveIncomingRequestAsync(string requestId);
    Task RejectIncomingRequestAsync(string requestId);
}

public sealed class MobilePairingService : IMobilePairingService
{
    private const string LogCategory = "MOBILE_PAIRING";
    private readonly IPairedDeviceRepository _deviceRepository;
    private readonly DispatcherTimer _countdownTimer;
    private MobilePairingSession? _currentSession;
    private PairingState _currentState = PairingState.WaitingForScan;
    private IncomingPairingRequest? _pendingRequest;
    private TaskCompletionSource<bool>? _pendingApprovalTcs;

    public MobilePairingSession? CurrentSession => _currentSession;
    public PairingState CurrentState => _currentState;
    public IncomingPairingRequest? PendingRequest => _pendingRequest;

    public event Action<MobilePairingSession>? SessionUpdated;
    public event Action<PairingState>? StateChanged;
    public event Action<IncomingPairingRequest?>? PendingRequestChanged;
    public event Action<MobileDevice>? DevicePairedSuccessfully;

    public MobilePairingService(IPairedDeviceRepository deviceRepository)
    {
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));

        _countdownTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _countdownTimer.Tick += OnCountdownTick;
    }

    public Task<MobilePairingSession> StartNewPairingSessionAsync()
    {
        _countdownTimer.Stop();

        string localIp = ResolveLocalIpAddress();
        int localPort = 8765;

        _currentSession = new MobilePairingSession
        {
            SessionId = Guid.NewGuid().ToString("N"),
            Nonce = Guid.NewGuid().ToString("N")[..16],
            EndpointUrl = $"http://{localIp}:{localPort}/api/mobile/pair",
            Fingerprint = Guid.NewGuid().ToString("N")[..24],
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddSeconds(120),
            State = PairingState.WaitingForScan
        };

        SetState(PairingState.WaitingForScan);
        _countdownTimer.Start();

        OrbitLogger.Info(LogCategory, $"Started new QR pairing session: {_currentSession.SessionId} (Endpoint: {_currentSession.EndpointUrl})");
        SessionUpdated?.Invoke(_currentSession);

        return Task.FromResult(_currentSession);
    }

    public void CancelPairing()
    {
        _countdownTimer.Stop();
        if (_currentSession != null)
        {
            _currentSession.State = PairingState.WaitingForScan;
        }
        _pendingRequest = null;
        PendingRequestChanged?.Invoke(null);
        SetState(PairingState.WaitingForScan);
        OrbitLogger.Info(LogCategory, "Pairing session canceled by user.");
    }

    public void RefreshPairing()
    {
        OrbitLogger.Info(LogCategory, "Regenerating QR pairing session.");
        _ = StartNewPairingSessionAsync();
    }

    public async Task<bool> RequestIncomingPairingAsync(IncomingPairingRequest request)
    {
        if (request == null) return false;

        _pendingApprovalTcs?.TrySetResult(false);
        _pendingApprovalTcs = new TaskCompletionSource<bool>();

        _pendingRequest = request;
        SetState(PairingState.ApprovalRequired);

        OrbitLogger.Info(LogCategory, $"Displaying approval prompt for {request.DeviceName} ({request.IpAddress})");
        
        var app = System.Windows.Application.Current;
        if (app != null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() => PendingRequestChanged?.Invoke(_pendingRequest));
        }
        else
        {
            PendingRequestChanged?.Invoke(_pendingRequest);
        }

        // Wait for user approval or 60s timeout
        var timeoutTask = Task.Delay(TimeSpan.FromSeconds(60));
        var completed = await Task.WhenAny(_pendingApprovalTcs.Task, timeoutTask);

        if (completed == timeoutTask)
        {
            OrbitLogger.Warn(LogCategory, $"Pairing request for {request.DeviceName} timed out after 60s.");
            _pendingRequest = null;
            SetState(PairingState.WaitingForScan);
            PendingRequestChanged?.Invoke(null);
            return false;
        }

        return await _pendingApprovalTcs.Task;
    }

    public Task ApproveIncomingRequestAsync(string requestId)
    {
        if (_pendingRequest == null || _pendingRequest.RequestId != requestId)
        {
            OrbitLogger.Warn(LogCategory, "Approve requested but no matching pending request found.");
            return Task.CompletedTask;
        }

        OrbitLogger.Info(LogCategory, $"User APPROVED incoming pairing request for {_pendingRequest.DeviceName} ({_pendingRequest.DeviceModel})");
        SetState(PairingState.PairingInProgress);

        _countdownTimer.Stop();
        _pendingApprovalTcs?.TrySetResult(true);

        _pendingRequest = null;
        PendingRequestChanged?.Invoke(null);
        SetState(PairingState.PairingSuccessful);

        return Task.CompletedTask;
    }

    public Task RejectIncomingRequestAsync(string requestId)
    {
        if (_pendingRequest != null && _pendingRequest.RequestId == requestId)
        {
            OrbitLogger.Info(LogCategory, $"User REJECTED incoming pairing request for {_pendingRequest.DeviceName}.");
            _pendingApprovalTcs?.TrySetResult(false);
            _pendingRequest = null;
            PendingRequestChanged?.Invoke(null);
        }

        SetState(PairingState.WaitingForScan);
        return Task.CompletedTask;
    }

    private void SetState(PairingState state)
    {
        _currentState = state;
        if (_currentSession != null)
        {
            _currentSession.State = state;
        }
        StateChanged?.Invoke(state);
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        if (_currentSession == null)
        {
            _countdownTimer.Stop();
            return;
        }

        if (_currentSession.IsExpired)
        {
            _countdownTimer.Stop();
            SetState(PairingState.QrExpired);
            OrbitLogger.Info(LogCategory, "Pairing session QR code expired.");
        }
        else
        {
            SessionUpdated?.Invoke(_currentSession);
        }
    }

    private static string ResolveLocalIpAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint endPoint)
            {
                return endPoint.Address.ToString();
            }
        }
        catch
        {
            // fallback
        }
        return "192.168.1.120";
    }
}
