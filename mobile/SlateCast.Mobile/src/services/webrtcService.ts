import AsyncStorage from '@react-native-async-storage/async-storage';
import {
  MediaStream,
  RTCIceCandidate,
  RTCPeerConnection,
  RTCSessionDescription,
} from 'react-native-webrtc';
import type { IceConfigDto, IceServerEntry, RemoteCommandDto, StreamStats } from '../types';
import type { SignalingClient } from './signalingClient';

export const BREADCRUMB_KEY = 'slatecast.webrtc.lastBreadcrumb.v1';

export type HandshakeStep =
  | 'IDLE'
  | 'ICE_CONFIG'
  | 'PC_INIT'
  | 'SET_REMOTE_DESC'
  | 'CREATE_ANSWER'
  | 'SET_LOCAL_DESC'
  | 'ADD_ICE'
  | 'ON_TRACK'
  | 'MOUNT_RTCVIEW';

export async function recordBreadcrumb(step: HandshakeStep, detail = ''): Promise<void> {
  try {
    const val = detail ? `${step} (${detail}) @ ${new Date().toISOString()}` : `${step} @ ${new Date().toISOString()}`;
    await AsyncStorage.setItem(BREADCRUMB_KEY, val);
  } catch {
    // never crash while recording breadcrumb
  }
}

export async function loadLastBreadcrumb(): Promise<string | null> {
  try {
    return await AsyncStorage.getItem(BREADCRUMB_KEY);
  } catch {
    return null;
  }
}

/**
 * Strictly sanitizes ICE server objects for iOS RCTConvert+WebRTC.m.
 * CRITICAL: In Objective-C, json[@"username"] != nil is TRUE for NSNull,
 * which throws an unhandled NSException inside -[RTCIceServer initWithURLStrings:username:credential:].
 * Therefore `username` and `credential` MUST be completely omitted unless non-empty strings.
 */
export function sanitizeIceServers(raw: unknown): Array<{ urls: string[]; username?: string; credential?: string }> {
  const fallback = [{ urls: ['stun:stun.cloudflare.com:3478'] }];
  if (!Array.isArray(raw)) return fallback;

  const out: Array<{ urls: string[]; username?: string; credential?: string }> = [];
  for (const item of raw) {
    if (!item || typeof item !== 'object') continue;
    const obj = item as Record<string, unknown>;
    const rawUrls = obj.urls ?? obj.Urls;
    let urls: string[] = [];

    if (typeof rawUrls === 'string' && rawUrls.trim().length > 0) {
      urls = [rawUrls.trim()];
    } else if (Array.isArray(rawUrls)) {
      urls = rawUrls
        .filter((u): u is string => typeof u === 'string' && u.trim().length > 0)
        .map((u) => u.trim());
    }

    if (urls.length === 0) continue;

    const cleanEntry: { urls: string[]; username?: string; credential?: string } = { urls };

    const username = obj.username ?? obj.Username;
    const credential = obj.credential ?? obj.Credential;
    if (
      typeof username === 'string' && username.trim().length > 0 &&
      typeof credential === 'string' && credential.trim().length > 0
    ) {
      cleanEntry.username = username.trim();
      cleanEntry.credential = credential.trim();
    }

    out.push(cleanEntry);
  }

  return out.length > 0 ? out : fallback;
}

export async function fetchIceConfig(baseUrl: string, roomPin: string): Promise<IceServerEntry[]> {
  await recordBreadcrumb('ICE_CONFIG', roomPin);
  try {
    const clean = baseUrl.replace(/\/+$/, '');
    const res = await fetch(`${clean}/api/ice-config?room=${encodeURIComponent(roomPin)}`);
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    const cfg = (await res.json()) as IceConfigDto;
    const sanitized = sanitizeIceServers(cfg?.iceServers);
    return sanitized;
  } catch {
    return [{ urls: ['stun:stun.cloudflare.com:3478'] }];
  }
}

