import React, { useEffect, useState } from 'react';
import {
  ScrollView,
  StyleSheet,
  Text,
  TextInput,
  TouchableOpacity,
  View,
} from 'react-native';
import { Plus, Trash2 } from 'lucide-react-native';
import { Colors, MonoFont } from '../../src/theme';
import {
  loadHosts,
  loadSensitivity,
  saveHosts,
  saveSensitivity,
} from '../../src/services/hostStorage';
import type { HostProfile } from '../../src/types';

export default function HostsScreen() {
  const [hosts, setHosts] = useState<HostProfile[]>([]);
  const [name, setName] = useState('');
  const [url, setUrl] = useState('');
  const [sensitivity, setSensitivity] = useState(1.5);

  useEffect(() => {
    loadHosts().then(setHosts);
    loadSensitivity().then(setSensitivity);
  }, []);

  const addHost = async () => {
    const cleanUrl = url.trim().replace(/\/+$/, '');
    if (!name.trim() || !cleanUrl) return;
    const next: HostProfile[] = [
      ...hosts,
      {
        id: `host-${Date.now()}`,
        name: name.trim(),
        url: cleanUrl,
        kind: cleanUrl.startsWith('https://') ? 'azure' : 'lan',
      },
    ];
    setHosts(next);
    await saveHosts(next);
    setName('');
    setUrl('');
  };

  const removeHost = async (id: string) => {
    if (hosts.length <= 1) return;
    const next = hosts.filter((h) => h.id !== id);
    setHosts(next);
    await saveHosts(next);
  };

  const adjustSens = async (delta: number) => {
    const next = Math.max(0.5, Math.min(3.5, Math.round((sensitivity + delta) * 10) / 10));
    setSensitivity(next);
    await saveSensitivity(next);
  };

  return (
    <ScrollView style={styles.screen} contentContainerStyle={styles.content}>
      <View style={styles.panel}>
        <View style={styles.panelHeader}>
          <Text style={styles.panelTitle}>SAVED PROFILES</Text>
        </View>
        <View style={styles.panelBody}>
          {hosts.map((h) => (
            <View key={h.id} style={styles.hostRow}>
              <View style={{ flex: 1 }}>
                <Text style={styles.hostName}>{h.name}</Text>
                <Text style={styles.hostUrl} numberOfLines={1}>{h.url}</Text>
              </View>
              {h.id !== 'azure-default' && (
                <TouchableOpacity onPress={() => removeHost(h.id)} hitSlop={8}>
                  <Trash2 size={16} color={Colors.stop} />
                </TouchableOpacity>
              )}
            </View>
          ))}
        </View>
      </View>

      <View style={styles.panel}>
        <View style={styles.panelHeader}>
          <Text style={styles.panelTitle}>ADD HOST</Text>
        </View>
        <View style={styles.panelBody}>
          <TextInput
            style={styles.input}
            value={name}
            onChangeText={setName}
            placeholder="Label (e.g. Office PC LAN)"
            placeholderTextColor="#5E718B"
          />
          <TextInput
            style={styles.input}
            value={url}
            onChangeText={setUrl}
            placeholder="http://192.168.1.152:5088"
            placeholderTextColor="#5E718B"
            autoCapitalize="none"
            autoCorrect={false}
          />
          <TouchableOpacity style={styles.addBtn} onPress={addHost}>
            <Plus size={15} color={Colors.base} />
            <Text style={styles.addBtnText}>SAVE HOST</Text>
          </TouchableOpacity>
        </View>
      </View>

      <View style={styles.panel}>
        <View style={styles.panelHeader}>
          <Text style={styles.panelTitle}>TRACKPAD SENSITIVITY</Text>
        </View>
        <View style={[styles.panelBody, { flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between' }]}>
          <TouchableOpacity style={styles.stepBtn} onPress={() => adjustSens(-0.2)}>
            <Text style={styles.stepText}>-</Text>
          </TouchableOpacity>
          <Text style={styles.sensValue}>{sensitivity.toFixed(1)}x</Text>
          <TouchableOpacity style={styles.stepBtn} onPress={() => adjustSens(0.2)}>
            <Text style={styles.stepText}>+</Text>
          </TouchableOpacity>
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
    backgroundColor: Colors.chrome,
    borderBottomWidth: 1,
    borderBottomColor: Colors.border,
    paddingHorizontal: 14,
    paddingVertical: 10,
  },
  panelTitle: { fontFamily: MonoFont, fontSize: 10.5, fontWeight: '700', color: Colors.textMuted, letterSpacing: 0.8 },
  panelBody: { padding: 12, gap: 10 },
  hostRow: {
    flexDirection: 'row',
    alignItems: 'center',
    gap: 10,
    backgroundColor: Colors.base,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    padding: 10,
  },
  hostName: { fontSize: 13, fontWeight: '600', color: Colors.textPrimary },
  hostUrl: { fontFamily: MonoFont, fontSize: 10, color: Colors.textMuted, marginTop: 2 },
  input: {
    height: 38,
    paddingHorizontal: 10,
    backgroundColor: Colors.viewport,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    color: Colors.textPrimary,
    fontFamily: MonoFont,
    fontSize: 12,
  },
  addBtn: {
    height: 40,
    backgroundColor: Colors.accent,
    borderRadius: 4,
    flexDirection: 'row',
    alignItems: 'center',
    justifyContent: 'center',
    gap: 6,
  },
  addBtnText: { fontFamily: MonoFont, fontSize: 11, fontWeight: '700', color: Colors.base },
  stepBtn: {
    width: 48,
    height: 38,
    backgroundColor: Colors.chrome,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    alignItems: 'center',
    justifyContent: 'center',
  },
  stepText: { fontFamily: MonoFont, fontSize: 18, color: Colors.textPrimary, fontWeight: '700' },
  sensValue: { fontFamily: MonoFont, fontSize: 18, color: Colors.accent, fontWeight: '700' },
});
