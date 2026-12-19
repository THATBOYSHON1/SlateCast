using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FFmpeg.AutoGen;
using SlateCast.Shared.Presets;

namespace SlateCast.Host.Wpf.Media;

/// <summary>
/// Direct FFmpeg.AutoGen 7.x H.264 encoder with proper per-codec options and automatic fallback:
/// - Allocates a fresh AVCodecContext per candidate encoder and frees immediately on failure
/// - Never passes libx264-only options into h264_amf or h264_qsv
/// - Configures h264_amf strictly with AV_PIX_FMT_NV12, usage=ultralowlatency, quality=speed, header_insertion_mode=idr
/// - On any hardware codec open failure, logs av_strerror ONCE, remembers it failed for this session,
///   and immediately falls back to libx264 (AV_PIX_FMT_YUV420P, baseline, repeat-headers=1, annexb=1, bframes=0)
/// </summary>
public sealed unsafe class H264EncoderService : IDisposable
{
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "slatecast-crash.log");

    private readonly object _lock = new();
    private readonly HashSet<string> _failedCodecs = new(StringComparer.OrdinalIgnoreCase);

    private bool _ffmpegLoaded;
    private AVCodecContext* _codecCtx;
    private SwsContext* _swsCtx;
    private AVFrame* _encFrame;
    private AVPacket* _packet;
    private AVPixelFormat _activePixFmt = AVPixelFormat.AV_PIX_FMT_YUV420P;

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
    public string ActiveEncoderShortName => ActiveEncoderName switch
    {
        "h264_amf" => "AMF",
        "h264_qsv" => "QSV",
        "libx264" => "x264",
        _ => ActiveEncoderName
    };
    public string EncoderPreference { get; set; } = "Auto";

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
                IsNativeFfmpegReady = true;
                StatusMessage = $"FFmpeg ready ({found})";
                LogDiagnostic(StatusMessage);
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
                    if (!InitializeContextsWithFallback(srcWidth, srcHeight, targetW, targetH, preset.Fps, preset.TargetBitrateKbps))
                    {
                        return null;
                    }
                }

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
                        _encFrame->data,
                        _encFrame->linesize);

                    if (scaledH <= 0)
                    {
                        LogDiagnostic($"sws_scale failed (returned {scaledH})");
                        return null;
                    }
                }

                _encFrame->pts = _pts++;

                var sendKey = forceKeyFrame || _forceKeyFrame || EncodedFrameCount == 0;
                if (sendKey)
                {
                    _forceKeyFrame = false;
                    _encFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
                    _encFrame->flags |= ffmpeg.AV_FRAME_FLAG_KEY;
                }
                else
                {
                    _encFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_NONE;
                    _encFrame->flags &= ~ffmpeg.AV_FRAME_FLAG_KEY;
                }

                var ret = ffmpeg.avcodec_send_frame(_codecCtx, _encFrame);
                if (ret < 0)
                {
                    LogDiagnostic($"avcodec_send_frame failed on {ActiveEncoderName}: {DescribeError(ret)}");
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
                        LogDiagnostic($"avcodec_receive_packet failed on {ActiveEncoderName}: {DescribeError(ret)}");
                        return null;
                    }

                    if (_packet->size > 0)
                    {
                        var span = new ReadOnlySpan<byte>(_packet->data, _packet->size);
                        ms.Write(span);
                    }
                }

                if (ms.Length == 0) return null;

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

    private bool InitializeContextsWithFallback(int srcW, int srcH, int dstW, int dstH, int fps, int bitrateKbps)
    {
        var candidates = EncoderPreference switch
        {
            "AMF" => new[] { "h264_amf", "libx264" },
            "QSV" => new[] { "h264_qsv", "libx264" },
            "x264" => new[] { "libx264" },
            _ => new[] { "h264_amf", "h264_qsv", "libx264" }
        };

        foreach (var name in candidates)
        {
            if (_failedCodecs.Contains(name)) continue;

            if (TryOpenCodec(name, dstW, dstH, fps, bitrateKbps, out var pixFmt))
            {
                ActiveEncoderName = name;
                _activePixFmt = pixFmt;
                break;
            }

            // Remember hardware codec failed so we never spam it again this session
            if (name != "libx264")
            {
                _failedCodecs.Add(name);
            }
        }

        if (_codecCtx == null)
        {
            LogDiagnostic($"All H.264 encoder candidates failed for {dstW}x{dstH}@{fps}fps.");
            return false;
        }

        _swsCtx = ffmpeg.sws_getContext(
            srcW, srcH, AVPixelFormat.AV_PIX_FMT_BGRA,
            dstW, dstH, _activePixFmt,
            ffmpeg.SWS_BILINEAR, null, null, null);

        if (_swsCtx == null)
        {
            LogDiagnostic("sws_getContext returned null.");
            ReleaseContexts();
            return false;
        }

        _encFrame = ffmpeg.av_frame_alloc();
        _encFrame->format = (int)_activePixFmt;
        _encFrame->width = dstW;
        _encFrame->height = dstH;
        var bufRes = ffmpeg.av_frame_get_buffer(_encFrame, 32);
        if (bufRes < 0)
        {
            LogDiagnostic($"av_frame_get_buffer failed: {DescribeError(bufRes)}");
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

        StatusMessage = $"Encoder: {ActiveEncoderShortName} ({dstW}x{dstH}@{fps})";
        LogDiagnostic($"Encoder configured: {ActiveEncoderName} {srcW}x{srcH} -> {dstW}x{dstH} @ {fps}fps, {bitrateKbps}kbps, pix_fmt={_activePixFmt}");
        return true;
    }

    private bool TryOpenCodec(string name, int dstW, int dstH, int fps, int bitrateKbps, out AVPixelFormat chosenPixFmt)
    {
        chosenPixFmt = name == "libx264" ? AVPixelFormat.AV_PIX_FMT_YUV420P : AVPixelFormat.AV_PIX_FMT_NV12;

        var codec = ffmpeg.avcodec_find_encoder_by_name(name);
        if (codec == null) return false;

        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        if (ctx == null) return false;

        ctx->width = dstW;
        ctx->height = dstH;
        ctx->time_base = new AVRational { num = 1, den = Math.Max(1, fps) };
        ctx->framerate = new AVRational { num = Math.Max(1, fps), den = 1 };
        ctx->pix_fmt = chosenPixFmt;
        ctx->bit_rate = bitrateKbps * 1000L;
        ctx->rc_max_rate = bitrateKbps * 1200L;
        ctx->rc_buffer_size = bitrateKbps * 2000;
        ctx->gop_size = Math.Max(15, fps * 2);
        ctx->keyint_min = fps;
        ctx->max_b_frames = 0;
        ctx->refs = 1;
        ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        ctx->flags &= ~ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

        AVDictionary* opts = null;
        if (name == "h264_amf")
        {
            ffmpeg.av_dict_set(&opts, "usage", "ultralowlatency", 0);
            ffmpeg.av_dict_set(&opts, "quality", "speed", 0);
            ffmpeg.av_dict_set(&opts, "header_insertion_mode", "idr", 0);
        }
        else if (name == "h264_qsv")
        {
            ffmpeg.av_dict_set(&opts, "preset", "veryfast", 0);
            ffmpeg.av_dict_set(&opts, "look_ahead", "0", 0);
        }
        else if (name == "libx264")
        {
            ffmpeg.av_dict_set(&opts, "preset", "ultrafast", 0);
            ffmpeg.av_dict_set(&opts, "tune", "zerolatency", 0);
            ffmpeg.av_dict_set(&opts, "profile", "baseline", 0);
            ffmpeg.av_dict_set(&opts, "x264-params",
                $"repeat-headers=1:annexb=1:scenecut=0:keyint={Math.Max(15, fps * 2)}:min-keyint={fps}:bframes=0", 0);
        }

        var openRes = ffmpeg.avcodec_open2(ctx, codec, &opts);
        if (opts != null)
        {
            ffmpeg.av_dict_free(&opts);
        }

        if (openRes < 0)
        {
            LogDiagnostic($"avcodec_open2 failed on {name} ({dstW}x{dstH}@{fps}fps): {DescribeError(openRes)}. Falling back.");
            ffmpeg.avcodec_free_context(&ctx);
            return false;
        }

        _codecCtx = ctx;
        chosenPixFmt = ctx->pix_fmt;
        return true;
    }

    private static string DescribeError(int err)
    {
        var buf = new byte[256];
        fixed (byte* p = buf)
        {
            _ = ffmpeg.av_strerror(err, p, (ulong)buf.Length);
        }
        var len = Array.IndexOf(buf, (byte)0);
        var text = len > 0 ? Encoding.ASCII.GetString(buf, 0, len) : "unknown";
        return $"{err} ({text})";
    }

    private void ReleaseContexts()
    {
        if (_packet != null)
        {
            fixed (AVPacket** p = &_packet) ffmpeg.av_packet_free(p);
            _packet = null;
        }
        if (_encFrame != null)
        {
            fixed (AVFrame** p = &_encFrame) ffmpeg.av_frame_free(p);
            _encFrame = null;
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