export class NativeWebRtcViewer {
  private pc: RTCPeerConnection | null = null;
  private isClosed = false;
  private remoteDescSet = false;
  private remoteChannel: { readyState: string; send: (data: string) => void } | null = null;
  private roomPin = '';
  private hostConnectionId = '';
  private pendingCandidates: Array<{ candidate: string; sdpMid?: string; sdpMLineIndex?: number }> = [];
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
    if (this.pc && !this.isClosed) return this.pc;

    this.isClosed = false;
    this.remoteDescSet = false;
    this.roomPin = roomPin;
    this.hostConnectionId = hostConnId;

    const cleanServers = sanitizeIceServers(iceServers);
    recordBreadcrumb('PC_INIT', `servers=${cleanServers.length}`);
    this.onLog(`Initializing RTCPeerConnection (${cleanServers.length} ICE entries)`);

    // Pass ONLY clean, non-null configuration keys into Objective-C RCTConvert+WebRTC
    const pcConfig: Record<string, unknown> = {
      iceServers: cleanServers,
      bundlePolicy: 'balanced',
      rtcpMuxPolicy: 'require',
    };

    const pc = new RTCPeerConnection(pcConfig as any);

    (pc as any).addEventListener('track', (event: any) => {
      if (this.isClosed) return;
      const kind = event?.track?.kind || 'media';
      this.onLog(`Track received: ${kind}`);
      recordBreadcrumb('ON_TRACK', kind);

      if (kind === 'audio') {
        this.hasAudioTrack = true;
      }

      try {
        const stream: MediaStream | null =
          event?.streams?.[0] ?? (event?.track ? new MediaStream([event.track]) : null);
        if (stream && typeof stream.toURL === 'function') {
          const url = stream.toURL();
          if (typeof url === 'string' && url.trim().length > 0) {
            this.onStream(url, this.hasAudioTrack);
          }
        }
      } catch (err: any) {
        this.onLog(`onTrack error: ${err?.message || String(err)}`);
      }
    });

    (pc as any).addEventListener('datachannel', (event: any) => {
      if (this.isClosed) return;
      if (event?.channel?.label === 'slatecast-remote') {
        this.remoteChannel = event.channel;
        this.onLog('DataChannel slatecast-remote open.');
      }
    });

    (pc as any).addEventListener('icecandidate', (event: any) => {
      if (this.isClosed) return;
      const c = event?.candidate;
      if (c && typeof c.candidate === 'string' && c.candidate.length > 0 && this.hostConnectionId) {
        this.signaling.sendIceCandidate(this.roomPin, this.hostConnectionId, {
          candidate: c.candidate,
          sdpMid: typeof c.sdpMid === 'string' ? c.sdpMid : null,
          sdpMLineIndex: typeof c.sdpMLineIndex === 'number' ? c.sdpMLineIndex : null,
        });
      }
    });

    (pc as any).addEventListener('iceconnectionstatechange', () => {
      if (this.isClosed) return;
      const state = pc.iceConnectionState || 'unknown';
      this.onLog(`ICE state: ${state}`);
      this.onState(state);
    });

