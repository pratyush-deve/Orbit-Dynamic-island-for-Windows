using System;
using System.IO;
using System.Text.Json;

namespace Orbit.Services.Mobile.Firebase;

/// <summary>
/// Public Firebase client configuration for ORBIT Windows (no privileged credentials).
/// Supports optional local override via ORBIT_FIREBASE_WEB_API_KEY or %LOCALAPPDATA%\ORBIT\firebase_client.json.
/// </summary>
public static class FirebaseClientConfig
{
    public const string ProjectId = "orbit-4c44d";
    public const string DatabaseUrl = "https://orbit-4c44d-default-rtdb.asia-southeast1.firebasedatabase.app";
    public const string StorageBucket = "orbit-4c44d.firebasestorage.app";
    public const string StorageApiBaseUrl = "https://firebasestorage.googleapis.com/v0/b/orbit-4c44d.firebasestorage.app/o";
    private const string DefaultClientApiKey = "AIzaSyAGSaqej65O-8GMk7aXobcJh2pfTMXVxIA";

    public static string WebApiKey => ResolveWebApiKey();

    public static string ResolveWebApiKey()
    {
        var envKey = Environment.GetEnvironmentVariable("ORBIT_FIREBASE_WEB_API_KEY");
        if (!string.IsNullOrWhiteSpace(envKey))
            return envKey.Trim();

        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ORBIT",
                "firebase_client.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("webApiKey", out var prop))
                {
                    var val = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(val))
                        return val.Trim();
                }
            }
        }
        catch
        {
            // Fall back to default client identifier.
        }

        return DefaultClientApiKey;
    }
}
