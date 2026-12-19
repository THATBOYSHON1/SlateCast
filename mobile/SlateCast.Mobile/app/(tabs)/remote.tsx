import React, { useEffect, useRef, useState } from 'react';
import {
  Platform,
  ScrollView,
  StyleSheet,
  Text,
  TextInput,
  TouchableOpacity,
  View,
} from 'react-native';
import { Colors, MonoFont } from '../../src/theme';
import { loadActiveHostId, loadHosts, loadLastPin, loadSensitivity } from '../../src/services/hostStorage';
import { SignalingClient } from '../../src/services/signalingClient';
import { CouchRemotePanel } from '../../src/components/CouchRemotePanel';
import type { RemoteCommandDto } from '../../src/types';

/**
 * Standalone Remote-Only mode over SignalR/LAN (controls PC while PS4 or Smart TV plays HLS).
 */
export default function RemoteOnlyScreen() {
  const [pin, setPin] = useState('');
  const [connected, setConnected] = useState(false);
  const [remoteAllowed, setRemoteAllowed] = useState(false);
  const [sensitivity, setSensitivity] = useState(1.5);
  const [status, setStatus] = useState('DISCONNECTED');
  const signalRef = useRef<SignalingClient | null>(null);

  useEffect(() => {
    loadLastPin().then((p) => { if (p) setPin(p); });
    loadSensitivity().then(setSensitivity);
    return () => {
      signalRef.current?.disconnect();
    };
  }, []);

  const connectRemote = async () => {
    const cleanPin = pin.replace(/\D/g, '');
    if (cleanPin.length !== 6) {
      setStatus('ENTER 6-DIGIT PIN');
      return;
    }
    const hosts = await loadHosts();
    const activeId = await loadActiveHostId();
    const host = hosts.find((h) => h.id === activeId) || hosts[0];

    setStatus('CONNECTING...');
    const client = new SignalingClient({
      onRemotePermissionChanged: (allowed) => setRemoteAllowed(allowed),
      onHostDisconnected: () => {
        setConnected(false);
        setRemoteAllowed(false);
        setStatus('HOST DISCONNECTED');
      },
    });
    signalRef.current = client;

    try {
      await client.connect(host.url);
      const res = await client.joinRoom(cleanPin, Platform.OS === 'ios' ? 'iPhone Remote' : 'Android Remote');
      if (!res.success) {
        setStatus((res.error || 'FAILED').toUpperCase());
        await client.disconnect();
        return;
      }
      setConnected(true);
      setStatus(`LINKED (${host.name})`);
    } catch (err: any) {
      setStatus((err?.message || 'CONNECTION ERROR').toUpperCase());
    }
  };

  const disconnectRemote = async () => {
    if (signalRef.current) {
      await signalRef.current.leaveRoom(pin);
      await signalRef.current.disconnect();
      signalRef.current = null;
    }
    setConnected(false);
    setRemoteAllowed(false);
    setStatus('DISCONNECTED');
  };

  const sendCommand = (cmd: Omit<RemoteCommandDto, 'roomPin' | 'viewerId'>) => {
    signalRef.current?.sendRemoteCommand({
      ...cmd,
      roomPin: pin,
      viewerId: '',
    }).catch(() => {});
  };

  return (
    <ScrollView style={styles.screen} contentContainerStyle={styles.content}>
      <View style={styles.panel}>
        <View style={styles.panelHeader}>
          <Text style={styles.panelTitle}>REMOTE-ONLY LINK (PS4 / TV COMPANION)</Text>
          <Text style={[styles.statusTag, { color: connected ? Colors.live : Colors.textMuted }]}>
            {status}
          </Text>
        </View>
        <View style={styles.row}>
          <TextInput
            style={styles.pinInput}
            value={pin}
            onChangeText={(t) => setPin(t.replace(/\D/g, '').slice(0, 6))}
            placeholder="6-Digit PIN"
            placeholderTextColor="#5E718B"
            keyboardType="number-pad"
            maxLength={6}
            editable={!connected}
          />
          <TouchableOpacity
            style={[styles.btn, connected && { borderColor: Colors.stop }]}
            onPress={connected ? disconnectRemote : connectRemote}
          >
            <Text style={[styles.btnText, { color: connected ? Colors.stop : Colors.base }]}>
              {connected ? 'EXIT' : 'LINK'}
            </Text>
          </TouchableOpacity>
        </View>
      </View>

      <View style={styles.panel}>
        <View style={styles.panelBody}>
          <CouchRemotePanel
            roomPin={pin}
            remoteAllowed={remoteAllowed}
            sensitivity={sensitivity}
            onSend={sendCommand}
          />
        </View>
      </View>
    </ScrollView>
  );
}

const styles = StyleSheet.create({
  screen: { flex: 1, backgroundColor: Colors.base },
  content: { padding: 14, gap: 14 },
  panel: {
    backgroundColor: Colors.panel,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 6,
    overflow: 'hidden',
  },
  panelHeader: {
    flexDirection: 'row',
    alignItems: 'center',
    justifyContent: 'space-between',
    backgroundColor: Colors.chrome,
    borderBottomWidth: 1,
    borderBottomColor: Colors.border,
    paddingHorizontal: 12,
    paddingVertical: 9,
  },
  panelTitle: { fontFamily: MonoFont, fontSize: 10, fontWeight: '700', color: Colors.textMuted },
  statusTag: { fontFamily: MonoFont, fontSize: 9.5, fontWeight: '700' },
  panelBody: { padding: 12 },
  row: { flexDirection: 'row', gap: 8, padding: 12 },
  pinInput: {
    flex: 1,
    height: 38,
    paddingHorizontal: 12,
    backgroundColor: Colors.viewport,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    color: Colors.textPrimary,
    fontFamily: MonoFont,
    fontSize: 15,
    fontWeight: '700',
    letterSpacing: 4,
  },
  btn: {
    width: 84,
    height: 38,
    backgroundColor: Colors.accent,
    borderWidth: 1,
    borderColor: Colors.accent,
    borderRadius: 4,
    alignItems: 'center',
    justifyContent: 'center',
  },
  btnText: { fontFamily: MonoFont, fontSize: 11, fontWeight: '700' },
});
