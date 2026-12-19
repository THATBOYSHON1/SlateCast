using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FFmpeg.AutoGen;

namespace SlateCast.Host.Wpf.Media;

public sealed record HlsSegment(long Sequence, byte[] Data, double DurationSeconds);

/// <summary>
/// Rolling in-memory MPEG-TS HLS ring buffer (zero SSD/disk writes, $0 Azure bandwidth).
/// Remuxes the already-encoded Annex-B H.264 stream (respecting window isolation, crop, and
/// privacy masks/curtain) into 1.5–2.0s MPEG-TS segments for stock PS4 WebKit & Smart TVs.
/// </summary>
public sealed unsafe class HlsStreamService : IDisposable
{
    private const int MaxSegments = 6;
    private const double TargetSegmentSeconds = 1.8;

    private readonly object _lock = new();
    private readonly List<HlsSegment> _segments = [];
    private readonly MemoryStream _currentTs = new();

    private long _nextSequence = 1;
    private long _videoPts;
    private Stopwatch? _segmentWatch;
    private bool _enabled;

    public bool IsEnabled
    {
        get { lock (_lock) return _enabled; }
        set
        {
            lock (_lock)
            {
                _enabled = value;
                if (!value)
                {
                    _segments.Clear();
                    _currentTs.SetLength(0);
                    _segmentWatch = null;
                }
                else
                {
                    _segmentWatch = Stopwatch.StartNew();
                }
            }
        }
    }

    public bool HasPlaylist
    {
        get { lock (_lock) return _segments.Count > 0; }
    }

    /// <summary>
    /// Ingests an encoded Annex-B H.264 frame (from H264EncoderService) and wraps it into
    /// MPEG-TS packets inside the in-memory ring buffer. Zero disk I/O.
    /// </summary>
    public void PushH264Frame(byte[] annexBData, int fps)
    {
        if (annexBData.Length == 0) return;

        lock (_lock)
        {
            if (!_enabled) return;
            _segmentWatch ??= Stopwatch.StartNew();

            var isIdr = ContainsIdrNal(annexBData);
            var elapsed = _segmentWatch.Elapsed.TotalSeconds;

            // Rotate segment cleanly on an IDR keyframe boundary once target duration is reached
            if (isIdr && _currentTs.Length > 0 && elapsed >= TargetSegmentSeconds)
            {
                FinalizeCurrentSegment(elapsed);
            }

            // Write PAT + PMT at the start of every segment for clean random-access decoding on PS4/TVs
            if (_currentTs.Length == 0)
            {
                WritePatPacket(_currentTs);
                WritePmtPacket(_currentTs);
            }

            var pts90k = _videoPts;
            _videoPts += Math.Max(1500, 90000 / Math.Max(1, fps));

            WritePesVideoPackets(_currentTs, annexBData, pts90k, isIdr);

            // Force rotate if no IDR arrived within 4 seconds so playlist never stalls
            if (elapsed >= 4.0 && _currentTs.Length > 0)
            {
                FinalizeCurrentSegment(elapsed);
            }
        }
    }

    public string BuildPlaylist()
    {
        lock (_lock)
        {
            var sb = new StringBuilder();
            sb.AppendLine("#EXTM3U");
            sb.AppendLine("#EXT-X-VERSION:3");
            sb.AppendLine("#EXT-X-TARGETDURATION:3");
            var mediaSeq = _segments.Count > 0 ? _segments[0].Sequence : _nextSequence;
            sb.AppendLine($"#EXT-X-MEDIA-SEQUENCE:{mediaSeq}");

            foreach (var seg in _segments)
            {
                sb.AppendLine($"#EXTINF:{seg.DurationSeconds:0.000},");
                sb.AppendLine($"/hls/seg_{seg.Sequence}.ts");
            }

            return sb.ToString();
        }
    }

    public byte[]? GetSegment(long sequence)
    {
        lock (_lock)
        {
            return _segments.FirstOrDefault(s => s.Sequence == sequence)?.Data;
        }
    }

    private void FinalizeCurrentSegment(double durationSeconds)
    {
        var data = _currentTs.ToArray();
        _currentTs.SetLength(0);
        _segmentWatch?.Restart();

        if (data.Length == 0) return;

        _segments.Add(new HlsSegment(_nextSequence++, data, Math.Clamp(durationSeconds, 0.5, 5.0)));
        while (_segments.Count > MaxSegments)
        {
            _segments.RemoveAt(0);
        }
    }

