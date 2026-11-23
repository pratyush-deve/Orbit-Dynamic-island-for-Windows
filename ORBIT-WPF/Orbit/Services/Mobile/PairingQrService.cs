using System;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Orbit.Models;
using QRCoder;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Pen = System.Windows.Media.Pen;

namespace Orbit.Services.Mobile;

public interface IPairingQrService
{
    string GeneratePayloadJson(MobilePairingSession session);
    ImageSource GenerateQrImage(MobilePairingSession session, int size = 280);
}

public sealed class PairingQrService : IPairingQrService
{
    public string GeneratePayloadJson(MobilePairingSession session)
    {
        var payload = new MobilePairingQrPayload
        {
            Version = 1,
            SessionId = session.SessionId,
            Endpoint = session.EndpointUrl,
            Nonce = session.Nonce,
            Fingerprint = session.Fingerprint,
            ExpiresAtUnix = new DateTimeOffset(session.ExpiresAt).ToUnixTimeSeconds()
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = false
        });
    }

    public ImageSource GenerateQrImage(MobilePairingSession session, int size = 280)
    {
        string json = GeneratePayloadJson(session);

        using var generator = new QRCodeGenerator();
        // Error correction Level Q (25% error recovery) gives the ideal density and camera readability
        using var qrCodeData = generator.CreateQrCode(json, QRCodeGenerator.ECCLevel.Q);

        var matrix = qrCodeData.ModuleMatrix;
        int moduleCount = matrix.Count;
        if (moduleCount == 0) return new BitmapImage();

        // Standard QR code specification mandates at least 4 modules of quiet zone
        int quietZone = 4;
        int totalModules = moduleCount + (quietZone * 2);

        // High-resolution integer-aligned scaling to eliminate interpolation and bitmap blurring
        // For 280 DIP display, target ~840-1120 physical pixels (supports 100% to 200% DPI scaling)
        int pixelsPerModule = Math.Max(12, (int)Math.Ceiling(840.0 / totalModules));
        int pixelWidth = totalModules * pixelsPerModule;
        int pixelHeight = pixelWidth;

        int stride = pixelWidth * 4; // 32bpp BGRA
        byte[] pixels = new byte[pixelHeight * stride];

        // 1. Fill entire card background with pure white (0xFFFFFFFF)
        Array.Fill<byte>(pixels, 0xFF);

        // 2. Render pure black QR modules with perfect integer alignment and strong contrast
        // No center logo overlay, no rounded modules, no shadows to maximize smartphone camera detection
        for (int r = 0; r < moduleCount; r++)
        {
            for (int c = 0; c < moduleCount; c++)
            {
                if (matrix[r][c])
                {
                    int startY = (r + quietZone) * pixelsPerModule;
                    int startX = (c + quietZone) * pixelsPerModule;

                    for (int y = 0; y < pixelsPerModule; y++)
                    {
                        int rowOffset = (startY + y) * stride;
                        for (int x = 0; x < pixelsPerModule; x++)
                        {
                            int byteIdx = rowOffset + ((startX + x) * 4);
                            pixels[byteIdx + 0] = 0x00; // Blue
                            pixels[byteIdx + 1] = 0x00; // Green
                            pixels[byteIdx + 2] = 0x00; // Red
                            pixels[byteIdx + 3] = 0xFF; // Alpha
                        }
                    }
                }
            }
        }

        var bitmap = BitmapSource.Create(
            pixelWidth,
            pixelHeight,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            stride);

        bitmap.Freeze();
        return bitmap;
    }
}
