using System;
using System.Runtime.InteropServices;
using System.Threading;
using Orbit.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace Orbit.Services.Mobile.RemotePc;

/// <summary>
/// Hardware-accelerated Media Foundation H.264 encoder (preferring AMD Radeon 780M VCN/AMF)
/// with D3D11 VideoProcessor BGRA -> NV12 conversion and automatic software fallback.
/// </summary>
public sealed class RemotePcEncoderService : IDisposable
{
    private const string LogCategory = "REMOTE_PC_ENCODER";

    private static readonly Guid AvEncCommonRateControlMode = new("1C0608E9-370C-4710-8A58-CB6181C42423");
    private static readonly Guid AvEncCommonMeanBitRate = new("F7222374-2144-4815-B550-A37F8E12EE52");
    private static readonly Guid AvEncMPVGOPSize = new("95F31B26-95A4-41AA-9303-246A7FC6EEF1");
    private static readonly Guid AvEncMPVDefaultBPictureCount = new("8D390AAC-DC5C-4200-B57F-814D04BABAB2");
    private static readonly Guid AvLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    private static readonly Guid AvEncVideoForceKeyFrame = new("398C1B98-8353-475A-9EF2-8F265D260345");
    private const int H264ProfileMain = 77; // eAVEncH264VProfile_Main

    private readonly object _encodeLock = new();
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _videoProcessor;
    private ID3D11Texture2D? _nv12Texture;

    private IntPtr _dxgiDeviceManagerPtr;
    private IMFTransform? _encoder;
    private int _outputStreamSize;
    private bool _mftProvidesSamples;
    private bool _mfStarted;
    private bool _initialized;
    private bool _disposed;
    private int _encodingInFlight;
    private bool _forceKeyFrame;

    private int _srcWidth;
    private int _srcHeight;
    private int _encWidth;
    private int _encHeight;
    private int _fps;
    private int _bitrateBps;
    private long _frameDurationHns;
    private long _nextTimestampHns;

    private long _framesEncoded;
    private long _framesDropped;
    private long _bytesEncoded;

    public bool IsHardwareAccelerated { get; private set; }
    public string EncoderName { get; private set; } = string.Empty;
    public string? LastError { get; private set; }
    public int EncodedWidth => _encWidth;
    public int EncodedHeight => _encHeight;
    public long FramesEncoded => Interlocked.Read(ref _framesEncoded);
    public long FramesDropped => Interlocked.Read(ref _framesDropped);
    public long BytesEncoded => Interlocked.Read(ref _bytesEncoded);

    public event Action<EncodedVideoFrame>? FrameEncoded;

    public bool Initialize(
        ID3D11Device d3dDevice,
        ID3D11DeviceContext d3dContext,
        int sourceWidth,
        int sourceHeight,
        RemotePcQualityProfile profile)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(d3dDevice);
        ArgumentNullException.ThrowIfNull(d3dContext);

