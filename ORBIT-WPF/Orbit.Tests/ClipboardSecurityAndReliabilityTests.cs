using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Mobile;
using Orbit.Services.Mobile.Firebase;
using Xunit;

namespace Orbit.Tests;

public class ClipboardSecurityAndReliabilityTests
{
    private const string TestSecret = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private const string WrongSecret = "AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE=";
    private const string LinkId = "link-xyz";
    private const string WinId = "win-device-1";
    private const string AndroidId = "android-device-1";
    private static readonly byte[] DeterministicNonce = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };

    [Fact]
    public void Protocol_DeterministicInteroperabilityVector_RoundTrips()
    {
        long issued = 1_700_000_000_000L;
        var env = ClipboardCrypto.EncryptAndSign(
            TestSecret, LinkId, WinId, AndroidId,
            "Hello ORBIT 🚀\nLine 2",
            eventId: "evt-fixed-1",
            issuedAtMs: issued,
            deterministicNonce: DeterministicNonce);

        Assert.Equal("AQIDBAUGBwgJCgsM", env.Nonce);
        Assert.Equal("text/plain", env.ContentType);

        var res = ClipboardCrypto.VerifyAndDecrypt(
            env, TestSecret, LinkId, AndroidId, WinId, nowMs: issued + 5_000L);

        Assert.True(res.Success);
        Assert.Equal("Hello ORBIT 🚀\nLine 2", res.Plaintext);
    }

    [Fact]
    public void Protocol_RejectsInvalidSignatureAndWrongSecret()
    {
        long issued = 1_700_000_000_000L;
        var env = ClipboardCrypto.EncryptAndSign(TestSecret, LinkId, WinId, AndroidId, "secret text", issuedAtMs: issued);

        var wrongSecretRes = ClipboardCrypto.VerifyAndDecrypt(env, WrongSecret, LinkId, AndroidId, WinId, nowMs: issued + 1000);
        Assert.False(wrongSecretRes.Success);
        Assert.Equal(ClipboardValidationError.InvalidSignature, wrongSecretRes.Error);

        env.Signature = Convert.ToBase64String(new byte[32]);
        var tamperedSigRes = ClipboardCrypto.VerifyAndDecrypt(env, TestSecret, LinkId, AndroidId, WinId, nowMs: issued + 1000);
        Assert.False(tamperedSigRes.Success);
        Assert.Equal(ClipboardValidationError.InvalidSignature, tamperedSigRes.Error);
    }

    [Fact]
    public void Protocol_RejectsRoutingExpiryClockSkewAndNonceErrors()
    {
        long issued = 1_700_000_000_000L;
        var env = ClipboardCrypto.EncryptAndSign(TestSecret, LinkId, WinId, AndroidId, "hello", issuedAtMs: issued);

        Assert.Equal(ClipboardValidationError.InvalidLinkId,
            ClipboardCrypto.VerifyAndDecrypt(env, TestSecret, "other-link", AndroidId, WinId, nowMs: issued).Error);
        Assert.Equal(ClipboardValidationError.InvalidTargetDevice,
            ClipboardCrypto.VerifyAndDecrypt(env, TestSecret, LinkId, "other-target", WinId, nowMs: issued).Error);
        Assert.Equal(ClipboardValidationError.UnauthorizedSender,
            ClipboardCrypto.VerifyAndDecrypt(env, TestSecret, LinkId, AndroidId, "other-sender", nowMs: issued).Error);
        Assert.Equal(ClipboardValidationError.ExpiredEvent,
            ClipboardCrypto.VerifyAndDecrypt(env, TestSecret, LinkId, AndroidId, WinId, nowMs: issued + 95_000L).Error);
        Assert.Equal(ClipboardValidationError.FutureTimestamp,
            ClipboardCrypto.VerifyAndDecrypt(env, TestSecret, LinkId, AndroidId, WinId, nowMs: issued - 40_000L).Error);

        env.Nonce = Convert.ToBase64String(new byte[8]);
        Assert.Equal(ClipboardValidationError.InvalidNonce,
            ClipboardCrypto.VerifyAndDecrypt(env, TestSecret, LinkId, AndroidId, WinId, nowMs: issued).Error);
    }

    [Fact]
    public void Protocol_Enforces64KbUtf8Boundary()
    {
        string exact64Kb = new string('a', 65_536);
        string over64Kb = new string('a', 65_537);
        // 3-byte UTF-8 char '€': 21,846 * 3 = 65,538 bytes (> 64 KB even though char count is 21,846)
        string unicodeOver64Kb = new string('€', 21_846);

        Assert.True(ClipboardCrypto.IsValidPlaintextSize(exact64Kb, out int exactBytes));
        Assert.Equal(65_536, exactBytes);

        Assert.False(ClipboardCrypto.IsValidPlaintextSize(over64Kb, out _));
        Assert.False(ClipboardCrypto.IsValidPlaintextSize(unicodeOver64Kb, out int uniBytes));
        Assert.True(uniBytes > 65_536);

        var env = ClipboardCrypto.EncryptAndSign(TestSecret, LinkId, WinId, AndroidId, exact64Kb);
        var res = ClipboardCrypto.VerifyAndDecrypt(env, TestSecret, LinkId, AndroidId, WinId, nowMs: env.IssuedAtMs);
        Assert.True(res.Success);

        Assert.Throws<ArgumentException>(() =>
            ClipboardCrypto.EncryptAndSign(TestSecret, LinkId, WinId, AndroidId, over64Kb));
    }

    [Fact]
    public void ReplayCache_PersistsAcrossRestartAndRejectsDuplicates()
    {
        string path = Path.Combine(Path.GetTempPath(), $"orbit_replay_{Guid.NewGuid():N}.json");
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var cache1 = new PersistentClipboardReplayCache(path, maxEntries: 256);
            Assert.True(cache1.TryRegister("evt-1", "nonce-1", now + 60_000, now));
            Assert.False(cache1.TryRegister("evt-1", "nonce-2", now + 60_000, now));
            Assert.False(cache1.TryRegister("evt-2", "nonce-1", now + 60_000, now));

            // Simulate restart
            var cache2 = new PersistentClipboardReplayCache(path, maxEntries: 256);
            Assert.False(cache2.TryRegister("evt-1", "nonce-3", now + 60_000, now + 1000));
            Assert.False(cache2.TryRegister("evt-3", "nonce-1", now + 60_000, now + 1000));
            Assert.True(cache2.TryRegister("evt-4", "nonce-4", now + 60_000, now + 1000));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LoopGuard_SuppressesEchoAndAllowsRecopyAfterExpiry()
    {
        long t0 = 1_700_000_000_000L;
        var guard = new ClipboardLoopGuard(dedupWindowMs: 5_000);

        Assert.True(guard.TryBeginRemoteApply("evt-1", "copied from phone", t0));
        // Duplicate across transports is rejected
        Assert.False(guard.TryBeginRemoteApply("evt-1", "copied from phone", t0 + 100));
        // Outgoing echo suppressed during window
        Assert.True(guard.ShouldSuppressOutgoing("copied from phone", t0 + 1_000));
        // Allowed after dedup window expires
        Assert.False(guard.ShouldSuppressOutgoing("copied from phone", t0 + 6_000));
    }

    [Fact]
    public void MobileClipboardService_DefaultsToDisabled()
    {
        var svc = new MobileClipboardService();
        Assert.False(svc.IsSyncEnabled);
    }

    [Fact]
    public async Task WindowsClipboardMonitor_RetriesComExceptionAndDebouncesAndRejectsOversized()
    {
        var svc = new MobileClipboardService();
        svc.SetSyncEnabled(true);
        var connMgr = new FakeConnectionManager();

        int readerCalls = 0;
        var pushed = new List<string>();
        var monitor = new WindowsClipboardMonitorService(
            svc,
            connMgr,
            clipboardTextReader: () =>
            {
                readerCalls++;
                if (readerCalls < 3) throw new COMException("CLIPBRD_E_CANT_OPEN", unchecked((int)0x800401D0));
                return "retried text";
            },
            pushHandler: item =>
            {
                pushed.Add(item.TextContent ?? "");
                return Task.CompletedTask;
            },
            debounceMs: 30);

        // Rapid burst -> coalesced into 1
        monitor.OnClipboardUpdate();
        monitor.OnClipboardUpdate();
        await Task.Delay(350);

        Assert.Single(pushed);
        Assert.Equal("retried text", pushed[0]);
        Assert.Equal(3, readerCalls);

        // Oversized rejected
        var oversizedMonitor = new WindowsClipboardMonitorService(
            svc,
            connMgr,
            clipboardTextReader: () => new string('x', 65_537),
            pushHandler: item =>
            {
                pushed.Add(item.TextContent ?? "");
                return Task.CompletedTask;
            },
            debounceMs: 10);
        await oversizedMonitor.ProcessClipboardUpdateAsync();
        Assert.Single(pushed);

        // Disabled -> transmits nothing
        svc.SetSyncEnabled(false);
        var disabledMonitor = new WindowsClipboardMonitorService(
            svc,
            connMgr,
            clipboardTextReader: () => "should not send",
            pushHandler: item =>
            {
                pushed.Add(item.TextContent ?? "");
                return Task.CompletedTask;
            },
            debounceMs: 10);
        await disabledMonitor.ProcessClipboardUpdateAsync();
        Assert.Single(pushed);
    }

    [Fact]
    public async Task WindowsClipboardMonitor_FallsBackToFirebaseWhenRemoteConnected()
    {
        var svc = new MobileClipboardService();
        svc.SetSyncEnabled(true);
        var connMgr = new FakeConnectionManager
        {
            StateOverride = MobileConnectionState.ConnectedRemote,
            DeviceOverride = new MobileDevice
            {
                DeviceId = AndroidId,
                DeviceName = "Pixel",
                IsOnline = true,
                RemoteLinkId = LinkId,
                RemoteSharedSecret = TestSecret
            }
        };
        var fakeRemote = new FakeFirebaseRemoteSyncService();
        var monitor = new WindowsClipboardMonitorService(
            svc,
            connMgr,
            firebaseRemoteSyncService: fakeRemote,
            clipboardTextReader: () => "remote fallback text",
            debounceMs: 10);

        await monitor.ProcessClipboardUpdateAsync();

        Assert.Single(fakeRemote.SentEnvelopes);
        var env = fakeRemote.SentEnvelopes[0];
        Assert.Equal(LinkId, env.LinkId);
        Assert.Equal(AndroidId, env.TargetDeviceId);

        var decrypted = ClipboardCrypto.VerifyAndDecrypt(
            env, TestSecret, LinkId, AndroidId, env.SenderDeviceId, nowMs: env.IssuedAtMs);
        Assert.True(decrypted.Success);
        Assert.Equal("remote fallback text", decrypted.Plaintext);
    }

    [Fact]
    public void FirebaseClientConfig_SupportsEnvOverrideAndRestoresDefault()
    {
        string? prev = Environment.GetEnvironmentVariable("ORBIT_FIREBASE_WEB_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("ORBIT_FIREBASE_WEB_API_KEY", "test-override-key");
            Assert.Equal("test-override-key", FirebaseClientConfig.ResolveWebApiKey());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORBIT_FIREBASE_WEB_API_KEY", prev);
        }
    }

    [Fact]
    public void FirebaseRules_EnforceRecipientSpecificAuthStagedAppliedRejectedAndDeviceBinding()
    {
        var acl = new HashSet<string> { "win-uid", "android-uid", "third-acl-uid" };
        var deviceOwners = new Dictionary<string, string>
        {
            [WinId] = "win-uid",
            [AndroidId] = "android-uid",
            ["other-dev"] = "third-acl-uid"
        };
        long now = 1_700_000_000_000L;
        var evt = new RuleEvent("evt-1", LinkId, "win-uid", "android-uid", WinId, AndroidId, "text/plain", 128, "sig", "nonce", now, now + 60_000);

        // 1. Read access
        Assert.True(CanReadLink("win-uid", acl));
        Assert.True(CanReadLink("android-uid", acl));
        Assert.False(CanReadLink("stranger-uid", acl));

        // 2. Event creation & forged deviceId rejection
        Assert.True(CanWriteEvent("win-uid", acl, deviceOwners, existing: null, next: evt, ack: null, nowMs: now));
        Assert.False(CanWriteEvent("android-uid", acl, deviceOwners, existing: null, next: evt, ack: null, nowMs: now));
        // Forged senderDeviceId (owned by third-acl-uid, not win-uid)
        Assert.False(CanWriteEvent("win-uid", acl, deviceOwners, existing: null, next: evt with { SenderDeviceId = "other-dev" }, ack: null, nowMs: now));
        // Forged targetDeviceId (owned by third-acl-uid, not android-uid)
        Assert.False(CanWriteEvent("win-uid", acl, deviceOwners, existing: null, next: evt with { TargetDeviceId = "other-dev" }, ack: null, nowMs: now));

        // 3. Modification after creation rejected
        Assert.False(CanWriteEvent("win-uid", acl, deviceOwners, existing: evt, next: evt with { EncryptedPayloadLen = 200 }, ack: null, nowMs: now));

        // 4. Unrelated ACL member & sender CANNOT ack; only intended recipient CAN ack
        var stagedAck = new RuleAck("evt-1", "android-uid", "Staged", now + 1_000);
        var appliedAck = new RuleAck("evt-1", "android-uid", "Applied", now + 2_000);
        var rejectedAck = new RuleAck("evt-1", "android-uid", "Rejected", now + 2_000);

        Assert.False(CanWriteAck("win-uid", "win-uid", acl, evt, existingAck: null, nextAck: new RuleAck("evt-1", "win-uid", "Applied", now + 1_000)));
        Assert.False(CanWriteAck("third-acl-uid", "win-uid", acl, evt, existingAck: null, nextAck: new RuleAck("evt-1", "third-acl-uid", "Applied", now + 1_000)));
        Assert.True(CanWriteAck("android-uid", "win-uid", acl, evt, existingAck: null, nextAck: stagedAck));

        // Staged -> Applied allowed; Staged event CANNOT be deleted yet
        Assert.False(CanWriteEvent("android-uid", acl, deviceOwners, existing: evt, next: null, ack: stagedAck, nowMs: now + 2_000));
        Assert.True(CanWriteAck("android-uid", "win-uid", acl, evt, existingAck: stagedAck, nextAck: appliedAck));
        Assert.True(CanWriteAck("android-uid", "win-uid", acl, evt, existingAck: stagedAck, nextAck: rejectedAck));

        // Applied -> Rejected modification rejected
        Assert.False(CanWriteAck("android-uid", "win-uid", acl, evt, existingAck: appliedAck, nextAck: rejectedAck));

        // Unrelated ACL member & sender CANNOT delete after ack; intended recipient CAN delete after Applied
        Assert.False(CanWriteEvent("third-acl-uid", acl, deviceOwners, existing: evt, next: null, ack: appliedAck, nowMs: now + 5_000));
        Assert.False(CanWriteEvent("win-uid", acl, deviceOwners, existing: evt, next: null, ack: appliedAck, nowMs: now + 5_000));
        Assert.True(CanWriteEvent("android-uid", acl, deviceOwners, existing: evt, next: null, ack: appliedAck, nowMs: now + 5_000));

        // Expired event (> expiresAtMs + 30_000) CAN be cleaned up; unexpired cannot
        Assert.False(CanWriteEvent("win-uid", acl, deviceOwners, existing: evt, next: null, ack: null, nowMs: now + 65_000));
        Assert.True(CanWriteEvent("win-uid", acl, deviceOwners, existing: evt, next: null, ack: null, nowMs: now + 95_000));
    }

    private sealed record RuleEvent(
        string EventId, string LinkId, string SenderUid, string TargetUid, string SenderDeviceId, string TargetDeviceId,
        string ContentType, int EncryptedPayloadLen, string Signature, string Nonce, long IssuedAtMs, long ExpiresAtMs);

    private sealed record RuleAck(string EventId, string AckedByUid, string Status, long AckedAtMs);

    private static bool CanReadLink(string? uid, HashSet<string> acl) =>
        !string.IsNullOrEmpty(uid) && acl.Contains(uid);

    private static bool CanWriteEvent(
        string? uid, HashSet<string> acl, Dictionary<string, string> deviceOwners,
        RuleEvent? existing, RuleEvent? next, RuleAck? ack, long nowMs)
    {
        if (string.IsNullOrEmpty(uid) || !acl.Contains(uid)) return false;
        if (existing == null && next != null)
        {
            return next.SenderUid == uid &&
                   !string.IsNullOrEmpty(next.TargetUid) &&
                   next.TargetUid != uid &&
                   acl.Contains(next.TargetUid) &&
                   deviceOwners.TryGetValue(next.SenderDeviceId, out var sOwner) && sOwner == uid &&
                   deviceOwners.TryGetValue(next.TargetDeviceId, out var tOwner) && tOwner == next.TargetUid &&
                   next.LinkId == LinkId &&
                   !string.IsNullOrEmpty(next.EventId) &&
                   next.SenderDeviceId != next.TargetDeviceId &&
                   next.ContentType == "text/plain" &&
                   next.EncryptedPayloadLen > 0 &&
                   next.EncryptedPayloadLen <= 92000 &&
                   !string.IsNullOrEmpty(next.Signature) &&
                   !string.IsNullOrEmpty(next.Nonce) &&
                   next.ExpiresAtMs >= next.IssuedAtMs &&
                   next.ExpiresAtMs <= next.IssuedAtMs + 60000;
        }
        if (existing != null && next == null)
        {
            bool recipientAfterAck = existing.TargetUid == uid && ack != null && ack.AckedByUid == uid &&
                                     (ack.Status == "Applied" || ack.Status == "Rejected");
            bool expiredCleanup = nowMs > existing.ExpiresAtMs + 30000;
            return recipientAfterAck || expiredCleanup;
        }
        return false;
    }

    private static bool CanWriteAck(string? uid, string ownerUid, HashSet<string> acl, RuleEvent? evt, RuleAck? existingAck, RuleAck? nextAck)
    {
        if (string.IsNullOrEmpty(uid) || !acl.Contains(uid)) return false;
        if (existingAck == null && nextAck != null)
        {
            return evt != null &&
                   evt.TargetUid == uid &&
                   nextAck.AckedByUid == uid &&
                   nextAck.EventId == evt.EventId &&
                   (nextAck.Status == "Staged" || nextAck.Status == "Applied" || nextAck.Status == "Rejected");
        }
        if (existingAck != null && nextAck != null)
        {
            return existingAck.AckedByUid == uid &&
                   existingAck.Status == "Staged" &&
                   nextAck.AckedByUid == uid &&
                   nextAck.EventId == evt?.EventId &&
                   (nextAck.Status == "Applied" || nextAck.Status == "Rejected");
        }
        if (existingAck != null && nextAck == null)
        {
            return evt == null && (existingAck.AckedByUid == uid || ownerUid == uid);
        }
        return false;
    }

    private sealed class FakeFirebaseRemoteSyncService : IFirebaseRemoteSyncService
    {
        public List<ClipboardEventEnvelope> SentEnvelopes { get; } = new();
        public void Start(string linkId) { }
        public void Stop() { }
        public Task PublishControlsSnapshotNowAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> SendClipboardEnvelopeAsync(ClipboardEventEnvelope envelope, CancellationToken ct = default)
        {
            SentEnvelopes.Add(envelope);
            return Task.FromResult(true);
        }
        public void Dispose() { }
    }

    private sealed class FakeConnectionManager : IMobileConnectionManager
    {
        public MobileConnectionState StateOverride { get; set; } = MobileConnectionState.Connected;
        public MobileDevice? DeviceOverride { get; set; } = new() { DeviceId = "android-1", IsOnline = true };
        public bool IsConnected => StateOverride == MobileConnectionState.Connected || StateOverride == MobileConnectionState.ConnectedRemote;
        public MobileConnectionState ConnectionState => StateOverride;
        public MobileDevice? ActiveDevice => DeviceOverride;
        public DateTime? LastSuccessfulCommunication => DateTime.UtcNow;
        public string? CurrentSessionId => "s1";
        public long CurrentSessionEpoch => 1;
        public int MissedHeartbeatThreshold { get; set; } = 2;
        public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(4);
        public event Action<MobileConnectionState, MobileDevice?>? ConnectionStateChanged { add { } remove { } }
        public event Action<bool, MobileDevice?>? SimpleConnectionStateChanged { add { } remove { } }
        public void SetConnectedDevice(MobileDevice device) { }
        public void RecordCommunicationSuccess(string deviceId) { }
        public bool ValidateIncomingTelemetry(string deviceId, string? sessionId, long epoch) => true;
        public bool ValidateSession(string? sessionId, long epoch) => true;
        public void InvalidateActiveSession() { }
        public Task ConnectAsync(string deviceId) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task ReconnectAsync(string deviceId) => Task.CompletedTask;
        public void ForgetDevice(string deviceId) { }
        public void Dispose() { }
    }
}
