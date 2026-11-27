using System;
using Orbit.Services.Mobile.Firebase;
using Xunit;

namespace Orbit.Tests;

public class RemoteCommandCryptoTests
{
    private const string TestSecretBase64 = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";

    [Fact]
    public void SignAndVerify_ValidCanonicalMessage_Succeeds()
    {
        string canonical = RemoteCommandCrypto.BuildCanonicalMessage(
            commandId: "cmd-123",
            linkId: "link-abc",
            senderDeviceId: "android-1",
            targetDeviceId: "win-1",
            commandType: "controls.volume.set",
            issuedAtMs: 1700000000000L,
            expiresAtMs: 1700000030000L,
            nonce: "nonce-001",
            canonicalPayloadJson: "{\"percentage\":75}");

        string sig = RemoteCommandCrypto.Sign(TestSecretBase64, canonical);
        Assert.False(string.IsNullOrWhiteSpace(sig));
        Assert.True(RemoteCommandCrypto.Verify(TestSecretBase64, canonical, sig));
    }

    [Fact]
    public void Verify_TamperedPayloadOrWrongSecret_Fails()
    {
        string canonical = RemoteCommandCrypto.BuildCanonicalMessage(
            "cmd-123", "link-abc", "android-1", "win-1", "controls.volume.set",
            1700000000000L, 1700000030000L, "nonce-001", "{\"percentage\":75}");

        string sig = RemoteCommandCrypto.Sign(TestSecretBase64, canonical);

        string tampered = RemoteCommandCrypto.BuildCanonicalMessage(
            "cmd-123", "link-abc", "android-1", "win-1", "controls.volume.set",
            1700000000000L, 1700000030000L, "nonce-001", "{\"percentage\":100}");

        Assert.False(RemoteCommandCrypto.Verify(TestSecretBase64, tampered, sig));
        Assert.False(RemoteCommandCrypto.Verify(TestSecretBase64, canonical, "invalid-base64=="));
    }

    [Fact]
    public void BoundedReplayCache_RejectsDuplicateCommandIdAndNonce()
    {
        var cache = new BoundedReplayCache(maxEntries: 10);
        long now = 1000L;

        Assert.True(cache.TryRegister("cmd-1", "nonce-1", now + 5000L, now));
        Assert.False(cache.TryRegister("cmd-1", "nonce-2", now + 5000L, now)); // duplicate commandId
        Assert.False(cache.TryRegister("cmd-2", "nonce-1", now + 5000L, now)); // replayed nonce
        Assert.True(cache.TryRegister("cmd-2", "nonce-2", now + 5000L, now));
    }
}
