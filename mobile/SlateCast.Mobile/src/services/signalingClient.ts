import { HubConnection, HubConnectionBuilder, HubConnectionState, LogLevel } from '@microsoft/signalr';
import type { RemoteCommandDto } from '../types';

export interface SignalHandlers {
  onApproved?: (viewerId: string, hostConnId: string) => void;
  onRejected?: (reason: string) => void;
  onKicked?: (reason: string) => void;
  onHostDisconnected?: (reason: string) => void;
  onOffer?: (fromConnId: string, payload: { sdp: string; type: string }) => void;
  onIceCandidate?: (fromConnId: string, payload: { candidate: string; sdpMid?: string | null; sdpMLineIndex?: number | null }) => void;
  onPinRotated?: (newPin: string) => void;
  onRemotePermissionChanged?: (allowed: boolean) => void;
  onLog?: (msg: string) => void;
}

export class SignalingClient {
  private connection: HubConnection | null = null;
  private readonly handlers: SignalHandlers;

  constructor(handlers: SignalHandlers) {
    this.handlers = handlers;
  }

  get isConnected(): boolean {
    return this.connection?.state === HubConnectionState.Connected;
  }

  async connect(baseUrl: string): Promise<void> {
    await this.disconnect();
    const hubUrl = `${baseUrl.replace(/\/+$/, '')}/hub/signal`;

    this.connection = new HubConnectionBuilder()
      .withUrl(hubUrl)
      .withAutomaticReconnect([0, 1000, 2500, 5000])
      .configureLogging(LogLevel.Warning)
      .build();

    this.connection.on('ViewerApproved', (viewerId: string, hostConnId: string) => {
      this.handlers.onLog?.(`Approved (${viewerId})`);
      this.handlers.onApproved?.(viewerId, hostConnId);
    });

    this.connection.on('ViewerRejected', (reason: string) => {
      this.handlers.onLog?.(`Rejected: ${reason}`);
      this.handlers.onRejected?.(reason);
    });

    this.connection.on('ViewerKicked', (reason: string) => {
      this.handlers.onLog?.(`Kicked: ${reason}`);
      this.handlers.onKicked?.(reason);
    });

    this.connection.on('HostDisconnected', (reason: string) => {
      this.handlers.onLog?.(`Host ended broadcast: ${reason}`);
      this.handlers.onHostDisconnected?.(reason);
    });

    this.connection.on('ReceiveOffer', (fromConnId: string, payload: { sdp: string; type: string }) => {
      this.handlers.onOffer?.(fromConnId, payload);
    });

    this.connection.on('ReceiveIceCandidate', (fromConnId: string, payload: { candidate: string; sdpMid?: string | null; sdpMLineIndex?: number | null }) => {
      this.handlers.onIceCandidate?.(fromConnId, payload);
    });

    this.connection.on('RoomPinRotated', (newPin: string) => {
      this.handlers.onPinRotated?.(newPin);
    });

    this.connection.on('RemotePermissionChanged', (allowed: boolean) => {
      this.handlers.onLog?.(`Remote control ${allowed ? 'ENABLED' : 'LOCKED'}`);
      this.handlers.onRemotePermissionChanged?.(Boolean(allowed));
    });

    await this.connection.start();
    this.handlers.onLog?.(`SignalR connected: ${hubUrl}`);
  }

  async joinRoom(roomPin: string, deviceLabel: string): Promise<{
    success: boolean;
    viewerId?: string;
    pendingApproval?: boolean;
    error?: string;
  }> {
    if (!this.connection) return { success: false, error: 'Not connected.' };
    return await this.connection.invoke('JoinRoom', {
      roomPin,
      deviceLabel,
      userAgent: `SlateCastMobile (${deviceLabel})`,
    });
  }

  async sendAnswer(roomPin: string, targetConnectionId: string, sdp: string): Promise<void> {
    if (!this.connection || !this.isConnected) return;
    await this.connection.invoke('SendAnswer', {
      roomPin,
      targetConnectionId,
      type: 'answer',
      sdp,
    });
  }

  async sendIceCandidate(
    roomPin: string,
    targetConnectionId: string,
    candidate: { candidate: string; sdpMid?: string | null; sdpMLineIndex?: number | null }
  ): Promise<void> {
    if (!this.connection || !this.isConnected) return;
    await this.connection.invoke('SendIceCandidate', {
      roomPin,
      targetConnectionId,
      candidate: candidate.candidate,
      sdpMid: candidate.sdpMid ?? null,
      sdpMLineIndex: candidate.sdpMLineIndex ?? null,
    });
  }

  async sendRemoteCommand(command: RemoteCommandDto): Promise<void> {
    if (!this.connection || !this.isConnected) return;
    await this.connection.invoke('SendRemoteCommand', command);
  }

  async leaveRoom(roomPin: string): Promise<void> {
    if (this.connection && this.isConnected) {
      try {
        await this.connection.invoke('LeaveRoom', roomPin);
      } catch {
        // ignore teardown errors
      }
    }
  }

  async disconnect(): Promise<void> {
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
