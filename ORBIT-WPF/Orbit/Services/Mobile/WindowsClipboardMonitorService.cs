using System;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Orbit.Core;
using Orbit.Models;

namespace Orbit.Services.Mobile;

public interface IWindowsClipboardMonitorService : IDisposable
{
    void Initialize(IntPtr hwnd);
    void OnClipboardUpdate();
    Task PushToConnectedMobileAsync(MobileClipboardItem item);
}

public sealed class WindowsClipboardMonitorService : IWindowsClipboardMonitorService
{
    private const string LogCategory = "WINDOWS_CLIPBOARD_MONITOR";
    public const int WM_CLIPBOARDUPDATE = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private readonly IMobileClipboardService _clipboardService;
    private readonly IMobileConnectionManager _connectionManager;
    private readonly HttpClient _httpClient;
    private IntPtr _hwnd = IntPtr.Zero;
    private bool _isListening;

    public WindowsClipboardMonitorService(
        IMobileClipboardService clipboardService,
        IMobileConnectionManager connectionManager)
    {
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    }

    public void Initialize(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        _hwnd = hwnd;

        try
        {
            if (!_isListening)
            {
                bool success = AddClipboardFormatListener(_hwnd);
                _isListening = success;
                OrbitLogger.Info(LogCategory, $"AddClipboardFormatListener registered on HWND 0x{_hwnd.ToInt64():X}. Success = {success}");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to register AddClipboardFormatListener: {ex.Message}");
        }
    }

    public void OnClipboardUpdate()
    {
        try
        {
            if (!_clipboardService.IsSyncEnabled)
            {
                OrbitLogger.Debug(LogCategory, "Ignoring clipboard change: sync is disabled.");
                return;
            }

            // Must check if text format is available
            if (!System.Windows.Clipboard.ContainsText())
            {
                return;
            }

            string text = System.Windows.Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            // Echo prevention: if this text came from the phone, skip sending it back!
            if (_clipboardService.IsLastReceivedFromPhone(text))
            {
                OrbitLogger.Debug(LogCategory, "Echo prevention: clipboard content matches last received from phone. Skipping broadcast.");
                return;
            }

            // Duplicate prevention: if identical to last sent to phone, skip
            if (_clipboardService.IsLastSentToPhone(text))
            {
                OrbitLogger.Debug(LogCategory, "Duplicate prevention: clipboard content already transmitted to phone.");
                return;
            }

            _clipboardService.RecordSentToPhone(text);

            bool isUrl = text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            var item = new MobileClipboardItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Type = isUrl ? MobileClipboardType.Url : MobileClipboardType.Text,
                TextContent = text,
                UrlContent = isUrl ? text : null,
                Timestamp = DateTime.UtcNow,
                DeviceOrigin = "Windows",
                ContentHash = MobileClipboardItem.ComputeHash(text)
            };

            // Add to Windows local history
            _clipboardService.AddItem(item);
            OrbitLogger.Info(LogCategory, $"Windows clipboard changed: {item.Type} ({item.PreviewText.Length} chars). Broadcasting to phone...");

            // Non-blocking network transmission
            _ = Task.Run(() => PushToConnectedMobileAsync(item));
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error handling Windows clipboard update: {ex.Message}");
        }
    }

    public async Task PushToConnectedMobileAsync(MobileClipboardItem item)
    {
        try
        {
            var device = _connectionManager.ActiveDevice;
            if (device == null || !device.IsOnline || string.IsNullOrWhiteSpace(device.IpAddress))
            {
                OrbitLogger.Debug(LogCategory, "No active/online mobile device with IP to receive clipboard push.");
                return;
            }

            int port = device.ReceiverPort > 0 ? device.ReceiverPort : 8768;
            string url = $"http://{device.IpAddress}:{port}/api/mobile/clipboard/from-windows";

            var payload = new
            {
                id = item.Id,
                type = item.Type.ToString(),
                textContent = item.TextContent,
                urlContent = item.UrlContent,
                timestamp = new DateTimeOffset(item.Timestamp).ToUnixTimeMilliseconds(),
                deviceOrigin = "Windows",
                contentHash = item.ContentHash
            };

            string json = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

            if (!string.IsNullOrWhiteSpace(device.AuthToken))
            {
                request.Headers.Add("Authorization", $"Bearer {device.AuthToken}");
            }

            var response = await _httpClient.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                OrbitLogger.Info(LogCategory, $"Successfully pushed Windows clipboard item {item.Id} to phone at {device.IpAddress}:{port} (HTTP {response.StatusCode})");
            }
            else
            {
                OrbitLogger.Warn(LogCategory, $"Phone returned HTTP {response.StatusCode} on clipboard push from Windows");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to push clipboard to phone: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_isListening && _hwnd != IntPtr.Zero)
        {
            try
            {
                RemoveClipboardFormatListener(_hwnd);
                _isListening = false;
                OrbitLogger.Info(LogCategory, "RemoveClipboardFormatListener unhooked successfully.");
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error in RemoveClipboardFormatListener: {ex.Message}");
            }
        }
        _httpClient.Dispose();
    }
}
