using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace SlateCast.Host.Wpf.Capture;

/// <summary>
/// Genuine Windows Graphics Capture (WGC) single-window capture engine using
/// IGraphicsCaptureItemInterop.CreateForWindow(hwnd).
/// Overlapping windows dragged in front of the captured window NEVER appear in the frame.
/// </summary>
public sealed class WgcCaptureService : ICaptureSource
{
    private static readonly Guid IGraphicsCaptureItemGuid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid ID3D11Texture2DGuid = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IDXGIDeviceGuid = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_RESTORE = 9;
    private static readonly nint HWND_BOTTOM = 1;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, ref Guid iid);
        nint CreateForMonitor(nint monitor, ref Guid iid);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface(ref Guid iid);
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private readonly object _lock = new();
    private Device? _d3dDevice;
    private IDirect3DDevice? _winrtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private SizeInt32 _lastSize;
    private Texture2D? _stagingTex;
    private int _stagingW;
    private int _stagingH;
    private byte[]? _bgraBuffer;
    private byte[]? _lastGoodFrame;
    private int _lastGoodW;
    private int _lastGoodH;
    private nint _targetHwnd;
    private long _lastEmitTick;
    private long _minFrameIntervalTicks;
    private bool _running;

    public bool IsRunning => _running;
    public bool IsTargetMinimized { get; private set; }
    public Func<byte[], int, int, int, int, byte[]?>? FramePostProcessor { get; set; }

    public event EventHandler<CapturedFrameEventArgs>? FrameCaptured;
    public event EventHandler<string>? CaptureError;

    public static bool IsSupported => GraphicsCaptureSession.IsSupported();

    /// <summary>
    /// Un-minimizes (if needed) and pushes the target window cleanly behind all other windows
    /// so Windows keeps rendering it at full FPS while the user works in front of it.
    /// </summary>
    public static bool TuckWindowBehind(nint hwnd)
    {
        if (hwnd == 0) return false;
        try
        {
            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
                Thread.Sleep(60);
            }
            else
            {
                ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            }
            return SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        catch
        {
            return false;
        }
    }

    public void Start(CaptureSourceItem source, int targetFps)
    {
        Stop();

        if (!IsSupported)
        {
            CaptureError?.Invoke(this, "Windows Graphics Capture is not supported on this OS build.");
            return;
        }

        if (source.Kind != CaptureSourceKind.Window || source.WindowHandle == 0)
        {
            CaptureError?.Invoke(this, "WGC window capture requires a valid window handle.");
            return;
        }

        lock (_lock)
        {
            try
            {
                _targetHwnd = source.WindowHandle;
                _minFrameIntervalTicks = Stopwatch.Frequency / Math.Clamp(targetFps, 10, 60);
                _lastEmitTick = 0;

                _d3dDevice = new Device(SharpDX.Direct3D.DriverType.Hardware, DeviceCreationFlags.BgraSupport);
                using var dxgiDevice = _d3dDevice.QueryInterface<SharpDX.DXGI.Device>();
                var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var winrtPtr);
                if (hr != 0 || winrtPtr == 0)
                {
                    throw new COMException("CreateDirect3D11DeviceFromDXGIDevice failed", hr);
                }

                _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(winrtPtr);
                Marshal.Release(winrtPtr);

                var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
                var iid = IGraphicsCaptureItemGuid;
                var itemPtr = interop.CreateForWindow(_targetHwnd, ref iid);
                if (itemPtr == 0)
                {
                    throw new InvalidOperationException("CreateForWindow returned null.");
                }
                _item = MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
                Marshal.Release(itemPtr);

                _item.Closed += OnItemClosed;
                _lastSize = _item.Size;
                if (_lastSize.Width < 2 || _lastSize.Height < 2)
                {
                    _lastSize = new SizeInt32 { Width = Math.Max(2, source.Width), Height = Math.Max(2, source.Height) };
                }

                _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    _winrtDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    2,
                    _lastSize);
                _framePool.FrameArrived += OnFrameArrived;

                _session = _framePool.CreateCaptureSession(_item);
                TryDisableBorder(_session);
                _session.StartCapture();

                _running = true;
                IsTargetMinimized = IsIconic(_targetHwnd);
            }
            catch (Exception ex)
            {
                StopInternal();
                CaptureError?.Invoke(this, $"WGC window capture failed: {ex.Message}");
            }
        }
    }

    private static void TryDisableBorder(GraphicsCaptureSession session)
    {
        try
        {
            // Optional API present on Win10 2004+/Win11 (SDK 20348+) — invoked reflectively for 19041 TFM compatibility
            var prop = session.GetType().GetProperty("IsBorderRequired");
            prop?.SetValue(session, false);
        }
        catch
        {
            // ignore on older Windows 10 builds
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        CaptureError?.Invoke(this, "Captured window was closed.");
        Stop();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_lock)
        {
            if (!_running || _d3dDevice is null || _winrtDevice is null || _framePool is null) return;

            if (_targetHwnd != 0 && IsIconic(_targetHwnd))
            {
                IsTargetMinimized = true;
                if (_lastGoodFrame is not null && _lastGoodW > 0 && _lastGoodH > 0)
                {
                    FrameCaptured?.Invoke(this, new CapturedFrameEventArgs(_lastGoodFrame, _lastGoodW, _lastGoodH, _lastGoodW * 4, Stopwatch.GetTimestamp()));
                }
                return;
            }
            IsTargetMinimized = false;

            using var frame = sender.TryGetNextFrame();
            if (frame is null) return;

            var contentSize = frame.ContentSize;
            if (contentSize.Width != _lastSize.Width || contentSize.Height != _lastSize.Height)
            {
                if (contentSize.Width >= 2 && contentSize.Height >= 2)
                {
                    _lastSize = contentSize;
                    _framePool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _lastSize);
                }
            }

            var now = Stopwatch.GetTimestamp();
            if (now - _lastEmitTick < _minFrameIntervalTicks) return;
            _lastEmitTick = now;

            try
            {
                var access = frame.Surface.As<IDirect3DDxgiInterfaceAccess>();
                var texIid = ID3D11Texture2DGuid;
                var texPtr = access.GetInterface(ref texIid);
                if (texPtr == 0) return;

                using var srcTex = new Texture2D(texPtr);
                var desc = srcTex.Description;
                var w = Math.Max(2, desc.Width & ~1);
                var h = Math.Max(2, desc.Height & ~1);

                if (_stagingTex is null || _stagingW != desc.Width || _stagingH != desc.Height)
                {
                    _stagingTex?.Dispose();
                    _stagingTex = new Texture2D(_d3dDevice, new Texture2DDescription
                    {
                        CpuAccessFlags = CpuAccessFlags.Read,
                        BindFlags = BindFlags.None,
                        Format = Format.B8G8R8A8_UNorm,
                        Width = desc.Width,
                        Height = desc.Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging
                    });
                    _stagingW = desc.Width;
                    _stagingH = desc.Height;
                    _bgraBuffer = new byte[w * h * 4];
                }

                _d3dDevice.ImmediateContext.CopyResource(srcTex, _stagingTex);
                var dataBox = _d3dDevice.ImmediateContext.MapSubresource(_stagingTex, 0, MapMode.Read, MapFlags.None);
                try
                {
                    var rowBytes = w * 4;
                    if (_bgraBuffer is null || _bgraBuffer.Length != rowBytes * h)
                        _bgraBuffer = new byte[rowBytes * h];

                    if (dataBox.RowPitch == rowBytes && desc.Width == w)
                    {
                        Marshal.Copy(dataBox.DataPointer, _bgraBuffer, 0, _bgraBuffer.Length);
                    }
                    else
                    {
                        for (var y = 0; y < h; y++)
                        {
                            var srcRow = IntPtr.Add(dataBox.DataPointer, y * dataBox.RowPitch);
                            Marshal.Copy(srcRow, _bgraBuffer, y * rowBytes, rowBytes);
                        }
                    }
                }
                finally
                {
                    _d3dDevice.ImmediateContext.UnmapSubresource(_stagingTex, 0);
                }

                var processed = FramePostProcessor?.Invoke(_bgraBuffer, w, h, 0, 0) ?? _bgraBuffer;
                _lastGoodFrame = processed;
                _lastGoodW = w;
                _lastGoodH = h;
                FrameCaptured?.Invoke(this, new CapturedFrameEventArgs(processed, w, h, w * 4, now));
            }
            catch (Exception ex)
            {
                CaptureError?.Invoke(this, $"WGC frame error: {ex.Message}");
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

    private void StopInternal()
    {
        _running = false;
        IsTargetMinimized = false;

        if (_session is not null)
        {
            try { _session.Dispose(); } catch { }
            _session = null;
        }
        if (_framePool is not null)
        {
            try
            {
                _framePool.FrameArrived -= OnFrameArrived;
                _framePool.Dispose();
            }
            catch { }
            _framePool = null;
        }
        if (_item is not null)
        {
            try { _item.Closed -= OnItemClosed; } catch { }
            _item = null;
        }
        _stagingTex?.Dispose();
        _stagingTex = null;
        _winrtDevice = null;
        _d3dDevice?.Dispose();
        _d3dDevice = null;
        _lastGoodFrame = null;
        _targetHwnd = 0;
    }

    public void Dispose() => Stop();
}
