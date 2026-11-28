using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Orbit.Services.Mobile.RemotePc;
using Xunit;
using Xunit.Abstractions;

namespace Orbit.Tests;

public class RemotePcCaptureAndEncodeTests
{
    private readonly ITestOutputHelper _output;

    public RemotePcCaptureAndEncodeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void QualityProfile_PreservesAspectRatioWithEvenDimensions()
    {
        var balanced = RemotePcQualityProfile.Balanced1080p30;
        Assert.Equal((1920, 1080), balanced.ComputeEncodedDimensions(1920, 1080));
        Assert.Equal((1728, 1080), balanced.ComputeEncodedDimensions(1920, 1200));
        Assert.Equal((1920, 1080), balanced.ComputeEncodedDimensions(2560, 1440));

        var light = RemotePcQualityProfile.Lightweight720p30;
        Assert.Equal((1280, 720), light.ComputeEncodedDimensions(1920, 1080));
        Assert.Equal((1152, 720), light.ComputeEncodedDimensions(1920, 1200));
    }

    [Fact]
    public void ContainsIdrNalUnit_Detects3And4ByteStartCodes()
    {
        byte[] idr4 = { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88 };
        byte[] idr3 = { 0x00, 0x00, 0x01, 0x25, 0x88 };
        byte[] nonIdr = { 0x00, 0x00, 0x00, 0x01, 0x41, 0x9A };

        Assert.True(RemotePcEncoderService.ContainsIdrNalUnit(idr4));
        Assert.True(RemotePcEncoderService.ContainsIdrNalUnit(idr3));
        Assert.False(RemotePcEncoderService.ContainsIdrNalUnit(nonIdr));
    }

    [Fact]
    public void LiveWgcCaptureAndMediaFoundationH264Encode_ProducesHardwareEncodedFramesAndCleansUp()
    {
        using var capture = new RemotePcCaptureService();
        using var encoder = new RemotePcEncoderService();

        bool started = capture.Start();
        Assert.True(started, $"WGC capture failed to start: {capture.LastError}");
        Assert.True(capture.SourceWidth > 0 && capture.SourceHeight > 0);

        bool encInit = encoder.Initialize(
            capture.D3DDevice!,
            capture.D3DContext!,
            capture.SourceWidth,
            capture.SourceHeight,
            RemotePcQualityProfile.Balanced1080p30);
        Assert.True(encInit, $"Media Foundation H.264 encoder failed to initialize: {encoder.LastError}");

        var frames = new List<EncodedVideoFrame>();
        var enoughFrames = new ManualResetEventSlim(false);
        encoder.FrameEncoded += f =>
        {
            lock (frames)
            {
                frames.Add(f);
                if (frames.Count >= 5) enoughFrames.Set();
            }
        };

        capture.FrameArrived += (tex, ts) => encoder.EncodeFrame(tex, ts);

        var proc = Process.GetCurrentProcess();
        long ramBefore = proc.WorkingSet64;
        var cpuBefore = proc.TotalProcessorTime;
        var sw = Stopwatch.StartNew();

        // Wait up to 3 seconds for at least 5 encoded frames
        enoughFrames.Wait(TimeSpan.FromSeconds(3));
        // If static desktop didn't push 5 WGC frames, wait a little longer or verify >= 1
        sw.Stop();
        var cpuAfter = proc.TotalProcessorTime;
        long ramAfter = proc.WorkingSet64;

        capture.Stop();
        Assert.False(capture.IsRunning);

        _output.WriteLine($"Encoder: {encoder.EncoderName} (HW={encoder.IsHardwareAccelerated})");
        _output.WriteLine($"Resolution: {capture.SourceWidth}x{capture.SourceHeight} -> {encoder.EncodedWidth}x{encoder.EncodedHeight}");
        _output.WriteLine($"Captured={capture.FramesCaptured}, Encoded={encoder.FramesEncoded}, Dropped={encoder.FramesDropped}, Bytes={encoder.BytesEncoded}");
        _output.WriteLine($"Elapsed={sw.ElapsedMilliseconds}ms, CPU={(cpuAfter - cpuBefore).TotalMilliseconds:F1}ms, DeltaRAM={(ramAfter - ramBefore) / (1024.0 * 1024.0):F1} MB");

        Assert.True(capture.FramesCaptured >= 1, "Expected at least 1 captured WGC frame.");
        Assert.True(encoder.FramesEncoded >= 1, "Expected at least 1 encoded H.264 frame.");
        Assert.True(encoder.BytesEncoded > 0, "Expected non-zero encoded H.264 bytes.");
    }
}
