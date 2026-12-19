import { Platform } from 'react-native';

/**
 * Strict Anti-AI-Slop Hardware Studio Matte Palette (matching WPF & Web PWA)
 */
export const Colors = {
  base: '#10151C',
  panel: '#171F2B',
  chrome: '#202F45',
  viewport: '#0B0E13',
  border: '#2C3E56',
  textPrimary: '#E6EDF5',
  textMuted: '#8FA3BF',
  accent: '#E59A38',
  accentPressed: '#CC862A',
  live: '#2ECC71',
  stop: '#E05252',
} as const;

export const MonoFont = Platform.select({
  ios: 'Menlo',
  android: 'monospace',
  default: 'monospace',
});

export const DEFAULT_AZURE_URL =
  'https://ca-slatecast-signal.orangecliff-3570df77.eastus2.azurecontainerapps.io';
export const DEFAULT_LAN_URL = 'http://192.168.1.152:5088';