        lock (_encodeLock)
        {
            CleanupInternal();

            try
            {
                MediaFactory.MFStartup();
                _mfStarted = true;

                _d3dDevice = d3dDevice;
                _d3dContext = d3dContext;
                _srcWidth = sourceWidth;
                _srcHeight = sourceHeight;
                (_encWidth, _encHeight) = profile.ComputeEncodedDimensions(sourceWidth, sourceHeight);
                _fps = Math.Clamp(profile.TargetFps, 15, 60);
                _bitrateBps = profile.BitrateBps;
                _frameDurationHns = 10_000_000L / _fps;
                _nextTimestampHns = 0;
                _framesEncoded = 0;
                _framesDropped = 0;
                _bytesEncoded = 0;

                if (!InitializeVideoProcessor(sourceWidth, sourceHeight, _encWidth, _encHeight))
                {
                    CleanupInternal();
                    return false;
                }

                if (!InitializeH264Encoder())
                {
                    CleanupInternal();
                    return false;
                }

                _initialized = true;
                OrbitLogger.Info(
                    LogCategory,
                    $"Initialized H.264 encoder '{EncoderName}' (HW={IsHardwareAccelerated}) {_srcWidth}x{_srcHeight} -> {_encWidth}x{_encHeight} @ {_fps}fps, {_bitrateBps / 1000} kbps.");
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"{ex.GetType().Name}: {ex.Message}";
                OrbitLogger.Warn(LogCategory, $"Failed to initialize Media Foundation H.264 encoder: {LastError}");
                CleanupInternal();
                return false;
            }
        }
    }

    public void RequestKeyFrame()
    {
        _forceKeyFrame = true;
    }

    public bool EncodeFrame(ID3D11Texture2D bgraTexture, TimeSpan timestamp)
    {
        if (!_initialized || _disposed) return false;

        // Drop frame immediately if encoder is busy — zero unbounded frame queues
        if (Interlocked.CompareExchange(ref _encodingInFlight, 1, 0) != 0)
        {
            Interlocked.Increment(ref _framesDropped);
            return false;
        }

        try
        {
            lock (_encodeLock)
            {
                if (!_initialized || _encoder == null || _videoContext == null || _videoDevice == null ||
                    _vpEnum == null || _videoProcessor == null || _nv12Texture == null)
                {
                    return false;
                }

                // 1. GPU BGRA -> NV12 conversion + scaling via D3D11 VideoProcessor
                var inDesc = new VideoProcessorInputViewDescription
                {
                    FourCC = 0,
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
                };
                using var inputView = _videoDevice.CreateVideoProcessorInputView(bgraTexture, _vpEnum, inDesc);

                var outDesc = new VideoProcessorOutputViewDescription
                {
                    ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
                };
                using var outputView = _videoDevice.CreateVideoProcessorOutputView(_nv12Texture, _vpEnum, outDesc);

                var stream = new VideoProcessorStream
                {
                    Enable = true,
                    InputSurface = inputView
                };
                _videoContext.VideoProcessorBlt(_videoProcessor, outputView, 0, 1, new[] { stream });
                _hasNv12Frame = true;

                // 2. Apply on-demand keyframe flag if requested
                if (_forceKeyFrame)
                {
                    _forceKeyFrame = false;
                    ApplyCodecUInt32(AvEncVideoForceKeyFrame, 1);
                }

                // 3. Wrap NV12 D3D11 texture into IMFSample and feed to MFT
                using var dxgiBuffer = MediaFactory.MFCreateDXGISurfaceBuffer(
                    typeof(ID3D11Texture2D).GUID,
                    _nv12Texture,
                    0,
                    false);

                using var inputSample = MediaFactory.MFCreateSample();
                inputSample.AddBuffer(dxgiBuffer);
                long pts = timestamp.Ticks > 0 ? timestamp.Ticks : _nextTimestampHns;
                _nextTimestampHns = pts + _frameDurationHns;
                inputSample.SampleTime = pts;
                inputSample.SampleDuration = _frameDurationHns;

                _encoder.ProcessInput(0, inputSample, 0);

                // 4. Drain encoded H.264 output samples
                DrainEncodedOutputs(pts);
                return true;
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"EncodeFrame error: {ex.Message}");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _encodingInFlight, 0);
        }
    }

    private bool _hasNv12Frame;

    /// <summary>
    /// Re-submits the latest GPU NV12 surface to flush the MFT pipeline when the desktop is static.
    /// </summary>
    public bool PumpLastNv12Frame()
    {
        if (_disposed || !_initialized || _encoder == null || _nv12Texture == null || !_hasNv12Frame)
            return false;

        if (Interlocked.CompareExchange(ref _encodingInFlight, 1, 0) != 0)
            return false;

        try
        {
            lock (_encodeLock)
            {
                if (_disposed || !_initialized || _encoder == null || _nv12Texture == null || !_hasNv12Frame)
                    return false;

                if (_forceKeyFrame)
                {
                    _forceKeyFrame = false;
                    ApplyCodecUInt32(AvEncVideoForceKeyFrame, 1);
                }

                using var dxgiBuffer = MediaFactory.MFCreateDXGISurfaceBuffer(
                    typeof(ID3D11Texture2D).GUID,
                    _nv12Texture,
                    0,
                    false);

                using var inputSample = MediaFactory.MFCreateSample();
                inputSample.AddBuffer(dxgiBuffer);
                long pts = _nextTimestampHns;
                _nextTimestampHns = pts + _frameDurationHns;
                inputSample.SampleTime = pts;
                inputSample.SampleDuration = _frameDurationHns;

                _encoder.ProcessInput(0, inputSample, 0);
                DrainEncodedOutputs(pts);
                return true;
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Debug(LogCategory, $"PumpLastNv12Frame skipped: {ex.Message}");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _encodingInFlight, 0);
        }
    }

    private void DrainEncodedOutputs(long fallbackPts)
    {
        if (_encoder == null) return;

        bool mftProvidesSamples = _mftProvidesSamples;

        while (true)
        {
            IMFSample? allocatedSample = null;
            IMFMediaBuffer? allocatedBuffer = null;

            try
            {
                if (!mftProvidesSamples)
                {
                    allocatedSample = MediaFactory.MFCreateSample();
                    int bufSize = Math.Max(262_144, _outputStreamSize);
                    allocatedBuffer = MediaFactory.MFCreateMemoryBuffer(bufSize);
                    allocatedSample.AddBuffer(allocatedBuffer);
                }

                var outputBuffer = new OutputDataBuffer
                {
                    StreamID = 0,
                    Sample = allocatedSample,
                    Status = 0
                };

                var status = _encoder.ProcessOutput(ProcessOutputFlags.None, 1, ref outputBuffer, out _);

                if (status == SharpGen.Runtime.Result.Ok)
                {
                    using var outSample = outputBuffer.Sample;
                    if (outSample != null)
                    {
                        using var mediaBuffer = outSample.ConvertToContiguousBuffer();
                        mediaBuffer.Lock(out IntPtr ptr, out _, out int currentLen);
                        try
                        {
                            if (currentLen > 0)
                            {
                                byte[] data = new byte[currentLen];
                                Marshal.Copy(ptr, data, 0, currentLen);
                                long pts = fallbackPts;
                                try { pts = outSample.SampleTime; } catch { }
                                bool isKey = ContainsIdrNalUnit(data);
                                Interlocked.Increment(ref _framesEncoded);
                                Interlocked.Add(ref _bytesEncoded, currentLen);
                                FrameEncoded?.Invoke(new EncodedVideoFrame(data, pts, isKey, _encWidth, _encHeight));
                            }
                        }
                        finally
                        {
                            mediaBuffer.Unlock();
                        }
                    }
                }
                else
                {
                    break;
                }
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (ex.ResultCode == unchecked((int)0xC00D6D72)) // MF_E_TRANSFORM_NEED_MORE_INPUT
            {
                break;
            }
            finally
            {
                allocatedBuffer?.Dispose();
                allocatedSample?.Dispose();
            }
        }
    }

    private bool InitializeVideoProcessor(int srcW, int srcH, int dstW, int dstH)
    {
        _videoDevice = _d3dDevice!.QueryInterface<ID3D11VideoDevice>();
        _videoContext = _d3dContext!.QueryInterface<ID3D11VideoContext>();

        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)srcW,
            InputHeight = (uint)srcH,
            OutputWidth = (uint)dstW,
            OutputHeight = (uint)dstH,
            Usage = VideoUsage.PlaybackNormal
        };

        _vpEnum = _videoDevice.CreateVideoProcessorEnumerator(contentDesc);
        _videoProcessor = _videoDevice.CreateVideoProcessor(_vpEnum, 0);

        var nv12Desc = new Texture2DDescription
        {
            Width = (uint)dstW,
            Height = (uint)dstH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };
        _nv12Texture = _d3dDevice.CreateTexture2D(nv12Desc);
        return true;
    }

    private bool InitializeH264Encoder()
    {
        var inputInfo = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = VideoFormatGuids.NV12
        };
        var outputInfo = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = VideoFormatGuids.H264
        };

        // 1. Prefer Hardware H.264 encoder (AMD Radeon 780M VCN/AMF)
        uint hwFlags = (uint)(EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter);
        MediaFactory.MFTEnumEx(
            TransformCategoryGuids.VideoEncoder,
            hwFlags,
            inputInfo,
            outputInfo,
            out IntPtr activatesPtr,
            out uint activateCount);

        bool hardware = true;
        if (activateCount == 0)
        {
            if (activatesPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(activatesPtr);
            hardware = false;
            uint swFlags = (uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagSortandfilter);
            MediaFactory.MFTEnumEx(
                TransformCategoryGuids.VideoEncoder,
                swFlags,
                inputInfo,
                outputInfo,
                out activatesPtr,
                out activateCount);
        }

        if (activateCount == 0 || activatesPtr == IntPtr.Zero)
        {
            if (activatesPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(activatesPtr);
            OrbitLogger.Warn(LogCategory, "No Media Foundation H.264 encoder MFT found.");
            return false;
        }

        var activates = new IMFActivate[activateCount];
        for (int i = 0; i < activateCount; i++)
        {
            IntPtr actPtr = Marshal.ReadIntPtr(activatesPtr, i * IntPtr.Size);
            activates[i] = new IMFActivate(actPtr);
        }
        Marshal.FreeCoTaskMem(activatesPtr);

        try
        {
            var chosen = activates[0];
            EncoderName = chosen.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? "H264 Encoder";
            IsHardwareAccelerated = hardware;
            _encoder = chosen.ActivateObject<IMFTransform>();

            // Unlock async MFT if required (hardware MFTs like AMD AMF are async)
            try
            {
                using var attrs = _encoder.Attributes;
                attrs.Set(TransformAttributeKeys.TransformAsyncUnlock, 1);
            }
            catch { }

            if (hardware)
            {
                int hrMgr = MFCreateDXGIDeviceManager(out uint resetToken, out _dxgiDeviceManagerPtr);
                if (hrMgr == 0 && _dxgiDeviceManagerPtr != IntPtr.Zero)
                {
                    var mgr = (INativeDXGIDeviceManager)Marshal.GetObjectForIUnknown(_dxgiDeviceManagerPtr);
                    mgr.ResetDevice(_d3dDevice!.NativePointer, resetToken);
                    _encoder.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(ulong)_dxgiDeviceManagerPtr.ToInt64());
                }
            }

            // Configure Output Type (H.264) starting from MFT's own GetOutputAvailableType when present
            try
            {
                IMFMediaType? outType = null;
                try { outType = _encoder.GetOutputAvailableType(0, 0); } catch { }
                outType ??= MediaFactory.MFCreateMediaType();
                using (outType)
                {
                    outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                    outType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
                    outType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)_bitrateBps);
                    outType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
                    outType.Set(MediaTypeAttributeKeys.FrameSize, PackSize((uint)_encWidth, (uint)_encHeight));
                    outType.Set(MediaTypeAttributeKeys.FrameRate, PackSize((uint)_fps, 1u));
                    outType.Set(MediaTypeAttributeKeys.Mpeg2Profile, (uint)H264ProfileMain);
                    _encoder.SetOutputType(0, outType, 0);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"[{EncoderName} HW={hardware}] SetOutputType failed ({_encWidth}x{_encHeight}@{_fps}): {ex.Message}", ex);
            }

            // Configure Input Type (NV12 via GetInputAvailableType when available)
            bool inputSet = false;
            for (int idx = 0; idx < 16; idx++)
            {
                IMFMediaType? avail = null;
                try
                {
                    avail = _encoder.GetInputAvailableType(0, idx);
                    if (avail == null) break;
                    Guid sub = avail.GetGUID(MediaTypeAttributeKeys.Subtype);
                    if (sub == VideoFormatGuids.NV12)
                    {
                        avail.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
                        avail.Set(MediaTypeAttributeKeys.FrameSize, PackSize((uint)_encWidth, (uint)_encHeight));
                        avail.Set(MediaTypeAttributeKeys.FrameRate, PackSize((uint)_fps, 1u));
                        avail.Set(MediaTypeAttributeKeys.PixelAspectRatio, PackSize(1u, 1u));
                        _encoder.SetInputType(0, avail, 0);
                        inputSet = true;
                        break;
                    }
                }
                catch
                {
                    break;
                }
                finally
                {
                    avail?.Dispose();
                }
            }

            if (!inputSet)
            {
                try
                {
                    using var inType = MediaFactory.MFCreateMediaType();
                    inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                    inType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
                    inType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
                    inType.Set(MediaTypeAttributeKeys.FrameSize, PackSize((uint)_encWidth, (uint)_encHeight));
                    inType.Set(MediaTypeAttributeKeys.FrameRate, PackSize((uint)_fps, 1u));
                    inType.Set(MediaTypeAttributeKeys.PixelAspectRatio, PackSize(1u, 1u));
                    _encoder.SetInputType(0, inType, 0);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"[{EncoderName} HW={hardware}] SetInputType failed ({_encWidth}x{_encHeight}@{_fps}): {ex.Message}", ex);
                }
            }

            // Low-latency encoding tuning
            ApplyCodecUInt32(AvLowLatencyMode, 1);
            ApplyCodecUInt32(AvEncCommonRateControlMode, 0); // eAVEncCommonRateControlMode_CBR
            ApplyCodecUInt32(AvEncCommonMeanBitRate, (uint)_bitrateBps);
            ApplyCodecUInt32(AvEncMPVDefaultBPictureCount, 0);
            ApplyCodecUInt32(AvEncMPVGOPSize, (uint)(_fps * 2));

            var outStreamInfo = _encoder.GetOutputStreamInfo(0);
            _outputStreamSize = outStreamInfo.Size;
            _mftProvidesSamples = ((OutputStreamInfoFlags)outStreamInfo.Flags & OutputStreamInfoFlags.OutputStreamProvidesSamples) != 0;
            _encoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _encoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
            return true;
        }
        finally
        {
            foreach (var act in activates)
            {
                try { act.Dispose(); } catch { }
            }
        }
    }

    private void ApplyCodecUInt32(Guid apiGuid, uint value)
    {
        try
        {
            if (_encoder == null) return;
            var codecApiIid = typeof(INativeCodecAPI).GUID;
            if (Marshal.QueryInterface(_encoder.NativePointer, ref codecApiIid, out IntPtr codecPtr) != 0 || codecPtr == IntPtr.Zero)
                return;
            try
            {
                var codecApi = (INativeCodecAPI)Marshal.GetObjectForIUnknown(codecPtr);
                object boxed = value;
                codecApi.SetValue(in apiGuid, ref boxed);
            }
            finally
            {
                Marshal.Release(codecPtr);
            }
        }
        catch
        {
            // Some MFTs ignore optional codec properties
        }
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr ppDeviceManager);

    [ComImport]
    [Guid("eb533d5d-2db6-40f8-97a9-494692014f07")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INativeDXGIDeviceManager
    {
        [PreserveSig] int CloseDeviceHandle(IntPtr hDevice);
        [PreserveSig] int GetVideoService(IntPtr hDevice, ref Guid riid, out IntPtr ppService);
        [PreserveSig] int LockDevice(IntPtr hDevice, ref Guid riid, out IntPtr ppUnkDevice, [MarshalAs(UnmanagedType.Bool)] bool fBlock);
        [PreserveSig] int OpenDeviceHandle(out IntPtr phDevice);
        [PreserveSig] int ResetDevice(IntPtr pUnkDevice, uint resetToken);
        [PreserveSig] int TestDevice(IntPtr hDevice);
        [PreserveSig] int UnlockDevice(IntPtr hDevice, [MarshalAs(UnmanagedType.Bool)] bool fSaveState);
    }

    [ComImport]
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INativeCodecAPI
    {
        [PreserveSig] int IsSupported(ref Guid api);
        [PreserveSig] int IsModifiable(ref Guid api);
        [PreserveSig] int GetParameterRange(ref Guid api, out object valueMin, out object valueMax, out object steppingDelta);
        [PreserveSig] int GetParameterValues(ref Guid api, out IntPtr values, out uint valuesCount);
        [PreserveSig] int GetDefaultValue(ref Guid api, out object value);
        [PreserveSig] int GetValue(ref Guid api, out object value);
        [PreserveSig] int SetValue(in Guid api, [MarshalAs(UnmanagedType.Struct)] ref object value);
    }

    internal static bool ContainsIdrNalUnit(byte[] annexB)
    {
        for (int i = 0; i < annexB.Length - 4; i++)
        {
            int nalOffset = -1;
            if (annexB[i] == 0x00 && annexB[i + 1] == 0x00)
            {
                if (annexB[i + 2] == 0x01)
                {
                    nalOffset = i + 3;
                }
                else if (i + 4 < annexB.Length && annexB[i + 2] == 0x00 && annexB[i + 3] == 0x01)
                {
                    nalOffset = i + 4;
                }
            }

            if (nalOffset >= 0 && nalOffset < annexB.Length)
            {
                int nalType = annexB[nalOffset] & 0x1F;
                if (nalType == 5) return true; // IDR slice
            }
        }
        return false;
    }

    private static ulong PackSize(uint upper, uint lower) => ((ulong)upper << 32) | lower;

    private void CleanupInternal()
    {
        _initialized = false;

        try { _encoder?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
        try { _encoder?.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch { }
        try { _encoder?.Dispose(); } catch { }
        _encoder = null;

        if (_dxgiDeviceManagerPtr != IntPtr.Zero)
        {
            try { Marshal.Release(_dxgiDeviceManagerPtr); } catch { }
            _dxgiDeviceManagerPtr = IntPtr.Zero;
        }

        try { _nv12Texture?.Dispose(); } catch { }
        _nv12Texture = null;

        try { _videoProcessor?.Dispose(); } catch { }
        _videoProcessor = null;

        try { _vpEnum?.Dispose(); } catch { }
        _vpEnum = null;

        try { _videoContext?.Dispose(); } catch { }
        _videoContext = null;

        try { _videoDevice?.Dispose(); } catch { }
        _videoDevice = null;

        _d3dContext = null;
        _d3dDevice = null;

        if (_mfStarted)
        {
            try { MediaFactory.MFShutdown(); } catch { }
            _mfStarted = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_encodeLock)
        {
            CleanupInternal();
        }
    }
}
