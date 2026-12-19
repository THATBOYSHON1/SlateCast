using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;
using Resource = SharpDX.DXGI.Resource;

namespace SlateCast.Host.Wpf.Capture;

/// <summary>
/// Low-CPU DXGI Desktop Duplication capture engine (zero legacy GDI BitBlt).
/// For window sources, captures the host display region cleanly as a WGC-compatible fallback
/// without invoking GDI BitBlt.
/// </summary>
public sealed class DxgiCaptureService : ICaptureSource
{
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private CancellationTokenSource? _cts;
    private Task? _captureTask;

    public bool IsRunning => _captureTask is { IsCompleted: false };

    public event EventHandler<CapturedFrameEventArgs>? FrameCaptured;
    public event EventHandler<string>? CaptureError;

    public void Start(CaptureSourceItem source, int targetFps)
    {
        Stop();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var fps = Math.Clamp(targetFps, 10, 60);

        _captureTask = Task.Factory.StartNew(
            () => CaptureLoop(source, fps, token),
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public void Stop()
    {
        if (_cts is null) return;
        _cts.Cancel();
        try
        {
            _captureTask?.Wait(1000);
        }
        catch
        {
            // ignore cancellation Wait exceptions
        }
        _cts.Dispose();
        _cts = null;
        _captureTask = null;
    }

    private void CaptureLoop(CaptureSourceItem source, int targetFps, CancellationToken ct)
    {
        try
        {
            using var factory = new Factory1();
            var adapterIdx = Math.Clamp(source.AdapterIndex, 0, Math.Max(0, factory.Adapters1.Length - 1));
            using var adapter = factory.Adapters1[adapterIdx];
            using var device = new Device(adapter, DeviceCreationFlags.BgraSupport);

            var outputIdx = Math.Clamp(source.OutputIndex, 0, Math.Max(0, adapter.Outputs.Length - 1));
            using var output = adapter.Outputs[outputIdx];
            var desktopBounds = output.Description.DesktopBounds;
            var screenW = desktopBounds.Right - desktopBounds.Left;
            var screenH = desktopBounds.Bottom - desktopBounds.Top;

            using var output1 = output.QueryInterface<Output1>();
            using var duplication = output1.DuplicateOutput(device);

            var stagingDesc = new Texture2DDescription
            {
                CpuAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
                Format = Format.B8G8R8A8_UNorm,
                Width = screenW,
                Height = screenH,
                OptionFlags = ResourceOptionFlags.None,
                MipLevels = 1,
                ArraySize = 1,
                SampleDescription = { Count = 1, Quality = 0 },
                Usage = ResourceUsage.Staging
            };

            using var stagingTex = new Texture2D(device, stagingDesc);
            var fullBuffer = new byte[screenW * screenH * 4];

            var frameIntervalMs = 1000.0 / targetFps;
            var sw = Stopwatch.StartNew();
            var nextFrameAt = 0.0;

            while (!ct.IsCancellationRequested)
            {
                var now = sw.Elapsed.TotalMilliseconds;
                if (now < nextFrameAt)
                {
                    var sleepMs = (int)Math.Max(1, nextFrameAt - now);
                    Thread.Sleep(sleepMs);
                }
                nextFrameAt = sw.Elapsed.TotalMilliseconds + frameIntervalMs;

                Resource? screenResource = null;
                try
                {
                    var result = duplication.TryAcquireNextFrame(50, out _, out screenResource);
                    if (result.Failure || screenResource is null)
                    {
                        continue;
                    }

                    using var screenTex = screenResource.QueryInterface<Texture2D>();
                    device.ImmediateContext.CopyResource(screenTex, stagingTex);

                    var dataBox = device.ImmediateContext.MapSubresource(stagingTex, 0, MapMode.Read, MapFlags.None);
                    try
                    {
                        var rowBytes = screenW * 4;
                        if (dataBox.RowPitch == rowBytes)
                        {
                            Marshal.Copy(dataBox.DataPointer, fullBuffer, 0, fullBuffer.Length);
                        }
                        else
                        {
                            for (var y = 0; y < screenH; y++)
                            {
                                var srcPtr = IntPtr.Add(dataBox.DataPointer, y * dataBox.RowPitch);
                                Marshal.Copy(srcPtr, fullBuffer, y * rowBytes, rowBytes);
                            }
                        }
                    }
                    finally
                    {
                        device.ImmediateContext.UnmapSubresource(stagingTex, 0);
                    }

                    if (source.Kind == CaptureSourceKind.Window && source.WindowHandle != 0 &&
                        GetWindowRect(source.WindowHandle, out var rect))
                    {
                        var cropX = Math.Clamp(rect.Left - desktopBounds.Left, 0, screenW - 1);
                        var cropY = Math.Clamp(rect.Top - desktopBounds.Top, 0, screenH - 1);
                        var cropW = Math.Clamp(rect.Right - rect.Left, 2, screenW - cropX) & ~1;
                        var cropH = Math.Clamp(rect.Bottom - rect.Top, 2, screenH - cropY) & ~1;
                        var cropped = CropBgra(fullBuffer, screenW, cropX, cropY, cropW, cropH);
                        FrameCaptured?.Invoke(this, new CapturedFrameEventArgs(cropped, cropW, cropH, cropW * 4, Stopwatch.GetTimestamp()));
                    }
                    else
                    {
                        FrameCaptured?.Invoke(this, new CapturedFrameEventArgs(fullBuffer, screenW, screenH, screenW * 4, Stopwatch.GetTimestamp()));
                    }
                }
                catch (SharpDXException ex) when (ex.ResultCode == SharpDX.DXGI.ResultCode.WaitTimeout)
                {
                    // Normal idle screen timeout
                }
                catch (SharpDXException ex) when (ex.ResultCode == SharpDX.DXGI.ResultCode.AccessLost)
                {
                    CaptureError?.Invoke(this, "DXGI access lost (display mode changed). Re-select source.");
                    break;
                }
                finally
                {
                    screenResource?.Dispose();
                    try
                    {
                        duplication.ReleaseFrame();
                    }
                    catch
                    {
                        // ignore if not acquired
                    }
                }
            }
        }
        catch (Exception ex)
        {
            CaptureError?.Invoke(this, $"Capture error: {ex.Message}");
        }
    }

    private static byte[] CropBgra(byte[] src, int srcWidth, int x, int y, int w, int h)
    {
        var dst = new byte[w * h * 4];
        var srcStride = srcWidth * 4;
        var dstStride = w * 4;
        for (var row = 0; row < h; row++)
        {
            System.Buffer.BlockCopy(src, (y + row) * srcStride + x * 4, dst, row * dstStride, dstStride);
        }
        return dst;
    }

    public void Dispose() => Stop();
}
