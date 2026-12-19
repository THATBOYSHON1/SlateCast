import { MediaStream, RTCIceCandidate, RTCPeerConnection, RTCSessionDescription } from 'react-native-webrtc';
import type { IceConfigDto, IceServerEntry, RemoteCommandDto, StreamStats } from '../types';
import type { SignalingClient } from './signalingClient';

export async function fetchIceConfig(baseUrl: string, roomPin: string): Promise<IceServerEntry[]> {
  try {
    const clean = baseUrl.replace(/\/+$/, '');
    const res = await fetch(`${clean}/api/ice-config?room=${encodeURIComponent(roomPin)}`);
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    const cfg = (await res.json()) as IceConfigDto;
    if (Array.isArray(cfg.iceServers) && cfg.iceServers.length > 0) {
      return cfg.iceServers;
    }
  } catch {
    // Fallback to public Cloudflare STUN
  }
  return [{ urls: ['stun:stun.cloudflare.com:3478'] }];
}

export class NativeWebRtcViewer {
  private pc: RTCPeerConnection | null = null;
  private remoteChannel: { readyState: string; send: (data: string) => void } | null = null;
  private roomPin = '';
  private hostConnectionId = '';
  private pendingCandidates: Array<{ candidate: string; sdpMid?: string | null; sdpMLineIndex?: number | null }> = [];
  private statsTimer: ReturnType<typeof setInterval> | null = null;
  private lastBytes = 0;
  private lastTimestamp = 0;
  private hasAudioTrack = false;

  constructor(
    private readonly signaling: SignalingClient,
    private readonly onStream: (streamUrl: string, hasAudio: boolean) => void,
    private readonly onStats: (stats: StreamStats) => void,
    private readonly onState: (state: string) => void,
    private readonly onLog: (msg: string) => void
  ) {}

  ensurePeer(roomPin: string, hostConnId: string, iceServers: IceServerEntry[]): RTCPeerConnection {
    if (this.pc) return this.pc;

    this.roomPin = roomPin;
    this.hostConnectionId = hostConnId;

    const pc = new RTCPeerConnection({
      iceServers: iceServers.map((s) => ({
        urls: s.urls,
        ...(s.username ? { username: s.username } : {}),
        ...(s.credential ? { credential: s.credential } : {}),
      })),
    });

    (pc as any).addEventListener('track', (event: any) => {
      this.onLog(`Track received: ${event?.track?.kind || 'media'}`);
      if (event?.track?.kind === 'audio') {
        this.hasAudioTrack = true;
      }
      const stream: MediaStream =
        event?.streams?.[0] ?? new MediaStream([event.track]);
      if (stream && typeof stream.toURL === 'function') {
        this.onStream(stream.toURL(), this.hasAudioTrack);
      }
    });

    (pc as any).addEventListener('datachannel', (event: any) => {
      if (event?.channel?.label === 'slatecast-remote') {
        this.remoteChannel = event.channel;
        this.onLog('DataChannel slatecast-remote open.');
      }
    });

    (pc as any).addEventListener('icecandidate', (event: any) => {
      const c = event?.candidate;
      if (c && this.hostConnectionId) {
        this.signaling.sendIceCandidate(this.roomPin, this.hostConnectionId, {
          candidate: c.candidate,
          sdpMid: c.sdpMid ?? null,
          sdpMLineIndex: c.sdpMLineIndex ?? null,
        });
      }
    });

    (pc as any).addEventListener('iceconnectionstatechange', () => {
      const state = pc.iceConnectionState || 'unknown';
      this.onLog(`ICE state: ${state}`);
      this.onState(state);
    });

    this.pc = pc;
    this.startStatsPolling();
    return pc;
  }

  async handleOffer(roomPin: string, fromConnId: string, sdp: string, iceServers: IceServerEntry[]): Promise<void> {
    const pc = this.ensurePeer(roomPin, fromConnId, iceServers);
    this.hostConnectionId = fromConnId;

    await pc.setRemoteDescription(new RTCSessionDescription({ type: 'offer', sdp }));

    for (const c of this.pendingCandidates) {
      try {
        await pc.addIceCandidate(new RTCIceCandidate(c));
      } catch {
        // ignore stale candidates
      }
    }
    this.pendingCandidates = [];

    const answer = await pc.createAnswer();
    await pc.setLocalDescription(answer);
    await this.signaling.sendAnswer(roomPin, fromConnId, answer.sdp || '');
    this.onLog('SDP answer sent.');
  }

  async handleIceCandidate(payload: { candidate: string; sdpMid?: string | null; sdpMLineIndex?: number | null }): Promise<void> {
    if (!payload.candidate) return;
    if (!this.pc || !this.pc.remoteDescription) {
      this.pendingCandidates.push(payload);
      return;
    }
    try {
      await this.pc.addIceCandidate(new RTCIceCandidate(payload));
    } catch {
      // ignore
    }
  }

  sendRemoteOverDataChannel(command: RemoteCommandDto): boolean {
    if (this.remoteChannel && this.remoteChannel.readyState === 'open') {
      try {
        this.remoteChannel.send(JSON.stringify(command));
        return true;
      } catch {
        return false;
      }
    }
    return false;
  }

  private startStatsPolling(): void {
    if (this.statsTimer) clearInterval(this.statsTimer);
    this.statsTimer = setInterval(async () => {
      if (!this.pc) return;
      try {
        const stats = await (this.pc as any).getStats();
        let width = 0;
        let height = 0;
        let fps = 0;
        let rttMs = 0;
        let bitrateKbps = 0;
        let path: StreamStats['path'] = 'WAIT';

        stats.forEach((report: any) => {
          if (report.type === 'inbound-rtp' && report.kind === 'video') {
            fps = Math.round(report.framesPerSecond || 0);
            width = report.frameWidth || 0;
            height = report.frameHeight || 0;
            const bytes = report.bytesReceived || 0;
            if (this.lastTimestamp > 0 && report.timestamp > this.lastTimestamp) {
              const dt = (report.timestamp - this.lastTimestamp) / 1000;
              if (dt > 0 && bytes >= this.lastBytes) {
                bitrateKbps = Math.round(((bytes - this.lastBytes) * 8) / (dt * 1000));
              }
            }
            this.lastBytes = bytes;
            this.lastTimestamp = report.timestamp || 0;
          }
          if (report.type === 'candidate-pair' && (report.selected || report.nominated) && report.state === 'succeeded') {
            if (typeof report.currentRoundTripTime === 'number') {
              rttMs = Math.round(report.currentRoundTripTime * 1000);
            }
            const local = stats.get(report.localCandidateId);
            if (local?.candidateType === 'relay') path = 'RELAY';
            else if (local?.candidateType === 'srflx') path = 'SRFLX';
            else if (local?.candidateType === 'host') path = 'HOST';
          }
        });

        this.onStats({ width, height, fps, rttMs, bitrateKbps, path, hasAudio: this.hasAudioTrack });
      } catch {
        // ignore transient stats errors
      }
    }, 1000);
  }

  close(): void {
    if (this.statsTimer) {
      clearInterval(this.statsTimer);
      this.statsTimer = null;
    }
    if (this.pc) {
      try { this.pc.close(); } catch {}
      this.pc = null;
    }
    this.remoteChannel = null;
    this.pendingCandidates = [];
    this.hasAudioTrack = false;
  }
}
