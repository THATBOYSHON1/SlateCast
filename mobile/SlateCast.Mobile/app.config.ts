import type { ConfigContext, ExpoConfig } from 'expo/config';

export default ({ config }: ConfigContext): ExpoConfig => ({
  ...config,
  name: 'SlateCast',
  slug: 'slatecast-mobile',
  scheme: 'slatecast',
  version: '1.0.0',
  orientation: 'default',
  userInterfaceStyle: 'dark',
  backgroundColor: '#10151C',
  primaryColor: '#E59A38',
  ios: {
    bundleIdentifier: 'com.thatboyshon.slatecast',
    supportsTablet: true,
    buildNumber: '1',
    // Strictly ZERO App Groups, Push Notification entitlements, or paid Apple capabilities
    // so free Apple ID signing in Sideloadly succeeds cleanly.
    infoPlist: {
      UIBackgroundModes: ['audio'],
      NSLocalNetworkUsageDescription:
        'SlateCast uses your local Wi-Fi network to discover and connect directly to your PC broadcaster on port 5088.',
      NSBonjourServices: ['_slatecast._tcp'],
      NSCameraUsageDescription:
        'SlateCast uses the camera solely to scan the 6-digit pairing QR code shown on your PC.',
      NSMicrophoneUsageDescription:
        'SlateCast uses microphone access permission only if required for WebRTC audio routing.',
      NSAppTransportSecurity: {
        NSAllowsLocalNetworking: true,
      },
      ITSAppUsesNonExemptEncryption: false,
    },
  },
  android: {
    package: 'com.thatboyshon.slatecast',
    versionCode: 1,
    permissions: [
      'INTERNET',
      'ACCESS_NETWORK_STATE',
      'ACCESS_WIFI_STATE',
      'CAMERA',
      'MODIFY_AUDIO_SETTINGS',
      'WAKE_LOCK',
      'FOREGROUND_SERVICE',
      'FOREGROUND_SERVICE_MEDIA_PLAYBACK',
    ],
  },
  plugins: [
    'expo-router',
    [
      'expo-camera',
      {
        cameraPermission:
          'Allow SlateCast to scan the 6-digit pairing QR code shown on your PC.',
      },
    ],
    [
      '@config-plugins/react-native-webrtc',
      {
        cameraPermission:
          'Allow SlateCast camera access for WebRTC signaling compatibility.',
        microphonePermission:
          'Allow SlateCast microphone access for optional two-way WebRTC audio routing.',
      },
    ],
    './plugins/withAndroidNetworkConfig',
  ],
  experiments: {
    typedRoutes: false,
  },
});
