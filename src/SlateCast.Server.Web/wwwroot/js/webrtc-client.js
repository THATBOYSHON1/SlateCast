/**
 * WebRTC receiver wrapper with iOS Safari autoplay compliance, H.264 preference,
 * ICE candidate queuing, and full inbound-rtp decode diagnostics.
 */
export class WebRtcViewer {
  constructor(videoEl, signaling, iceServers, log, onStats, onState, onAutoplayBlocked, onAudioTrack) {
    this.videoEl = videoEl;
    this.signaling = signaling;
    this.iceServers = iceServers;
    this.log = log;
    this.onStats = onStats;
    this.onState = onState;
    this.onAutoplayBlocked = onAutoplayBlocked;
    this.onAudioTrack = onAudioTrack;
    this.pc = null;
    this.roomPin = null;
    this.hostConnectionId = null;
    this.pendingCandidates = [];
    this.statsTimer = null;
    this.lastBytes = 0;
    this.lastTimestamp = 0;
    this.lastLoggedStatsAt = 0;
  }

  ensurePeerConnection(roomPin, hostConnectionId) {
    if (this.pc) return this.pc;

    this.roomPin = roomPin;
    this.hostConnectionId = hostConnectionId;

    // Enforce iOS Safari inline autoplay attributes programmatically before attaching srcObject
    this.videoEl.muted = true;
    this.videoEl.playsInline = true;
    this.videoEl.autoplay = true;
    this.videoEl.setAttribute('playsinline', '');
    this.videoEl.setAttribute('webkit-playsinline', '');
    this.videoEl.setAttribute('muted', '');

    this.videoEl.onloadedmetadata = () => {
      this.log(`Video metadata: ${this.videoEl.videoWidth}x${this.videoEl.videoHeight}`);
      this.tryPlayVideo('loadedmetadata');
    };

    this.pc = new RTCPeerConnection({
      iceServers: this.iceServers,
      iceCandidatePoolSize: 2
    });

    this.pc.ontrack = (event) => {
      this.log(`Track received: ${event.track.kind} (readyState=${event.track.readyState})`);
      const stream = event.streams && event.streams[0]
        ? event.streams[0]
        : new MediaStream([event.track]);

      if (this.videoEl.srcObject !== stream) {
        this.videoEl.srcObject = stream;
      }
      this.tryPlayVideo('ontrack');
      if (event.track.kind === 'audio') {
        this.onAudioTrack?.();
      }
      this.onState?.('streaming');
    };

    this.pc.ondatachannel = (event) => {
      if (event.channel?.label === 'slatecast-remote') {
        this.remoteChannel = event.channel;
        this.log('Remote control DataChannel ready.');
      }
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

  tryPlayVideo(source) {
    const playPromise = this.videoEl.play();
    if (playPromise && typeof playPromise.catch === 'function') {
      playPromise
        .then(() => {
          this.onAutoplayBlocked?.(false);
        })
        .catch((err) => {
          this.log(`Autoplay blocked on ${source}: ${err.message}`);
          this.onAutoplayBlocked?.(true);
        });
    }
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
        let bytesReceived = 0;
        let framesDecoded = 0;
        let keyFramesDecoded = 0;
        let codecName = 'unknown';

        stats.forEach((report) => {
          if (report.type === 'inbound-rtp' && report.kind === 'video') {
            fps = Math.round(report.framesPerSecond || 0);
            width = report.frameWidth || this.videoEl.videoWidth || 0;
            height = report.frameHeight || this.videoEl.videoHeight || 0;
            bytesReceived = report.bytesReceived || 0;
            framesDecoded = report.framesDecoded || 0;
            keyFramesDecoded = report.keyFramesDecoded || 0;

            if (report.codecId) {
              const codecReport = stats.get(report.codecId);
              if (codecReport?.mimeType) {
                codecName = codecReport.mimeType;
              }
            }

            if (this.lastTimestamp > 0 && report.timestamp > this.lastTimestamp) {
              const dtSec = (report.timestamp - this.lastTimestamp) / 1000;
              if (bytesReceived >= this.lastBytes && dtSec > 0) {
                bitrateKbps = Math.round(((bytesReceived - this.lastBytes) * 8) / (dtSec * 1000));
              }
            }
            this.lastBytes = bytesReceived;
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

        const now = Date.now();
        if (now - this.lastLoggedStatsAt >= 3000) {
          this.lastLoggedStatsAt = now;
          this.log(`RX ${codecName} · ${width}x${height} · ${fps}fps · decoded=${framesDecoded} (kf=${keyFramesDecoded}) · bytes=${bytesReceived}`);
        }

        this.onStats?.({ fps, width, height, rttMs, path, bitrateKbps, bytesReceived, framesDecoded, keyFramesDecoded, codecName });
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

  sendRemoteOverDataChannel(command) {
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