    private static bool ContainsIdrNal(byte[] data)
    {
        for (var i = 0; i < data.Length - 4; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                var startLen = 0;
                if (data[i + 2] == 1) startLen = 3;
                else if (i + 4 < data.Length && data[i + 2] == 0 && data[i + 3] == 1) startLen = 4;

                if (startLen > 0)
                {
                    var nalType = data[i + startLen] & 0x1F;
                    if (nalType == 5) return true; // IDR slice
                    i += startLen;
                }
            }
        }
        return false;
    }

    // ---- Minimal standards-compliant MPEG-TS packetizer (PID 0x0000 PAT, 0x1000 PMT, 0x0100 H.264) ----
    private byte _patCc;
    private byte _pmtCc;
    private byte _vidCc;

    private void WritePatPacket(Stream output)
    {
        var pkt = new byte[188];
        Array.Fill(pkt, (byte)0xFF);
        pkt[0] = 0x47;
        pkt[1] = 0x40;
        pkt[2] = 0x00;
        pkt[3] = (byte)(0x10 | (_patCc++ & 0x0F));
        pkt[4] = 0x00; // pointer field

        var pat = new byte[]
        {
            0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00,
            0x00, 0x01, 0xF0, 0x00
        };
        var crc = Crc32Mpeg(pat);
        Buffer.BlockCopy(pat, 0, pkt, 5, pat.Length);
        pkt[17] = (byte)(crc >> 24);
        pkt[18] = (byte)(crc >> 16);
        pkt[19] = (byte)(crc >> 8);
        pkt[20] = (byte)crc;
        output.Write(pkt, 0, 188);
    }

    private void WritePmtPacket(Stream output)
    {
        var pkt = new byte[188];
        Array.Fill(pkt, (byte)0xFF);
        pkt[0] = 0x47;
        pkt[1] = 0x50;
        pkt[2] = 0x00;
        pkt[3] = (byte)(0x10 | (_pmtCc++ & 0x0F));
        pkt[4] = 0x00; // pointer field

        // Program map with H.264 stream type 0x1B on PID 0x0100
        var pmt = new byte[]
        {
            0x02, 0xB0, 0x12, 0x00, 0x01, 0xC1, 0x00, 0x00,
            0xE1, 0x00, // PCR PID 0x0100
            0xF0, 0x00, // program info length 0
            0x1B, 0xE1, 0x00, 0xF0, 0x00 // H.264 on PID 0x0100
        };
        var crc = Crc32Mpeg(pmt);
        Buffer.BlockCopy(pmt, 0, pkt, 5, pmt.Length);
        pkt[22] = (byte)(crc >> 24);
        pkt[23] = (byte)(crc >> 16);
        pkt[24] = (byte)(crc >> 8);
        pkt[25] = (byte)crc;
        output.Write(pkt, 0, 188);
    }

    private void WritePesVideoPackets(Stream output, byte[] annexB, long pts90k, bool isKey)
    {
        // Build PES header (PTS only, unbounded video length 0x0000)
        var pes = new byte[14 + annexB.Length];
        pes[0] = 0x00; pes[1] = 0x00; pes[2] = 0x01; pes[3] = 0xE0;
        pes[4] = 0x00; pes[5] = 0x00;
        pes[6] = 0x80; pes[7] = 0x80; pes[8] = 0x05;

        pes[9]  = (byte)(0x21 | ((pts90k >> 29) & 0x0E));
        pes[10] = (byte)(pts90k >> 22);
        pes[11] = (byte)(0x01 | ((pts90k >> 14) & 0xFE));
        pes[12] = (byte)(pts90k >> 7);
        pes[13] = (byte)(0x01 | ((pts90k << 1) & 0xFE));

        Buffer.BlockCopy(annexB, 0, pes, 14, annexB.Length);

        var offset = 0;
        var first = true;
        var pkt = new byte[188];

        while (offset < pes.Length)
        {
            Array.Fill(pkt, (byte)0xFF);
            var remaining = pes.Length - offset;

            pkt[0] = 0x47;
            pkt[1] = (byte)((first ? 0x40 : 0x00) | 0x01);
            pkt[2] = 0x00;

            if (first)
            {
                // Include PCR adaptation field on first packet of frame
                var maxPayload = 188 - 4 - 8;
                var copyLen = Math.Min(remaining, maxPayload);
                var stuffLen = maxPayload - copyLen;

                pkt[3] = (byte)(0x30 | (_vidCc++ & 0x0F));
                pkt[4] = (byte)(7 + stuffLen);
                pkt[5] = (byte)(isKey ? 0x50 : 0x10); // random_access + PCR flag

                var pcrBase = pts90k;
                pkt[6] = (byte)(pcrBase >> 25);
                pkt[7] = (byte)(pcrBase >> 17);
                pkt[8] = (byte)(pcrBase >> 9);
                pkt[9] = (byte)(pcrBase >> 1);
                pkt[10] = (byte)(((pcrBase & 1) << 7) | 0x7E);
                pkt[11] = 0x00;

                var payloadStart = 12 + stuffLen;
                Buffer.BlockCopy(pes, offset, pkt, payloadStart, copyLen);
                offset += copyLen;
                first = false;
            }
            else if (remaining < 184)
            {
                var adaptLen = 184 - remaining;
                pkt[3] = (byte)(0x30 | (_vidCc++ & 0x0F));
                pkt[4] = (byte)(adaptLen - 1);
                if (adaptLen > 1) pkt[5] = 0x00;
                Buffer.BlockCopy(pes, offset, pkt, 4 + adaptLen, remaining);
                offset += remaining;
            }
            else
            {
                pkt[3] = (byte)(0x10 | (_vidCc++ & 0x0F));
                Buffer.BlockCopy(pes, offset, pkt, 4, 184);
                offset += 184;
            }

            output.Write(pkt, 0, 188);
        }
    }

    private static uint Crc32Mpeg(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= (uint)b << 24;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
        }
        return crc;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _segments.Clear();
            _currentTs.Dispose();
        }
    }
}