    this.pc = pc;
    this.startStatsPolling();
    return pc;
  }

  async handleOffer(
    roomPin: string,
    fromConnId: string,
    rawPayload: Record<string, unknown>,
    iceServers: IceServerEntry[]
  ): Promise<void> {
    if (this.isClosed) return;

    const rawType = String(rawPayload?.type ?? rawPayload?.Type ?? 'offer').toLowerCase();
    const rawSdp = rawPayload?.sdp ?? rawPayload?.Sdp;

    if (typeof rawSdp !== 'string' || rawSdp.trim().length === 0) {
      this.onLog('Ignored invalid/empty remote SDP offer.');
      return;
    }

    const sdpType = rawType === 'answer' ? 'answer' : 'offer';
    const pc = this.ensurePeer(roomPin, fromConnId, iceServers);
    this.hostConnectionId = fromConnId;

    await recordBreadcrumb('SET_REMOTE_DESC', sdpType);
    const remoteDesc = new RTCSessionDescription({ type: sdpType, sdp: rawSdp });
    await pc.setRemoteDescription(remoteDesc);
    this.remoteDescSet = true;
    this.onLog(`Remote SDP set (${sdpType}, ${rawSdp.length} chars)`);

    // Drain queued ICE candidates now that remoteDescription is set
    const queued = this.pendingCandidates;
    this.pendingCandidates = [];
    for (const cand of queued) {
      await this.addNormalizedCandidate(cand);
    }

    if (this.isClosed) return;

    await recordBreadcrumb('CREATE_ANSWER');
    const answer = await pc.createAnswer();
    if (!answer || typeof answer.sdp !== 'string' || answer.sdp.trim().length === 0) {
      throw new Error('createAnswer returned empty SDP.');
    }

    await recordBreadcrumb('SET_LOCAL_DESC', 'answer');
    const localDesc = new RTCSessionDescription({
      type: 'answer',
      sdp: answer.sdp,
    });
    await pc.setLocalDescription(localDesc);

    await this.signaling.sendAnswer(roomPin, fromConnId, localDesc.sdp || '');
    this.onLog('SDP answer sent.');
  }

  async handleIceCandidate(rawPayload: Record<string, unknown>): Promise<void> {
    if (this.isClosed) return;

    const candidateStr = rawPayload?.candidate ?? rawPayload?.Candidate;
    if (typeof candidateStr !== 'string' || candidateStr.trim().length === 0) {
      // Skip end-of-candidates empty/null packets
      return;
    }

    const rawMid = rawPayload?.sdpMid ?? rawPayload?.SdpMid;
    const rawMLine = rawPayload?.sdpMLineIndex ?? rawPayload?.SdpMLineIndex;

    const normalized: { candidate: string; sdpMid?: string; sdpMLineIndex?: number } = {
      candidate: candidateStr.trim(),
    };

    if (typeof rawMid === 'string' && rawMid.trim().length > 0) {
      normalized.sdpMid = rawMid.trim();
    }
    if (typeof rawMLine === 'number' && Number.isFinite(rawMLine) && rawMLine >= 0) {
      normalized.sdpMLineIndex = Math.trunc(rawMLine);
    }

    // RCTConvert+WebRTC requires at least one of sdpMid or sdpMLineIndex
    if (normalized.sdpMid === undefined && normalized.sdpMLineIndex === undefined) {
      normalized.sdpMLineIndex = 0;
    }

    if (!this.pc || !this.remoteDescSet) {
      this.pendingCandidates.push(normalized);
      return;
    }

    await this.addNormalizedCandidate(normalized);
  }

  private async addNormalizedCandidate(normalized: {
    candidate: string;
    sdpMid?: string;
    sdpMLineIndex?: number;
  }): Promise<void> {
    if (!this.pc || this.isClosed) return;
    await recordBreadcrumb('ADD_ICE');
    try {
      const iceCand = new RTCIceCandidate(normalized as any);
      await this.pc.addIceCandidate(iceCand);
    } catch (err: any) {
      this.onLog(`ICE add skipped: ${err?.message || String(err)}`);
    }
  }

  sendRemoteOverDataChannel(command: RemoteCommandDto): boolean {
    if (this.isClosed || !this.remoteChannel || this.remoteChannel.readyState !== 'open') {
      return false;
    }
    try {
      this.remoteChannel.send(JSON.stringify(command));
      return true;
    } catch {
      return false;
    }
  }

  private startStatsPolling(): void {
    if (this.statsTimer) clearInterval(this.statsTimer);
    this.statsTimer = setInterval(async () => {
      if (!this.pc || this.isClosed) return;
      try {
        const stats = await (this.pc as any).getStats();
        if (!stats || typeof stats.forEach !== 'function') return;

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
        // ignore transient stats errors on teardown
      }
    }, 1000);
  }

  close(): void {
    this.isClosed = true;
    this.remoteDescSet = false;
    if (this.statsTimer) {
      clearInterval(this.statsTimer);
      this.statsTimer = null;
    }
    this.remoteChannel = null;
    this.pendingCandidates = [];
    this.hasAudioTrack = false;
    if (this.pc) {
      const ref = this.pc;
      this.pc = null;
      try { ref.close(); } catch {}
    }
  }
}
