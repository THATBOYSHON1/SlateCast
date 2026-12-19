namespace SlateCast.Host.Wpf.Capture;

public enum CaptureSourceKind
{
    Display,
    Window
}

public sealed record CaptureSourceItem(
    string Id,
    string DisplayName,
    CaptureSourceKind Kind,
    int AdapterIndex,
    int OutputIndex,
    nint WindowHandle,
    int Width,
    int Height)
{
    public override string ToString() => DisplayName;
}

public sealed class CapturedFrameEventArgs(
    byte[] bgraData,
    int width,
    int height,
    int stride,
    long timestampTicks) : EventArgs
{
    public byte[] BgraData { get; } = bgraData;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride { get; } = stride;
    public long TimestampTicks { get; } = timestampTicks;
}

public interface ICaptureSource : IDisposable
{
    bool IsRunning { get; }
    event EventHandler<CapturedFrameEventArgs>? FrameCaptured;
    event EventHandler<string>? CaptureError;
    void Start(CaptureSourceItem source, int targetFps);
    void Stop();
}
