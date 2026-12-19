using System.IO;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using SlateCast.Shared.Presets;

namespace SlateCast.Host.Wpf.Media;

/// <summary>
/// Direct FFmpeg.AutoGen 7.x H.264 encoder tuned specifically for iOS Safari and Android Chrome:
/// - Scales any capture resolution cleanly to the active preset (e.g., 1920x1080 -> 1280x720)
/// - Converts BGRA -> YUV420P via libswscale
/// - Encodes H.264 Constrained Baseline (profile=baseline, bf=0, tune=zerolatency, preset=ultrafast)
/// - Emits inline SPS/PPS headers on every IDR keyframe (repeat-headers=1, GOP = fps * 2)
/// - Logs all init/encode errors directly to slatecast-crash.log
/// </summary>
public sealed unsafe class H264EncoderService : IDisposable
{
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "slatecast-crash.log");

    private readonly object _lock = new();
    private bool _ffmpegLoaded;
    private AVCodecContext* _codecCtx;
    private SwsContext* _swsCtx;
    private AVFrame* _yuvFrame;
    private AVPacket* _packet;

    private int _srcW;
    private int _srcH;
    private int _dstW;
    private int _dstH;
    private int _fps;
    private int _bitrateKbps;
    private long _pts;
    private volatile bool _forceKeyFrame;

    public bool IsNativeFfmpegReady { get; private set; }
    public string StatusMessage { get; private set; } = "FFmpeg not initialized";
    public long EncodedFrameCount { get; private set; }
    public string ActiveEncoderName { get; private set; } = "none";

    public void EnsureInitialized()
    {
        lock (_lock)
        {
            if (_ffmpegLoaded) return;
            _ffmpegLoaded = true;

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

                var found = candidates.FirstOrDefault(dir =>
                    Directory.Exists(dir) && File.Exists(Path.Combine(dir, "avcodec-61.dll")));

                if (found is null)
                {
                    IsNativeFfmpegReady = false;
                    StatusMessage = "FFmpeg 7.x shared DLLs (avcodec-61.dll) not found.";
                    LogDiagnostic(StatusMessage);
                    return;
                }

                ffmpeg.RootPath = found;
                var codec = ffmpeg.avcodec_find_encoder_by_name("libx264");
                if (codec == null)
                {
                    codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_H264);
                }

                if (codec == null)
                {
                    IsNativeFfmpegReady = false;
                    StatusMessage = "No H.264 encoder found in FFmpeg DLLs.";
                    LogDiagnostic(StatusMessage);
                    return;
                }

                ActiveEncoderName = Marshal.PtrToStringAnsi((IntPtr)codec->name) ?? "h264";
                IsNativeFfmpegReady = true;
                StatusMessage = $"FFmpeg ready ({ActiveEncoderName} @ {found})";
                LogDiagnostic($"Initialized {StatusMessage}");
            }
            catch (Exception ex)
            {
                IsNativeFfmpegReady = false;
                StatusMessage = $"FFmpeg init error: {ex.Message}";
                LogDiagnostic($"FFmpeg init exception: {ex}");
            }
        }
    }

    public void ForceKeyFrame()
    {
        _forceKeyFrame = true;
    }

    public byte[]? EncodeFrame(byte[] bgraData, int srcWidth, int srcHeight, EncodingPreset preset, bool forceKeyFrame = false)
    {
        if (!IsNativeFfmpegReady || bgraData.Length == 0) return null;

        lock (_lock)
        {
            try
            {
                var targetW = Math.Max(2, preset.Width & ~1);
                var targetH = Math.Max(2, preset.Height & ~1);

                // Keep source aspect ratio inside preset box while ensuring even dimensions for YUV420P
                if (srcWidth > 0 && srcHeight > 0)
                {
                    var scale = Math.Min(1.0, Math.Min((double)targetW / srcWidth, (double)targetH / srcHeight));
                    targetW = Math.Max(2, ((int)Math.Round(srcWidth * scale)) & ~1);
                    targetH = Math.Max(2, ((int)Math.Round(srcHeight * scale)) & ~1);
                }

                if (_codecCtx == null ||
                    _srcW != srcWidth || _srcH != srcHeight ||
                    _dstW != targetW || _dstH != targetH ||
                    _fps != preset.Fps || _bitrateKbps != preset.TargetBitrateKbps)
                {
                    ReleaseContexts();
                    if (!InitializeContexts(srcWidth, srcHeight, targetW, targetH, preset.Fps, preset.TargetBitrateKbps))
                    {
                        return null;
                    }
                }

                // Scale & convert BGRA -> YUV420P
                fixed (byte* pSrc = bgraData)
                {
                    byte_ptrArray4 srcSlices = default;
                    int_array4 srcLinesize = default;
                    srcSlices[0] = pSrc;
                    srcLinesize[0] = srcWidth * 4;

                    var scaledH = ffmpeg.sws_scale(
                        _swsCtx,
                        srcSlices,
                        srcLinesize,
                        0,
                        srcHeight,
                        _yuvFrame->data,
                        _yuvFrame->linesize);

                    if (scaledH <= 0)
                    {
                        LogDiagnostic($"sws_scale failed (returned {scaledH})");
                        return null;
                    }
                }

                _yuvFrame->pts = _pts++;

                var sendKey = forceKeyFrame || _forceKeyFrame || EncodedFrameCount == 0;
                if (sendKey)
                {
                    _forceKeyFrame = false;
                    _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
                    _yuvFrame->flags |= ffmpeg.AV_FRAME_FLAG_KEY;
                }
                else
                {
                    _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_NONE;
                    _yuvFrame->flags &= ~ffmpeg.AV_FRAME_FLAG_KEY;
                }

                var ret = ffmpeg.avcodec_send_frame(_codecCtx, _yuvFrame);
                if (ret < 0)
                {
                    LogDiagnostic($"avcodec_send_frame failed: {ret}");
                    return null;
                }

                using var ms = new MemoryStream();
                while (true)
                {
                    ffmpeg.av_packet_unref(_packet);
                    ret = ffmpeg.avcodec_receive_packet(_codecCtx, _packet);
                    if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
                    {
                        break;
                    }
                    if (ret < 0)
                    {
                        LogDiagnostic($"avcodec_receive_packet failed: {ret}");
                        return null;
                    }

                    if (_packet->size > 0)
                    {
                        var span = new ReadOnlySpan<byte>(_packet->data, _packet->size);
                        ms.Write(span);
                    }
                }

                if (ms.Length == 0)
                {
                    return null;
                }

                EncodedFrameCount++;
                return ms.ToArray();
            }
            catch (Exception ex)
            {
                LogDiagnostic($"EncodeFrame exception: {ex.Message}");
                return null;
            }
        }
    }

    private bool InitializeContexts(int srcW, int srcH, int dstW, int dstH, int fps, int bitrateKbps)
    {
        var codec = ffmpeg.avcodec_find_encoder_by_name("libx264");
        if (codec == null)
        {
            codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_H264);
        }
        if (codec == null)
        {
            LogDiagnostic("H.264 codec not found during context init.");
            return false;
        }

        _codecCtx = ffmpeg.avcodec_alloc_context3(codec);
        if (_codecCtx == null)
        {
            LogDiagnostic("avcodec_alloc_context3 returned null.");
            return false;
        }

        _codecCtx->width = dstW;
        _codecCtx->height = dstH;
        _codecCtx->time_base = new AVRational { num = 1, den = Math.Max(1, fps) };
        _codecCtx->framerate = new AVRational { num = Math.Max(1, fps), den = 1 };
        _codecCtx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
        _codecCtx->bit_rate = bitrateKbps * 1000L;
        _codecCtx->rc_max_rate = bitrateKbps * 1200L;
        _codecCtx->rc_buffer_size = bitrateKbps * 2000;
        _codecCtx->gop_size = Math.Max(15, fps * 2); // IDR every 2 seconds
        _codecCtx->keyint_min = fps;
        _codecCtx->max_b_frames = 0; // Zero B-frames for WebRTC low latency
        _codecCtx->refs = 1;
        _codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;

        // Explicitly DO NOT set GLOBAL_HEADER so SPS/PPS stay inline with IDR keyframes for iOS Safari
        _codecCtx->flags &= ~ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

        AVDictionary* opts = null;
        ffmpeg.av_dict_set(&opts, "preset", "ultrafast", 0);
        ffmpeg.av_dict_set(&opts, "tune", "zerolatency", 0);
        ffmpeg.av_dict_set(&opts, "profile", "baseline", 0);
        ffmpeg.av_dict_set(&opts, "level", "3.1", 0);
        ffmpeg.av_dict_set(&opts, "repeat-headers", "1", 0);
        ffmpeg.av_dict_set(&opts, "annexb", "1", 0);
        ffmpeg.av_dict_set(&opts, "x264-params", $"repeat-headers=1:scenecut=0:keyint={Math.Max(15, fps * 2)}:min-keyint={fps}:bframes=0", 0);

        var openRes = ffmpeg.avcodec_open2(_codecCtx, codec, &opts);
        if (opts != null)
        {
            ffmpeg.av_dict_free(&opts);
        }

        if (openRes < 0)
        {
            LogDiagnostic($"avcodec_open2 failed ({openRes}) for {dstW}x{dstH}@{fps}fps");
            ReleaseContexts();
            return false;
        }

        _swsCtx = ffmpeg.sws_getContext(
            srcW, srcH, AVPixelFormat.AV_PIX_FMT_BGRA,
            dstW, dstH, AVPixelFormat.AV_PIX_FMT_YUV420P,
            ffmpeg.SWS_BILINEAR, null, null, null);

        if (_swsCtx == null)
        {
            LogDiagnostic("sws_getContext returned null.");
            ReleaseContexts();
            return false;
        }

        _yuvFrame = ffmpeg.av_frame_alloc();
        _yuvFrame->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
        _yuvFrame->width = dstW;
        _yuvFrame->height = dstH;
        var bufRes = ffmpeg.av_frame_get_buffer(_yuvFrame, 32);
        if (bufRes < 0)
        {
            LogDiagnostic($"av_frame_get_buffer failed ({bufRes}).");
            ReleaseContexts();
            return false;
        }

        _packet = ffmpeg.av_packet_alloc();

        _srcW = srcW;
        _srcH = srcH;
        _dstW = dstW;
        _dstH = dstH;
        _fps = fps;
        _bitrateKbps = bitrateKbps;
        _pts = 0;

        LogDiagnostic($"Encoder configured: {srcW}x{srcH} -> {dstW}x{dstH} @ {fps}fps, {bitrateKbps}kbps, baseline yuv420p, repeat-headers=1");
        return true;
    }

    private void ReleaseContexts()
    {
        if (_packet != null)
        {
            fixed (AVPacket** p = &_packet) ffmpeg.av_packet_free(p);
            _packet = null;
        }
        if (_yuvFrame != null)
        {
            fixed (AVFrame** p = &_yuvFrame) ffmpeg.av_frame_free(p);
            _yuvFrame = null;
        }
        if (_swsCtx != null)
        {
            ffmpeg.sws_freeContext(_swsCtx);
            _swsCtx = null;
        }
        if (_codecCtx != null)
        {
            fixed (AVCodecContext** p = &_codecCtx) ffmpeg.avcodec_free_context(p);
            _codecCtx = null;
        }
    }

    private static void LogDiagnostic(string message)
    {
        try
        {
            File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:O}] [H264Encoder] {message}\n");
        }
        catch
        {
            // ignore logging failures
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            ReleaseContexts();
        }
    }
}
