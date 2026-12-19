export type HostKind = 'azure' | 'lan';

export interface HostProfile {
  id: string;
  name: string;
  url: string;
  kind: HostKind;
}

export interface RemoteCommandDto {
  roomPin: string;
  viewerId: string;
  kind:
    | 'mouse_move'
    | 'mouse_click'
    | 'mouse_down'
    | 'mouse_up'
    | 'scroll'
    | 'key'
    | 'hotkey'
    | 'text'
    | 'media'
    | 'open_url'
    | 'clipboard'
    | 'host_action';
  action?: string;
  dx?: number;
  dy?: number;
  text?: string;
}

export interface IceServerEntry {
  urls: string[];
  username?: string | null;
  credential?: string | null;
}

export interface IceConfigDto {
  iceServers: IceServerEntry[];
  hasTurnConfigured: boolean;
  defaultStun: string;
}

export interface StreamStats {
  width: number;
  height: number;
  fps: number;
  rttMs: number;
  bitrateKbps: number;
  path: 'HOST' | 'SRFLX' | 'RELAY' | 'WAIT';
  hasAudio: boolean;
}
