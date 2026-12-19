using System.Collections.Concurrent;
using System.IO;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SlateCast.Host.Wpf.Services;
using SlateCast.Shared.Models;
using SlateCast.Shared.Presets;

namespace SlateCast.Host.Wpf.Media;

/// <summary>
/// Manages per-viewer SIPSorcery RTCPeerConnection sessions and sends Annex-B H.264 Constrained Baseline
/// video frames directly over RTP (zero video bytes through SignalR).
/// Forces immediate IDR keyframes on connect (+500ms follow-up) and responds to RTCP PLI/FIR feedback.
/// </summary>
public sealed class WebRtcHostService(HostSignalingClient signaling, H264EncoderService encoder) : IDisposable
{
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "slatecast-crash.log");

    // iOS Safari-compatible H.264 Constrained Baseline Level 3.1 + packetization-mode=1
    private const string H264Fmtp = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f";

    private readonly ConcurrentDictionary<string, RTCPeerConnection> _peers = new();
    private readonly ConcurrentDictionary<string, string> _connectionIdByViewerId = new();
    private IceConfigDto? _iceConfig;
    private volatile bool _forceKeyFrameNext;

    public int ActivePeerCount => _peers.Count;
    public long TotalPacketsPushed { get; private set; }

    public event Action<string, IcePathKind>? PeerIcePathChanged;
    public event Action<string, RemoteCommandDto>? RemoteCommandReceived;

    public void SetIceConfig(IceConfigDto config) => _iceConfig = config;

    public async Task CreateOfferForViewerAsync(string roomPin, string viewerId, string viewerConnectionId, EncodingPreset preset)
    {
        RemovePeerByViewerId(viewerId);

        var iceServers = new List<RTCIceServer>();
        if (_iceConfig?.IceServers is { Count: > 0 } entries)
        {
            foreach (var entry in entries)
            {
                if (entry.Urls.Length == 0) continue;
                var server = new RTCIceServer { urls = entry.Urls[0] };
                if (!string.IsNullOrWhiteSpace(entry.Username)) server.username = entry.Username;
                if (!string.IsNullOrWhiteSpace(entry.Credential)) server.credential = entry.Credential;
                iceServers.Add(server);
            }
        }
        else
        {
            iceServers.Add(new RTCIceServer { urls = "stun:stun.cloudflare.com:3478" });
        }

        var pc = new RTCPeerConnection(new RTCConfiguration
        {
            iceServers = iceServers,
            X_ICEIncludeAllInterfaceAddresses = true
        });

        var videoFormat = new VideoFormat(VideoCodecsEnum.H264, 96, 90000, H264Fmtp);
        var videoTrack = new MediaStreamTrack(videoFormat, MediaStreamStatusEnum.SendOnly);
        pc.addTrack(videoTrack);

        // Add Opus 48 kHz stereo SendOnly audio track
        var audioFormat = new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2);
        var audioTrack = new MediaStreamTrack(audioFormat, MediaStreamStatusEnum.SendOnly);
        pc.addTrack(audioTrack);

        // Hook up RTCP feedback (PLI/FIR) so Safari / Chrome keyframe requests trigger an immediate IDR frame
        pc.OnReceiveReport += (_, mediaType, report) =>
        {
            if (mediaType == SDPMediaTypesEnum.video && report?.Feedback is not null)
            {
                _forceKeyFrameNext = true;
                encoder.ForceKeyFrame();
            }
        };

        pc.onicecandidate += async candidate =>
        {
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.candidate)) return;
            await signaling.SendIceCandidateAsync(new IceCandidatePayload(
                RoomPin: roomPin,
                TargetConnectionId: viewerConnectionId,
                Candidate: candidate.candidate,
                SdpMid: candidate.sdpMid,
                SdpMLineIndex: candidate.sdpMLineIndex));
        };

        pc.onconnectionstatechange += state =>
        {
            LogDiagnostic($"Viewer {viewerId} peer state -> {state}");
            if (state == RTCPeerConnectionState.connected)
            {
                // Immediate IDR keyframe + follow-up 500ms later so iOS Safari locks on instantly
                TriggerKeyFrameBurst();
                PeerIcePathChanged?.Invoke(viewerId, IcePathKind.Host);
            }
            else if (state is RTCPeerConnectionState.closed or RTCPeerConnectionState.failed or RTCPeerConnectionState.disconnected)
            {
                _peers.TryRemove(viewerConnectionId, out _);
            }
        };

        _peers[viewerConnectionId] = pc;
        _connectionIdByViewerId[viewerId] = viewerConnectionId;

        // Create dedicated DataChannel for low-latency Couch Remote control packets
        var remoteDc = await pc.createDataChannel("slatecast-remote");
        remoteDc.onmessage += (_, _, data) =>
        {
            try
            {
                var json = System.Text.Encoding.UTF8.GetString(data);
                var cmd = System.Text.Json.JsonSerializer.Deserialize<RemoteCommandDto>(json,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (cmd is not null)
                {
                    RemoteCommandReceived?.Invoke(viewerId, cmd);
                }
            }
            catch
            {
                // ignore malformed remote packets
            }
        };

        var offer = pc.createOffer(null);
        await pc.setLocalDescription(offer);

        await signaling.SendOfferAsync(new SdpPayload(
            RoomPin: roomPin,
            TargetConnectionId: viewerConnectionId,
            Type: "offer",
            Sdp: offer.sdp));

        LogDiagnostic($"Sent H.264 Constrained Baseline offer to viewer {viewerId}");
    }

    public void TriggerKeyFrameBurst()
    {
        _forceKeyFrameNext = true;
        encoder.ForceKeyFrame();
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            _forceKeyFrameNext = true;
            encoder.ForceKeyFrame();
        });
    }

    public void HandleAnswer(string fromConnectionId, SdpPayload payload)
    {
        if (!_peers.TryGetValue(fromConnectionId, out var pc)) return;
        var res = pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = payload.Sdp
        });
        LogDiagnostic($"Set remote SDP answer from {fromConnectionId}: {res}");
        TriggerKeyFrameBurst();
    }

    public void HandleIceCandidate(string fromConnectionId, IceCandidatePayload payload)
    {
        if (!_peers.TryGetValue(fromConnectionId, out var pc)) return;
        pc.addIceCandidate(new RTCIceCandidateInit
        {
            candidate = payload.Candidate,
            sdpMid = payload.SdpMid,
            sdpMLineIndex = (ushort)(payload.SdpMLineIndex ?? 0)
        });
    }

    public long PushVideoFrame(byte[] bgraData, int width, int height, EncodingPreset preset)
    {
        if (_peers.IsEmpty) return 0;

        var hasConnected = false;
        foreach (var pc in _peers.Values)
        {
            if (pc.connectionState == RTCPeerConnectionState.connected)
            {
                hasConnected = true;
                break;
            }
        }
        if (!hasConnected) return 0;

        var forceKey = _forceKeyFrameNext;
        _forceKeyFrameNext = false;

        var encoded = encoder.EncodeFrame(bgraData, width, height, preset, forceKey);
        if (encoded is null || encoded.Length == 0) return 0;

        var durationRtp = (uint)(90000 / Math.Max(1, preset.Fps));
        foreach (var pc in _peers.Values)
        {
            if (pc.connectionState == RTCPeerConnectionState.connected)
            {
                pc.SendVideo(durationRtp, encoded);
                TotalPacketsPushed++;
            }
        }
        return encoded.Length;
    }

    public void PushAudioFrame(byte[] opusPacket, uint durationRtp)
    {
        if (_peers.IsEmpty || opusPacket.Length == 0) return;

        foreach (var pc in _peers.Values)
        {
            if (pc.connectionState == RTCPeerConnectionState.connected)
            {
                pc.SendAudio(durationRtp, opusPacket);
            }
        }
    }

    public void RemovePeerByViewerId(string viewerId)
    {
        if (_connectionIdByViewerId.TryRemove(viewerId, out var connId) &&
            _peers.TryRemove(connId, out var pc))
        {
            try { pc.close(); pc.Dispose(); } catch { /* ignore */ }
        }
    }

    public void CloseAll()
    {
        foreach (var pc in _peers.Values)
        {
            try { pc.close(); pc.Dispose(); } catch { /* ignore */ }
        }
        _peers.Clear();
        _connectionIdByViewerId.Clear();
    }

    private static void LogDiagnostic(string message)
    {
        try
        {
            File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:O}] [WebRtcHost] {message}\n");
        }
        catch
        {
            // ignore
        }
    }

    public void Dispose() => CloseAll();
}
