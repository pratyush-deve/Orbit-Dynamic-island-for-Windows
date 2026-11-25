using System;
using System.Security.Cryptography;
using System.Text;

namespace Orbit.Services.Mobile;

/// <summary>
/// Minimal abstraction for protecting and unprotecting paired-device authentication credentials at rest.
/// </summary>
public interface ICredentialProtectionService
{
    /// <summary>
    /// Protects a plaintext credential string into a versioned ciphertext envelope (e.g., "dpapi:v1:&lt;base64&gt;").
    /// </summary>
    string Protect(string plaintext);

    /// <summary>
    /// Attempts to unprotect a stored credential string, or identifies legacy plaintext credentials for migration.
    /// Never returns ciphertext as plaintext.
    /// </summary>
    bool TryUnprotect(string protectedOrPlain, out string? plaintext, out bool wasPlaintext);
}

/// <summary>
/// Windows DPAPI implementation of <see cref="ICredentialProtectionService"/> using
/// <see cref="DataProtectionScope.CurrentUser"/> and fixed application-specific entropy.
/// </summary>
public sealed class DpapiCredentialProtectionService : ICredentialProtectionService
{
    public const string SchemePrefix = "dpapi:";
    public const string VersionPrefix = "dpapi:v1:";

    private static readonly byte[] ApplicationEntropy =
        "ORBIT.Mobile.PairedDevice.AuthToken.v1"u8.ToArray();

    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static DpapiCredentialProtectionService Shared { get; } = new();

    public string Protect(string plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
        {
            throw new ArgumentException("Credential value cannot be null or whitespace.", nameof(plaintext));
        }

        if (plaintext.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to double-encrypt a value that already carries a DPAPI prefix.");
        }

        byte[] plainBytes = StrictUtf8.GetBytes(plaintext);
        try
        {
            byte[] cipherBytes = ProtectedData.Protect(
                plainBytes,
                ApplicationEntropy,
                DataProtectionScope.CurrentUser);

            return VersionPrefix + Convert.ToBase64String(cipherBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public bool TryUnprotect(string protectedOrPlain, out string? plaintext, out bool wasPlaintext)
    {
        plaintext = null;
        wasPlaintext = false;

        if (string.IsNullOrWhiteSpace(protectedOrPlain))
        {
            return false;
        }

        // Any value starting with "dpapi:" is treated strictly as ciphertext and must never fall back to plaintext.
        if (protectedOrPlain.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (!protectedOrPlain.StartsWith(VersionPrefix, StringComparison.Ordinal))
            {
                // Unsupported or malformed DPAPI version tag
                return false;
            }

            string base64Payload = protectedOrPlain[VersionPrefix.Length..].Trim();
            if (string.IsNullOrEmpty(base64Payload))
            {
                return false;
            }

            byte[] cipherBytes;
            try
            {
                cipherBytes = Convert.FromBase64String(base64Payload);
            }
            catch (FormatException)
            {
                return false;
            }

            if (cipherBytes.Length == 0)
            {
                return false;
            }

            byte[]? plainBytes = null;
            try
            {
                plainBytes = ProtectedData.Unprotect(
                    cipherBytes,
                    ApplicationEntropy,
                    DataProtectionScope.CurrentUser);

                string decoded = StrictUtf8.GetString(plainBytes);
                if (string.IsNullOrWhiteSpace(decoded))
                {
                    return false;
                }

                plaintext = decoded;
                wasPlaintext = false;
                return true;
            }
            catch (CryptographicException)
            {
                plaintext = null;
                wasPlaintext = false;
                return false;
            }
            catch (DecoderFallbackException)
            {
                plaintext = null;
                wasPlaintext = false;
                return false;
            }
            finally
            {
                if (plainBytes != null)
                {
                    CryptographicOperations.ZeroMemory(plainBytes);
                }
            }
        }

        // Legacy unencrypted token
        plaintext = protectedOrPlain;
        wasPlaintext = true;
        return true;
    }
}
