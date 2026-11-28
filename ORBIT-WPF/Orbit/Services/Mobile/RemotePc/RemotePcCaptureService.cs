using System;
using System.Runtime.InteropServices;
using System.Threading;
using Orbit.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Orbit.Services.Mobile.RemotePc;

/// <summary>
/// Captures a Windows desktop monitor via Windows.Graphics.Capture (WGC) into D3D11 GPU textures.
/// Active only while a Remote PC session is running.
/// </summary>
public sealed class RemotePcCaptureService : IDisposable
{
    private const string LogCategory = "REMOTE_PC_CAPTURE";

    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private IDirect3DDevice? _winrtDevice;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _captureSession;
    private GraphicsCaptureItem? _captureItem;

    private readonly object _lock = new();
    private SizeInt32 _currentSize;
    private long _framesCaptured;
    private bool _running;
    private bool _disposed;

    public ID3D11Device? D3DDevice => _d3dDevice;
    public ID3D11DeviceContext? D3DContext => _d3dContext;
    public int SourceWidth => _currentSize.Width;
    public int SourceHeight => _currentSize.Height;
    public long FramesCaptured => Interlocked.Read(ref _framesCaptured);
    public bool IsRunning => _running;
    public string? LastError { get; private set; }

    public event Action<ID3D11Texture2D, TimeSpan>? FrameArrived;
    public event Action<int, int>? ResolutionChanged;

    public bool Start(IntPtr hMonitor = default)
    {
        if (!Initialize(hMonitor)) return false;
        return BeginCapture();
    }

    public bool Initialize(IntPtr hMonitor = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lock)
        {
            if (_running || _captureSession != null) return true;

            try
            {
                if (hMonitor == IntPtr.Zero)
                {
                    hMonitor = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MonitorDefaultToPrimary);
                }

                // Create D3D11 device with BGRA + Video support for WGC & MF hardware encoding
                var creationFlags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
                var featureLevels = new[]
                {
                    FeatureLevel.Level_11_1,
                    FeatureLevel.Level_11_0
                };

                var hr = D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    creationFlags,
                    featureLevels,
                    out _d3dDevice,
                    out _d3dContext);

                if (hr.Failure || _d3dDevice == null || _d3dContext == null)
                {
                    LastError = $"D3D11CreateDevice failed: {hr}";
                    OrbitLogger.Warn(LogCategory, LastError);
                    StopInternal();
                    return false;
                }

