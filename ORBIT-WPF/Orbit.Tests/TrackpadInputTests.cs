using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Mobile;
using Xunit;

namespace Orbit.Tests;

public class TrackpadInputTests
{
    private class FakeMobileConnectionManager : IMobileConnectionManager
    {
        private MobileConnectionState _state = MobileConnectionState.Connected;
        private MobileDevice? _device = new MobileDevice { DeviceId = "test-device", AuthToken = "valid-token" };

        public bool IsConnected => _state == MobileConnectionState.Connected;
        public MobileConnectionState ConnectionState => _state;
        public MobileDevice? ActiveDevice => _device;
        public DateTime? LastSuccessfulCommunication { get; set; }
        public string? CurrentSessionId => "session-1";
        public long CurrentSessionEpoch => 1;
        public int MissedHeartbeatThreshold { get; set; } = 3;
        public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(5);

        public event Action<MobileConnectionState, MobileDevice?>? ConnectionStateChanged;
        public event Action<bool, MobileDevice?>? SimpleConnectionStateChanged;

        public void TriggerStateChange(MobileConnectionState newState)
        {
            _state = newState;
            ConnectionStateChanged?.Invoke(newState, _device);
            SimpleConnectionStateChanged?.Invoke(newState == MobileConnectionState.Connected, _device);
        }

        public Task ConnectAsync(string deviceId) => Task.CompletedTask;
        public Task DisconnectAsync()
        {
            TriggerStateChange(MobileConnectionState.Disconnected);
            return Task.CompletedTask;
        }
        public Task ReconnectAsync(string deviceId) => Task.CompletedTask;
        public void ForgetDevice(string deviceId) { }
        public void SetConnectedDevice(MobileDevice device) { _device = device; }
        public void RecordCommunicationSuccess(string deviceId) { }
        public bool ValidateSession(string? sessionId, long epoch) => true;
        public void InvalidateActiveSession() { }
        public void Dispose() { }
    }

    [Fact]
    public void TrackpadInputService_TracksButtonState_AndReleasesHeldButtons()
    {
        var connMgr = new FakeMobileConnectionManager();
        using var service = new TrackpadInputService(connMgr);

        Assert.False(service.IsLeftButtonDown);
        Assert.False(service.IsRightButtonDown);

        // Press Left Button
        service.HandleMouseButton(TrackpadMouseButton.Left, TrackpadButtonState.Down);
        Assert.True(service.IsLeftButtonDown);

        // Press Right Button
        service.HandleMouseButton(TrackpadMouseButton.Right, TrackpadButtonState.Down);
        Assert.True(service.IsRightButtonDown);

        // Release buttons safely
        service.ReleaseHeldButtons();
        Assert.False(service.IsLeftButtonDown);
        Assert.False(service.IsRightButtonDown);
    }

    [Fact]
    public void TrackpadInputService_ReleasesButtonsOnDisconnection()
    {
        var connMgr = new FakeMobileConnectionManager();
        using var service = new TrackpadInputService(connMgr);

        // Press both buttons
        service.HandleMouseButton(TrackpadMouseButton.Left, TrackpadButtonState.Down);
        service.HandleMouseButton(TrackpadMouseButton.Right, TrackpadButtonState.Down);
        Assert.True(service.IsLeftButtonDown);
        Assert.True(service.IsRightButtonDown);

        // Trigger connection loss / disconnect
        connMgr.TriggerStateChange(MobileConnectionState.Disconnected);

        // Must be automatically released
        Assert.False(service.IsLeftButtonDown);
        Assert.False(service.IsRightButtonDown);
    }

    [Fact]
    public void TrackpadInputService_Disposal_ReleasesHeldButtons()
    {
        var connMgr = new FakeMobileConnectionManager();
        var service = new TrackpadInputService(connMgr);

        service.HandleMouseButton(TrackpadMouseButton.Left, TrackpadButtonState.Down);
        Assert.True(service.IsLeftButtonDown);

        service.Dispose();
        Assert.False(service.IsLeftButtonDown);
    }

    [Fact]
    public void TrackpadInputService_MotionAndScroll_DoNotThrow()
    {
        using var service = new TrackpadInputService();

        var exMove = Record.Exception(() => service.HandleMouseMove(10, -5));
        Assert.Null(exMove);

        var exScroll = Record.Exception(() => service.HandleScroll(0, 120));
        Assert.Null(exScroll);

        var exZoom = Record.Exception(() => service.HandleZoom(1.5));
        Assert.Null(exZoom);
    }
}
