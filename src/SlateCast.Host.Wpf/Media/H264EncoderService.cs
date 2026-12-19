using System.IO;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.FFmpeg;
using SlateCast.Shared.Presets;

namespace SlateCast.Host.Wpf.Media;

/// <summary>
/// Wraps SIPSorceryMedia.FFmpeg for low-latency H.264 (yuv420p, zero B-frames) encoding.
/// Automatically searches common FFmpeg shared DLL locations on Windows.
/// </summary>
public sealed class H264EncoderService : IDisposable
{
    private FFmpegVideoEncoder? _encoder;
    private bool _ffmpegInitialized;
    private readonly object _lock = new();

    public bool IsNativeFfmpegReady { get; private set; }
    public string StatusMessage { get; private set; } = "FFmpeg not initialized";

    public void EnsureInitialized()
    {
        if (_ffmpegInitialized) return;
        _ffmpegInitialized = true;

        try
        {
            var candidates = new[]
            {
                @"D:\Tools\ffmpeg\bin",
                Path.Combine(AppContext.BaseDirectory, "ffmpeg"),
                Path.Combine(AppContext.BaseDirectory, "lib"),
                @"C:\ffmpeg\bin",
                @"D:\ffmpeg\bin"
            };

            var found = candidates.FirstOrDefault(Directory.Exists);
            if (found is not null)
            {
                FFmpegInit.Initialise(FfmpegLogLevelEnum.AV_LOG_WARNING, found);
            }
            else
            {
                FFmpegInit.Initialise(FfmpegLogLevelEnum.AV_LOG_WARNING);
            }

            _encoder = new FFmpegVideoEncoder();
            IsNativeFfmpegReady = true;
            StatusMessage = "FFmpeg H.264 encoder ready";
        }
        catch (Exception ex)
        {
            IsNativeFfmpegReady = false;
            StatusMessage = $"FFmpeg DLLs unavailable ({ex.Message}). Local preview active.";
        }
    }

    public byte[]? EncodeFrame(byte[] bgraData, int width, int height, EncodingPreset preset, bool forceKeyFrame = false)
    {
        if (!IsNativeFfmpegReady || _encoder is null) return null;

        lock (_lock)
        {
            try
            {
                if (forceKeyFrame)
                {
                    _encoder.ForceKeyFrame();
                }

                return _encoder.EncodeVideo(width, height, bgraData, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.H264);
            }
            catch
            {
                return null;
            }
        }
    }

    public void ForceKeyFrame()
    {
        lock (_lock)
        {
            _encoder?.ForceKeyFrame();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _encoder?.Dispose();
            _encoder = null;
        }
    }
}