                using var dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
                int d3dWinRtHr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out IntPtr winrtDevPtr);
                if (d3dWinRtHr != 0 || winrtDevPtr == IntPtr.Zero)
                {
                    LastError = $"CreateDirect3D11DeviceFromDXGIDevice failed: 0x{d3dWinRtHr:X8}";
                    OrbitLogger.Warn(LogCategory, LastError);
                    StopInternal();
                    return false;
                }

                try
                {
                    _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevPtr);
                }
                finally
                {
                    Marshal.Release(winrtDevPtr);
                }

                _captureItem = CreateCaptureItemForMonitor(hMonitor, out string? itemErr);
                if (_captureItem == null)
                {
                    LastError = itemErr ?? "Failed to create GraphicsCaptureItem for monitor.";
                    OrbitLogger.Warn(LogCategory, LastError);
                    StopInternal();
                    return false;
                }

                _currentSize = _captureItem.Size;
                _framesCaptured = 0;

                _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    _winrtDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    numberOfBuffers: 2,
                    _currentSize);

                _framePool.FrameArrived += OnPoolFrameArrived;

                _captureSession = _framePool.CreateCaptureSession(_captureItem);
                _captureSession.IsCursorCaptureEnabled = true;

                OrbitLogger.Info(LogCategory, $"WGC capture initialized ({_currentSize.Width}x{_currentSize.Height}).");
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"Error initializing WGC capture: {ex.GetType().Name}: {ex.Message}";
                OrbitLogger.Warn(LogCategory, LastError);
                StopInternal();
                return false;
            }
        }
    }

    public bool BeginCapture()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lock)
        {
            if (_running) return true;
            if (_captureSession == null) return false;

            try
            {
                _captureSession.StartCapture();
                _running = true;
                OrbitLogger.Info(LogCategory, $"WGC capture started ({_currentSize.Width}x{_currentSize.Height}).");
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"Error starting WGC capture: {ex.GetType().Name}: {ex.Message}";
                OrbitLogger.Warn(LogCategory, LastError);
                StopInternal();
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private void OnPoolFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        Direct3D11CaptureFrame? frame = null;
        try
        {
            frame = sender.TryGetNextFrame();
            if (frame == null) return;

            SizeInt32 newSize = frame.ContentSize;
            if (newSize.Width > 0 && newSize.Height > 0 &&
                (newSize.Width != _currentSize.Width || newSize.Height != _currentSize.Height))
            {
                _currentSize = newSize;
                sender.Recreate(
                    _winrtDevice!,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    2,
                    newSize);
                ResolutionChanged?.Invoke(newSize.Width, newSize.Height);
            }

            using var texture = ExtractD3D11Texture(frame.Surface);
            if (texture == null) return;

            Interlocked.Increment(ref _framesCaptured);
            FrameArrived?.Invoke(texture, frame.SystemRelativeTime);
        }
        catch (Exception ex)
        {
            OrbitLogger.Debug(LogCategory, $"FrameArrived error: {ex.Message}");
        }
        finally
        {
            frame?.Dispose();
        }
    }

    private static ID3D11Texture2D? ExtractD3D11Texture(IDirect3DSurface surface)
    {
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        Guid iid = typeof(ID3D11Texture2D).GUID;
        int hr = access.GetInterface(ref iid, out IntPtr texPtr);
        if (hr != 0 || texPtr == IntPtr.Zero)
            return null;
        return new ID3D11Texture2D(texPtr);
    }

    private static GraphicsCaptureItem? CreateCaptureItemForMonitor(IntPtr hMonitor, out string? error)
    {
        error = null;
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        int strHr = WindowsCreateString(className, className.Length, out IntPtr hString);
        if (strHr != 0 || hString == IntPtr.Zero)
        {
            error = $"WindowsCreateString failed: 0x{strHr:X8}";
            return null;
        }

        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            Guid interopIid = typeof(IGraphicsCaptureItemInterop).GUID;
            int roHr = RoGetActivationFactory(hString, ref interopIid, out factoryPtr);
            if (roHr != 0 || factoryPtr == IntPtr.Zero)
            {
                error = $"RoGetActivationFactory failed: 0x{roHr:X8}";
                return null;
            }

            var factory = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
            Guid itemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            int hr = factory.CreateForMonitor(hMonitor, ref itemIid, out IntPtr itemPtr);
            if (hr != 0 || itemPtr == IntPtr.Zero)
            {
                error = $"CreateForMonitor failed: 0x{hr:X8}";
                return null;
            }

            try
            {
                return MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
            }
            finally
            {
                Marshal.Release(itemPtr);
            }
        }
        finally
        {
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
            WindowsDeleteString(hString);
        }
    }

    private void StopInternal()
    {
        _running = false;

        try
        {
            if (_framePool != null)
            {
                _framePool.FrameArrived -= OnPoolFrameArrived;
            }
        }
        catch { }

        try { _captureSession?.Dispose(); } catch { }
        _captureSession = null;

        try { _framePool?.Dispose(); } catch { }
        _framePool = null;

        _captureItem = null;

        try { (_winrtDevice as IDisposable)?.Dispose(); } catch { }
        _winrtDevice = null;

        try { _d3dContext?.Dispose(); } catch { }
        _d3dContext = null;

        try { _d3dDevice?.Dispose(); } catch { }
        _d3dDevice = null;

        OrbitLogger.Info(LogCategory, "WGC capture stopped and D3D11 resources released.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private const uint MonitorDefaultToPrimary = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId,
        ref Guid iid,
        out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(ref Guid iid, out IntPtr p);
    }
}
