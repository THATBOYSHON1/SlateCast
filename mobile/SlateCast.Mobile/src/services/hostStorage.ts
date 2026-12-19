import AsyncStorage from '@react-native-async-storage/async-storage';
import { DEFAULT_AZURE_URL, DEFAULT_LAN_URL } from '../theme';
import type { HostProfile } from '../types';

const KEYS = {
  HOSTS: 'slatecast.hosts.v1',
  ACTIVE_HOST_ID: 'slatecast.activeHostId.v1',
  LAST_PIN: 'slatecast.lastPin.v1',
  SENSITIVITY: 'slatecast.sensitivity.v1',
};

export const DEFAULT_HOSTS: HostProfile[] = [
  {
    id: 'azure-default',
    name: 'Azure 5G Cloud',
    url: DEFAULT_AZURE_URL,
    kind: 'azure',
  },
  {
    id: 'lan-default',
    name: 'Home LAN (:5088)',
    url: DEFAULT_LAN_URL,
    kind: 'lan',
  },
];

export async function loadHosts(): Promise<HostProfile[]> {
  try {
    const raw = await AsyncStorage.getItem(KEYS.HOSTS);
    if (!raw) return DEFAULT_HOSTS;
    const parsed = JSON.parse(raw) as HostProfile[];
    return Array.isArray(parsed) && parsed.length > 0 ? parsed : DEFAULT_HOSTS;
  } catch {
    return DEFAULT_HOSTS;
  }
}

export async function saveHosts(hosts: HostProfile[]): Promise<void> {
  await AsyncStorage.setItem(KEYS.HOSTS, JSON.stringify(hosts));
}

export async function loadActiveHostId(): Promise<string> {
  return (await AsyncStorage.getItem(KEYS.ACTIVE_HOST_ID)) || 'azure-default';
}

export async function saveActiveHostId(id: string): Promise<void> {
  await AsyncStorage.setItem(KEYS.ACTIVE_HOST_ID, id);
}

export async function loadLastPin(): Promise<string> {
  return (await AsyncStorage.getItem(KEYS.LAST_PIN)) || '';
}

export async function saveLastPin(pin: string): Promise<void> {
  await AsyncStorage.setItem(KEYS.LAST_PIN, pin);
}

export async function loadSensitivity(): Promise<number> {
  const raw = await AsyncStorage.getItem(KEYS.SENSITIVITY);
  const val = raw ? parseFloat(raw) : 1.5;
  return Number.isFinite(val) ? Math.max(0.5, Math.min(3.5, val)) : 1.5;
}

export async function saveSensitivity(value: number): Promise<void> {
  await AsyncStorage.setItem(KEYS.SENSITIVITY, String(value));
}

/**
 * Parses a scanned QR URL such as https://.../?room=123456 or http://192.168.1.152:5088/?room=123456
 */
export function parsePairingQr(raw: string): { baseUrl: string; pin: string } | null {
  try {
    const url = new URL(raw.trim());
    const pin = (url.searchParams.get('room') || '').replace(/\D/g, '').slice(0, 6);
    if (pin.length !== 6) return null;
    const baseUrl = `${url.protocol}//${url.host}`;
    return { baseUrl, pin };
  } catch {
    const digits = raw.replace(/\D/g, '');
    if (digits.length === 6) {
      return { baseUrl: '', pin: digits };
    }
    return null;
  }
}
