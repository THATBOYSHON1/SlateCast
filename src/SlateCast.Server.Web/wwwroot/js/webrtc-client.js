/**
 * WebRTC receiver wrapper with H.264 preference, ICE candidate queuing, and inbound stats polling.
 */
export class WebRtcViewer {
  constructor(videoEl, signaling, iceServers, log, onStats, onState) {
    this.videoEl = videoEl;
    this.signaling = signaling;
    this.iceServers = iceServers;
    this.log = log;
    this.onStats = onStats;
    this.onState = onState;
    this.pc = null;
    this.roomPin = null;
    this.hostConnectionId = null;
    this.pendingCandidates = [];
    this.statsTimer = null;
    this.lastBytes = 0;
    this.lastTimestamp = 0;
  }

  ensurePeerConnection(roomPin, hostConnectionId) {
    if (this.pc) return this.pc;

    this.roomPin = roomPin;
    this.hostConnectionId = hostConnectionId;

    this.pc = new RTCPeerConnection({
      iceServers: this.iceServers,
      iceCandidatePoolSize: 2
    });

    this.pc.ontrack = (event) => {
      this.log(`Track received: ${event.track.kind}`);
      const stream = event.streams && event.streams[0]
        ? event.streams[0]
        : new MediaStream([event.track]);

      if (this.videoEl.srcObject !== stream) {
        this.videoEl.srcObject = stream;
        this.videoEl.play().catch(() => {
          this.log('Autoplay deferred — tap video to start playback.');
        });
      }
      this.onState?.('streaming');
    };

    this.pc.onicecandidate = (event) => {
      if (event.candidate && this.hostConnectionId) {
        this.signaling.sendIceCandidate(this.roomPin, this.hostConnectionId, event.candidate);
      }
    };

    this.pc.oniceconnectionstatechange = () => {
      const state = this.pc?.iceConnectionState ?? 'closed';
      this.log(`ICE state: ${state}`);
      this.onState?.(state);
    };

    this.pc.onconnectionstatechange = () => {
      const state = this.pc?.connectionState ?? 'closed';
      this.log(`Peer connection: ${state}`);
    };

    this.startStatsLoop();
    return this.pc;
  }

  async handleOffer(roomPin, fromConnectionId, payload) {
    const pc = this.ensurePeerConnection(roomPin, fromConnectionId);
    this.hostConnectionId = fromConnectionId;

    await pc.setRemoteDescription({ type: 'offer', sdp: payload.sdp });

    for (const candidate of this.pendingCandidates) {
      try {
        await pc.addIceCandidate(candidate);
      } catch (err) {
        this.log(`Queued ICE add failed: ${err.message}`);
      }
    }
    this.pendingCandidates = [];

    const answer = await pc.createAnswer();
    await pc.setLocalDescription(answer);
    await this.signaling.sendAnswer(roomPin, fromConnectionId, answer.sdp);
    this.log('SDP answer sent to host.');
  }

  async handleIceCandidate(payload) {
    if (!payload?.candidate) return;
    const candidateInit = {
      candidate: payload.candidate,
      sdpMid: payload.sdpMid ?? undefined,
      sdpMLineIndex: payload.sdpMLineIndex ?? undefined
    };

    if (!this.pc || !this.pc.remoteDescription) {
      this.pendingCandidates.push(candidateInit);
      return;
    }

    try {
      await this.pc.addIceCandidate(candidateInit);
    } catch (err) {
      this.log(`ICE candidate error: ${err.message}`);
    }
  }

  startStatsLoop() {
    this.stopStatsLoop();
    this.statsTimer = setInterval(async () => {
      if (!this.pc) return;
      try {
        const stats = await this.pc.getStats();
        let fps = 0;
        let width = 0;
        let height = 0;
        let rttMs = 0;
        let path = 'P2P';
        let bitrateKbps = 0;

        stats.forEach((report) => {
          if (report.type === 'inbound-rtp' && report.kind === 'video') {
            fps = Math.round(report.framesPerSecond || 0);
            width = report.frameWidth || this.videoEl.videoWidth || 0;
            height = report.frameHeight || this.videoEl.videoHeight || 0;

            if (this.lastTimestamp > 0 && report.timestamp > this.lastTimestamp) {
              const dtSec = (report.timestamp - this.lastTimestamp) / 1000;
              const bytes = report.bytesReceived || 0;
              if (bytes >= this.lastBytes && dtSec > 0) {
                bitrateKbps = Math.round(((bytes - this.lastBytes) * 8) / (dtSec * 1000));
              }
            }
            this.lastBytes = report.bytesReceived || 0;
            this.lastTimestamp = report.timestamp || 0;
          }

          if (report.type === 'candidate-pair' && (report.selected || report.nominated) && report.state === 'succeeded') {
            if (typeof report.currentRoundTripTime === 'number') {
              rttMs = Math.round(report.currentRoundTripTime * 1000);
            }
            const localCand = stats.get(report.localCandidateId);
            if (localCand?.candidateType === 'relay') {
              path = 'RELAY';
            } else if (localCand?.candidateType === 'srflx') {
              path = 'SRFLX';
            } else if (localCand?.candidateType === 'host') {
              path = 'HOST';
            }
          }
        });

        this.onStats?.({ fps, width, height, rttMs, path, bitrateKbps });
      } catch {
        // ignore transient stats error
      }
    }, 1000);
  }

  stopStatsLoop() {
    if (this.statsTimer) {
      clearInterval(this.statsTimer);
      this.statsTimer = null;
    }
  }

  close() {
    this.stopStatsLoop();
    if (this.pc) {
      try {
        this.pc.close();
      } catch {
        // ignore
      }
      this.pc = null;
    }
    this.pendingCandidates = [];
    this.hostConnectionId = null;
    if (this.videoEl) {
      this.videoEl.srcObject = null;
    }
  }
}
