using System.Diagnostics;
using System.IO;
using Concentus;
using Concentus.Enums;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SlateCast.Host.Wpf.Media;

public sealed record AudioOutputDeviceItem(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// Pure-managed WASAPI loopback audio capture (NO Windows ACM / acmStreamOpen):
/// WasapiLoopbackCapture -> BufferedWaveProvider -> ToSampleProvider() ->
/// StereoSampleProvider (mono/stereo/multichannel safe) -> WdlResamplingSampleProvider (48 kHz) ->
/// strictly paced 20 ms frames (960 samples/ch) with silence padding -> Concentus Opus.
/// </summary>
public sealed class AudioCaptureService : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int FrameSamplesPerChannel = 960; // 20 ms @ 48 kHz
    private const int StereoSamplesPerFrame = FrameSamplesPerChannel * Channels; // 1920 floats

    private WasapiLoopbackCapture? _capture;
    private BufferedWaveProvider? _sourceBuffer;
    private ISampleProvider? _sampleChain;
    private CancellationTokenSource? _cts;
    private Task? _paceTask;
    private IOpusEncoder? _opus;

    public bool IsRunning => _paceTask is { IsCompleted: false };
    public bool IsMuted { get; set; }
    public double CurrentLevelDb { get; private set; } = -60.0;

    public event Action<byte[], uint>? OpusFrameEncoded;
    public event Action<double>? LevelChanged;

    public static IReadOnlyList<AudioOutputDeviceItem> EnumerateOutputDevices()
    {
        var list = new List<AudioOutputDeviceItem>
        {
            new("", "Default System Output")
        };

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                list.Add(new AudioOutputDeviceItem(dev.ID, dev.FriendlyName));
            }
        }
        catch
        {
            // ignore enumeration errors
        }

        return list;
    }

    public void Start(string? deviceId = null)
    {
        Stop();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice? device = null;
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                try { device = enumerator.GetDevice(deviceId); } catch { device = null; }
            }
            device ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            _opus = OpusCodecFactory.CreateEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
            _opus.Bitrate = 128000;
            _opus.Complexity = 5;

            _capture = new WasapiLoopbackCapture(device);
            var captureFmt = _capture.WaveFormat;

            _sourceBuffer = new BufferedWaveProvider(captureFmt)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = true,
                BufferDuration = TimeSpan.FromMilliseconds(500)
            };

            ISampleProvider chain = _sourceBuffer.ToSampleProvider();
            if (chain.WaveFormat.Channels != Channels)
            {
                chain = new StereoSampleProvider(chain);
            }
            if (chain.WaveFormat.SampleRate != SampleRate)
            {
                chain = new WdlResamplingSampleProvider(chain, SampleRate);
            }
            _sampleChain = chain;

            _capture.DataAvailable += OnCaptureDataAvailable;
            _capture.StartRecording();

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _paceTask = Task.Factory.StartNew(() => PacingLoop(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "slatecast-crash.log"),
                    $"[{DateTimeOffset.Now:O}] [AudioCapture] Start failed: {ex.Message}\n");
            }
            catch { }
            Stop();
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _paceTask?.Wait(500); } catch { }
        _cts?.Dispose();
        _cts = null;
        _paceTask = null;

        if (_capture is not null)
        {
            try
            {
                _capture.DataAvailable -= OnCaptureDataAvailable;
                _capture.StopRecording();
                _capture.Dispose();
            }
            catch { }
            _capture = null;
        }

        _sampleChain = null;
        _sourceBuffer = null;
        _opus = null;

        CurrentLevelDb = -60.0;
        LevelChanged?.Invoke(-60.0);
    }

    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _sourceBuffer is null) return;
        try
        {
            _sourceBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
        }
        catch
        {
            // never crash capture callback
        }
    }

    private void PacingLoop(CancellationToken ct)
    {
        var floatFrame = new float[StereoSamplesPerFrame];
        var pcmShorts = new short[StereoSamplesPerFrame];
        var opusOut = new byte[1275];

        var sw = Stopwatch.StartNew();
        var nextTickMs = 0.0;
        var levelTick = 0;

        while (!ct.IsCancellationRequested)
        {
            var now = sw.Elapsed.TotalMilliseconds;
            if (now < nextTickMs)
            {
                var sleep = (int)(nextTickMs - now);
                if (sleep > 1) Thread.Sleep(sleep - 1);
                while (sw.Elapsed.TotalMilliseconds < nextTickMs && !ct.IsCancellationRequested)
                {
                    Thread.SpinWait(100);
                }
            }
            nextTickMs += 20.0;
            if (sw.Elapsed.TotalMilliseconds - nextTickMs > 100.0)
            {
                nextTickMs = sw.Elapsed.TotalMilliseconds + 20.0;
            }

            Array.Clear(floatFrame, 0, floatFrame.Length);

            var chain = _sampleChain;
            if (chain is not null && !IsMuted)
            {
                try
                {
                    _ = chain.Read(floatFrame, 0, floatFrame.Length);
                }
                catch
                {
                    Array.Clear(floatFrame, 0, floatFrame.Length);
                }
            }

            // Clamp floats -> 16-bit PCM shorts + RMS level
            double sumSq = 0;
            for (var i = 0; i < StereoSamplesPerFrame; i++)
            {
                var s = Math.Clamp(floatFrame[i], -1.0f, 1.0f);
                pcmShorts[i] = (short)(s * 32767.0f);
                sumSq += s * s;
            }

            if (++levelTick >= 5)
            {
                levelTick = 0;
                var rms = Math.Sqrt(sumSq / StereoSamplesPerFrame);
                var db = rms > 1e-5 ? Math.Clamp(20.0 * Math.Log10(rms), -60.0, 0.0) : -60.0;
                CurrentLevelDb = db;
                LevelChanged?.Invoke(db);
            }

            var opus = _opus;
            if (opus is not null)
            {
                try
                {
                    var len = opus.Encode(pcmShorts.AsSpan(), FrameSamplesPerChannel, opusOut.AsSpan(), opusOut.Length);
                    if (len > 0)
                    {
                        var packet = new byte[len];
                        Buffer.BlockCopy(opusOut, 0, packet, 0, len);
                        OpusFrameEncoded?.Invoke(packet, FrameSamplesPerChannel);
                    }
                }
                catch
                {
                    // drop bad packet safely
                }
            }
        }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Converts mono, stereo, or multichannel (>2ch) float sample streams cleanly to 2-channel stereo.
    /// </summary>
    private sealed class StereoSampleProvider(ISampleProvider source) : ISampleProvider
    {
        private readonly int _srcChannels = source.WaveFormat.Channels;
        private float[] _scratch = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, Channels);

        public int Read(float[] buffer, int offset, int count)
        {
            var frames = count / Channels;
            var srcNeeded = frames * _srcChannels;
            if (_scratch.Length < srcNeeded) _scratch = new float[srcNeeded];

            var read = source.Read(_scratch, 0, srcNeeded);
            var readFrames = read / _srcChannels;

            for (var f = 0; f < readFrames; f++)
            {
                var srcIdx = f * _srcChannels;
                var dstIdx = offset + f * Channels;

                if (_srcChannels == 1)
                {
                    var m = _scratch[srcIdx];
                    buffer[dstIdx] = m;
                    buffer[dstIdx + 1] = m;
                }
                else
                {
                    // For stereo or multichannel (5.1/7.1), take FL/FR cleanly
                    buffer[dstIdx] = _scratch[srcIdx];
                    buffer[dstIdx + 1] = _scratch[srcIdx + 1];
                }
            }

            // Pad remainder with silence if short read
            for (var i = readFrames * Channels; i < count; i++)
            {
                buffer[offset + i] = 0f;
            }

            return count;
        }
    }
}
