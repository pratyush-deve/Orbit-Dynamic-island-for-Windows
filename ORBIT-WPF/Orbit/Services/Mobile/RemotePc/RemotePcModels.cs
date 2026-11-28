using System;

namespace Orbit.Services.Mobile.RemotePc;

public sealed record RemotePcQualityProfile(
    string Name,
    int MaxWidth,
    int MaxHeight,
    int TargetFps,
    int BitrateBps)
{
    public static RemotePcQualityProfile Lightweight720p30 { get; } =
        new("Lightweight (720p 30fps)", 1280, 720, 30, 2_000_000);

    public static RemotePcQualityProfile Balanced1080p30 { get; } =
        new("Balanced (1080p 30fps)", 1920, 1080, 30, 5_000_000);

    public static RemotePcQualityProfile High1080p60 { get; } =
        new("High (1080p 60fps)", 1920, 1080, 60, 10_000_000);

    /// <summary>
    /// Computes aspect-ratio-preserving even dimensions (required by NV12 / H.264 encoders)
    /// clamped within [MaxWidth, MaxHeight].
    /// </summary>
    public (int Width, int Height) ComputeEncodedDimensions(int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            return (Math.Max(2, MaxWidth & ~1), Math.Max(2, MaxHeight & ~1));

        double scale = Math.Min(
            1.0,
            Math.Min((double)MaxWidth / sourceWidth, (double)MaxHeight / sourceHeight));

        int w = Math.Max(2, ((int)Math.Round(sourceWidth * scale)) & ~1);
        int h = Math.Max(2, ((int)Math.Round(sourceHeight * scale)) & ~1);
        return (w, h);
    }
}

public sealed record EncodedVideoFrame(
    byte[] Data,
    long TimestampHns,
    bool IsKeyFrame,
    int Width,
    int Height);

public sealed record RemotePcCaptureAndEncodeStats(
    long FramesCaptured,
    long FramesEncoded,
    long FramesDropped,
    long BytesEncoded,
    bool IsHardwareAccelerated,
    string EncoderName,
    int SourceWidth,
    int SourceHeight,
    int EncodedWidth,
    int EncodedHeight);
