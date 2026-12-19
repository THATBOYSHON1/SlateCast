using System.Collections.Concurrent;
using System.Net;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SlateCast.Host.Wpf.Services;
using SlateCast.Shared.Models;
using SlateCast.Shared.Presets;

namespace SlateCast.Host.Wpf.Media;

/// <summary>
/// Manages per-viewer SIPSorcery RTCPeerConnection sessions and sends encoded H.264 NAL units.
/// Zero video bytes ever pass through SignalR.
/// </summary>
public sealed class WebRtcHostService(HostSignalingClient signaling, H264EncoderService encoder) : IDisposable
{
    private readonly ConcurrentDictionary<string, RTCPeerConnection> _peers = new();
    private readonly ConcurrentDictionary<string, string> _connectionIdByViewerId = new();
    private IceConfigDto? _iceConfig;
    private volatile bool _forceKeyFrameNext;

    public int ActivePeerCount => _peers.Count;

    public event Action<string, IcePathKind>? PeerIcePathChanged;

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

        var videoFormat = new VideoFormat(VideoCodecsEnum.H264, 96, 90000);
        var videoTrack = new MediaStreamTrack(videoFormat, MediaStreamStatusEnum.SendOnly);
        pc.addTrack(videoTrack);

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
            if (state == RTCPeerConnectionState.connected)
            {
                _forceKeyFrameNext = true;
                PeerIcePathChanged?.Invoke(viewerId, IcePathKind.Host);
            }
            else if (state is RTCPeerConnectionState.closed or RTCPeerConnectionState.failed or RTCPeerConnectionState.disconnected)
            {
                _peers.TryRemove(viewerConnectionId, out _);
            }
        };

        _peers[viewerConnectionId] = pc;
        _connectionIdByViewerId[viewerId] = viewerConnectionId;

        var offer = pc.createOffer(null);
        await pc.setLocalDescription(offer);

        await signaling.SendOfferAsync(new SdpPayload(
            RoomPin: roomPin,
            TargetConnectionId: viewerConnectionId,
            Type: "offer",
            Sdp: offer.sdp));
    }

    public void HandleAnswer(string fromConnectionId, SdpPayload payload)
    {
        if (!_peers.TryGetValue(fromConnectionId, out var pc)) return;
        pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = payload.Sdp
        });
        _forceKeyFrameNext = true;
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
            }
        }
        return encoded.Length;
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

    public void Dispose() => CloseAll();
}
