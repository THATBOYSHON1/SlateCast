import React, { useCallback, useEffect, useState } from 'react';
import {
  Modal,
  ScrollView,
  StyleSheet,
  Text,
  TextInput,
  TouchableOpacity,
  View,
} from 'react-native';
import { router, useFocusEffect } from 'expo-router';
import { CameraView, useCameraPermissions } from 'expo-camera';
import { Play, QrCode, RefreshCw, X } from 'lucide-react-native';
import { Colors, MonoFont } from '../../src/theme';
import {
  loadActiveHostId,
  loadHosts,
  loadLastPin,
  parsePairingQr,
  saveActiveHostId,
  saveLastPin,
} from '../../src/services/hostStorage';
import { probeServerHealth, type HealthCheckResult } from '../../src/services/lanProbe';
import type { HostProfile } from '../../src/types';

export default function CastScreen() {
  const [hosts, setHosts] = useState<HostProfile[]>([]);
  const [activeHost, setActiveHost] = useState<HostProfile | null>(null);
  const [health, setHealth] = useState<HealthCheckResult | null>(null);
  const [pin, setPin] = useState('');
  const [scannerOpen, setScannerOpen] = useState(false);
  const [error, setError] = useState('');
  const [permission, requestPermission] = useCameraPermissions();

  const refreshData = useCallback(async () => {
    const loaded = await loadHosts();
    const activeId = await loadActiveHostId();
    const lastPin = await loadLastPin();
    setHosts(loaded);
    const chosen = loaded.find((h) => h.id === activeId) || loaded[0];
    setActiveHost(chosen);
    if (lastPin && !pin) setPin(lastPin);
    if (chosen) {
      setHealth(null);
      setHealth(await probeServerHealth(chosen.url));
    }
  }, [pin]);

  useFocusEffect(
    useCallback(() => {
      refreshData();
    }, [refreshData])
  );

  useEffect(() => {
    if (activeHost) {
      probeServerHealth(activeHost.url).then(setHealth);
    }
  }, [activeHost]);

  const selectHost = async (host: HostProfile) => {
    setActiveHost(host);
    await saveActiveHostId(host.id);
    setHealth(null);
    setHealth(await probeServerHealth(host.url));
  };

  const openScanner = async () => {
    if (!permission?.granted) {
      const res = await requestPermission();
      if (!res.granted) {
        setError('Camera permission required to scan QR codes.');
        return;
      }
    }
    setError('');
    setScannerOpen(true);
  };

  const handleQrScanned = ({ data }: { data: string }) => {
    const parsed = parsePairingQr(data);
    if (!parsed) return;
    setScannerOpen(false);
    setPin(parsed.pin);
    saveLastPin(parsed.pin);
    const targetUrl = parsed.baseUrl || activeHost?.url || '';
    if (targetUrl) {
      router.push({ pathname: '/viewer', params: { serverUrl: targetUrl, pin: parsed.pin } });
    }
  };

  const handleConnect = async () => {
    const cleanPin = pin.replace(/\D/g, '');
    if (cleanPin.length !== 6) {
      setError('Enter a valid 6-digit room PIN.');
      return;
    }
    if (!activeHost) {
      setError('Select a host profile first.');
      return;
    }
    setError('');
    await saveLastPin(cleanPin);
    router.push({ pathname: '/viewer', params: { serverUrl: activeHost.url, pin: cleanPin } });
  };

  return (
    <ScrollView style={styles.screen} contentContainerStyle={styles.content}>
      {/* Active Host Selector */}
      <View style={styles.panel}>
        <View style={styles.panelHeader}>
          <Text style={styles.panelTitle}>HOST ENDPOINT</Text>
          <TouchableOpacity onPress={refreshData} hitSlop={8}>
            <RefreshCw size={14} color={Colors.textMuted} />
          </TouchableOpacity>
        </View>
        <View style={styles.panelBody}>
          <View style={styles.hostGrid}>
            {hosts.map((h) => {
              const selected = h.id === activeHost?.id;
              return (
                <TouchableOpacity
                  key={h.id}
                  style={[styles.hostChip, selected && styles.hostChipActive]}
                  onPress={() => selectHost(h)}
                >
                  <Text style={[styles.hostChipText, selected && { color: Colors.accent }]}>
                    {h.name}
                  </Text>
                </TouchableOpacity>
              );
            })}
          </View>

          {activeHost && (
            <View style={styles.endpointRow}>
              <View
                style={[
                  styles.dot,
                  {
                    backgroundColor: !health
                      ? Colors.accent
                      : health.online
                        ? Colors.live
                        : Colors.stop,
                  },
                ]}
              />
              <Text style={styles.endpointUrl} numberOfLines={1}>
                {activeHost.url}
              </Text>
              <Text style={styles.healthTag}>
                {!health
                  ? 'WAIT'
                  : health.online
                    ? health.turnConfigured
                      ? `TURN ${health.latencyMs}ms`
                      : `LAN ${health.latencyMs}ms`
                    : 'OFFLINE'}
              </Text>
            </View>
          )}
        </View>
      </View>

      {/* PIN Connect Box */}
      <View style={styles.panel}>
        <View style={styles.panelHeader}>
          <Text style={styles.panelTitle}>SESSION CONNECT</Text>
          <TouchableOpacity style={styles.qrBtn} onPress={openScanner}>
            <QrCode size={14} color={Colors.accent} />
            <Text style={styles.qrBtnText}>SCAN QR</Text>
          </TouchableOpacity>
        </View>
        <View style={styles.panelBody}>
          <Text style={styles.label}>6-DIGIT ROOM PIN</Text>
          <TextInput
            style={styles.pinInput}
            value={pin}
            onChangeText={(t) => setPin(t.replace(/\D/g, '').slice(0, 6))}
            placeholder="000000"
            placeholderTextColor="#3B4E66"
            keyboardType="number-pad"
            maxLength={6}
            textAlign="center"
          />

          <TouchableOpacity style={styles.connectBtn} onPress={handleConnect}>
            <Play size={15} color={Colors.base} fill={Colors.base} />
            <Text style={styles.connectBtnText}>CONNECT TO PC</Text>
          </TouchableOpacity>

          {error ? <Text style={styles.errorText}>{error}</Text> : null}
        </View>
      </View>

      {/* QR Scanner Modal */}
      <Modal visible={scannerOpen} animationType="slide" onRequestClose={() => setScannerOpen(false)}>
        <View style={styles.scannerRoot}>
          <View style={styles.scannerHeader}>
            <Text style={styles.panelTitle}>SCAN SLATECAST QR CODE</Text>
            <TouchableOpacity onPress={() => setScannerOpen(false)}>
              <X size={20} color={Colors.textPrimary} />
            </TouchableOpacity>
          </View>
          <CameraView
            style={{ flex: 1 }}
            barcodeScannerSettings={{ barcodeTypes: ['qr'] }}
            onBarcodeScanned={handleQrScanned}
          />
        </View>
      </Modal>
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
    paddingHorizontal: 14,
    paddingVertical: 10,
  },
  panelTitle: {
    fontFamily: MonoFont,
    fontSize: 11,
    fontWeight: '700',
    color: Colors.textMuted,
    letterSpacing: 0.8,
  },
  panelBody: { padding: 14, gap: 12 },
  hostGrid: { flexDirection: 'row', flexWrap: 'wrap', gap: 8 },
  hostChip: {
    paddingHorizontal: 12,
    paddingVertical: 7,
    borderRadius: 4,
    borderWidth: 1,
    borderColor: Colors.border,
    backgroundColor: Colors.base,
  },
  hostChipActive: { borderColor: Colors.accent, backgroundColor: Colors.chrome },
  hostChipText: { fontFamily: MonoFont, fontSize: 11, color: Colors.textMuted, fontWeight: '600' },
  endpointRow: {
    flexDirection: 'row',
    alignItems: 'center',
    gap: 8,
    backgroundColor: Colors.viewport,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    paddingHorizontal: 10,
    paddingVertical: 8,
  },
  dot: { width: 7, height: 7, borderRadius: 4 },
  endpointUrl: { flex: 1, fontFamily: MonoFont, fontSize: 10, color: Colors.textMuted },
  healthTag: { fontFamily: MonoFont, fontSize: 10, fontWeight: '700', color: Colors.textPrimary },
  qrBtn: { flexDirection: 'row', alignItems: 'center', gap: 5 },
  qrBtnText: { fontFamily: MonoFont, fontSize: 10, fontWeight: '700', color: Colors.accent },
  label: { fontFamily: MonoFont, fontSize: 10, color: Colors.textMuted, letterSpacing: 0.8 },
  pinInput: {
    height: 58,
    backgroundColor: Colors.viewport,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    color: Colors.textPrimary,
    fontFamily: MonoFont,
    fontSize: 30,
    fontWeight: '700',
    letterSpacing: 12,
  },
  connectBtn: {
    height: 44,
    backgroundColor: Colors.accent,
    borderRadius: 4,
    flexDirection: 'row',
    alignItems: 'center',
    justifyContent: 'center',
    gap: 8,
  },
  connectBtnText: { fontFamily: MonoFont, fontSize: 12, fontWeight: '700', color: Colors.base },
  errorText: { fontFamily: MonoFont, fontSize: 11, color: Colors.stop },
  scannerRoot: { flex: 1, backgroundColor: Colors.base },
  scannerHeader: {
    height: 56,
    backgroundColor: Colors.chrome,
    borderBottomWidth: 1,
    borderBottomColor: Colors.border,
    paddingHorizontal: 16,
    flexDirection: 'row',
    alignItems: 'center',
    justifyContent: 'space-between',
  },
});
