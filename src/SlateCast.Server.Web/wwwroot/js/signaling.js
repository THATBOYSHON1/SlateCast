/**
 * Lightweight SignalR client wrapper for SlateCast viewer.
 * Zero video bytes traverse SignalR — only SDP, ICE, and session control events.
 */
export class SignalingClient {
  constructor(hubUrl, handlers, log) {
    this.hubUrl = hubUrl;
    this.handlers = handlers;
    this.log = log;
    this.connection = null;
  }

  async connect() {
    if (!window.signalR) {
      throw new Error('SignalR client library failed to load.');
    }

    this.connection = new window.signalR.HubConnectionBuilder()
      .withUrl(this.hubUrl)
      .withAutomaticReconnect([0, 1000, 2500, 5000])
      .configureLogging(window.signalR.LogLevel.Warning)
      .build();

    this.connection.on('ViewerApproved', (viewerId, hostConnId) => {
      this.log(`Approved as viewer ${viewerId} (host=${hostConnId})`);
      this.handlers.onApproved?.(viewerId, hostConnId);
    });

    this.connection.on('ViewerRejected', (reason) => {
      this.log(`Rejected: ${reason}`);
      this.handlers.onRejected?.(reason);
    });

    this.connection.on('ViewerKicked', (reason) => {
      this.log(`Kicked: ${reason}`);
      this.handlers.onKicked?.(reason);
    });

    this.connection.on('HostDisconnected', (reason) => {
      this.log(`Host disconnected: ${reason}`);
      this.handlers.onHostDisconnected?.(reason);
    });

    this.connection.on('ReceiveOffer', (fromConnId, payload) => {
      this.handlers.onOffer?.(fromConnId, payload);
    });

    this.connection.on('ReceiveIceCandidate', (fromConnId, payload) => {
      this.handlers.onIceCandidate?.(fromConnId, payload);
    });

    this.connection.on('ReceiveTelemetry', (snapshot) => {
      this.handlers.onTelemetry?.(snapshot);
    });

    this.connection.on('RoomPinRotated', (newPin) => {
      this.log(`Room PIN rotated to ${newPin}`);
      this.handlers.onPinRotated?.(newPin);
    });

    this.connection.on('RemotePermissionChanged', (allowed) => {
      this.log(`Remote control ${allowed ? 'ENABLED' : 'LOCKED'} by host.`);
      this.handlers.onRemotePermissionChanged?.(Boolean(allowed));
    });

    this.connection.onreconnecting(() => {
      this.log('SignalR reconnecting...');
      this.handlers.onConnectionState?.('reconnecting');
    });

    this.connection.onreconnected(() => {
      this.log('SignalR reconnected.');
      this.handlers.onConnectionState?.('connected');
    });

    this.connection.onclose(() => {
      this.log('SignalR closed.');
      this.handlers.onConnectionState?.('closed');
    });

    await this.connection.start();
    this.handlers.onConnectionState?.('connected');
    this.log(`SignalR connected (${this.hubUrl})`);
  }

  async joinRoom(roomPin) {
    return await this.connection.invoke('JoinRoom', {
      roomPin,
      deviceLabel: '',
      userAgent: navigator.userAgent || ''
    });
  }

  async sendAnswer(roomPin, targetConnectionId, sdp) {
    await this.connection.invoke('SendAnswer', {
      roomPin,
      targetConnectionId,
      type: 'answer',
      sdp
    });
  }

  async sendIceCandidate(roomPin, targetConnectionId, candidate) {
    await this.connection.invoke('SendIceCandidate', {
      roomPin,
      targetConnectionId,
      candidate: candidate.candidate,
      sdpMid: candidate.sdpMid ?? null,
      sdpMLineIndex: candidate.sdpMLineIndex ?? null
    });
  }

  async sendRemoteCommand(command) {
    if (this.connection && this.connection.state === window.signalR.HubConnectionState.Connected) {
      await this.connection.invoke('SendRemoteCommand', command);
    }
  }

  async leaveRoom(roomPin) {
    if (this.connection && this.connection.state === window.signalR.HubConnectionState.Connected) {
      try {
        await this.connection.invoke('LeaveRoom', roomPin);
      } catch {
        // ignore during teardown
      }
    }
  }

  async disconnect() {
    if (this.connection) {
      try {
        await this.connection.stop();
      } catch {
        // ignore
      }
      this.connection = null;
    }
  }
}
