using Orbit.Models;
using Orbit.Services.Mobile;
using Orbit.Services.Mobile.Firebase;
using Xunit;

namespace Orbit.Tests;

public class EffectiveConnectionStateTests
{
    private static MobileDevice PairedDevice(string? linkId = "link-123") => new()
    {
        DeviceId = "android-1",
        DeviceName = "Pixel Phone",
        RemoteLinkId = linkId
    };

    private static RemotePeerPresenceInfo FreshRemote(bool online = true) => new()
    {
        DeviceId = "android-1",
        DeviceName = "Pixel Phone",
        Online = online,
        LastSeenMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 5_000
    };

    private static RemotePeerPresenceInfo StaleRemote() => new()
    {
        DeviceId = "android-1",
        DeviceName = "Pixel Phone",
        Online = true,
        LastSeenMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 120_000,
        IsStale = true
    };

    [Fact]
    public void TransitionA_LanDropsWithFreshFirebase_BecomesConnectedRemote()
    {
        var state = MobileConnectionManager.ResolveEffectiveState(
            MobileConnectionState.TemporarilyUnavailable,
            PairedDevice(),
            FreshRemote(online: true));

        Assert.Equal(MobileConnectionState.ConnectedRemote, state);
    }

    [Fact]
    public void TransitionB_RemoteToLanRestored_LanTakesPriority()
    {
        var state = MobileConnectionManager.ResolveEffectiveState(
            MobileConnectionState.Connected,
            PairedDevice(),
            FreshRemote(online: true));

        Assert.Equal(MobileConnectionState.Connected, state);
    }

    [Fact]
    public void TransitionC_LanDisconnectedAndFirebaseOffline_RemainsDisconnected()
    {
        var state = MobileConnectionManager.ResolveEffectiveState(
            MobileConnectionState.Disconnected,
            PairedDevice(),
            FreshRemote(online: false));

        Assert.Equal(MobileConnectionState.Disconnected, state);
    }

    [Fact]
    public void TransitionD_StaleFirebaseRecord_DoesNotBecomeConnectedRemote()
    {
        var state = MobileConnectionManager.ResolveEffectiveState(
            MobileConnectionState.Disconnected,
            PairedDevice(),
            StaleRemote());

        Assert.Equal(MobileConnectionState.Disconnected, state);
    }

    [Fact]
    public void TransitionE_StaleOrOfflineFirebase_NeverOverridesHealthyLan()
    {
        var state = MobileConnectionManager.ResolveEffectiveState(
            MobileConnectionState.Connected,
            PairedDevice(),
            StaleRemote());

        Assert.Equal(MobileConnectionState.Connected, state);
    }

    [Fact]
    public void TransitionF_MissingRemoteLink_IgnoresFreshFirebasePresence()
    {
        var state = MobileConnectionManager.ResolveEffectiveState(
            MobileConnectionState.Disconnected,
            PairedDevice(linkId: null),
            FreshRemote(online: true));

        Assert.Equal(MobileConnectionState.Disconnected, state);
    }

    [Fact]
    public void SelectBestPeerPresence_PrefersActiveOnlinePeerOverStaleOfflinePeer()
    {
        long nowMs = 1_700_000_100_000L;
        string json = $$"""
        {
          "win-self": { "presence": { "online": true, "lastSeen": {{nowMs - 1000}}, "deviceName": "KIIT2237" } },
          "android-old": { "presence": { "online": false, "lastSeen": {{nowMs - 500000}}, "deviceName": "OPPO CPH2519" } },
          "android-new": { "presence": { "online": true, "lastSeen": {{nowMs - 5000}}, "deviceName": "OPPO CPH2519" } }
        }
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        var selected = FirebasePresenceService.SelectBestPeerPresence(doc.RootElement, "win-self", nowMs);

        Assert.NotNull(selected);
        Assert.Equal("android-new", selected!.DeviceId);
        Assert.True(selected.Online);
        Assert.False(selected.IsStale);
    }
}
