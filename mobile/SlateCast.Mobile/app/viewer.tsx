import React, { useEffect, useRef, useState } from 'react';
import {
  Platform,
  ScrollView,
  StyleSheet,
  Text,
  TouchableOpacity,
  View,
} from 'react-native';
import { router, useLocalSearchParams } from 'expo-router';
import { useKeepAwake } from 'expo-keep-awake';
import { RTCView } from 'react-native-webrtc';
import * as ScreenOrientation from 'expo-screen-orientation';
import {
  ArrowLeft,
  Maximize2,
  RotateCcw,
  Sliders,
  Volume2,
  VolumeX,
} from 'lucide-react-native';
import { Colors, MonoFont } from '../src/theme';
import { SignalingClient } from '../src/services/signalingClient';
import {
  fetchIceConfig,
  loadLastBreadcrumb,
  NativeWebRtcViewer,
  recordBreadcrumb,
} from '../src/services/webrtcService';
import { loadSensitivity } from '../src/services/hostStorage';
import { CouchRemotePanel } from '../src/components/CouchRemotePanel';
import type { RemoteCommandDto, StreamStats } from '../src/types';

export default function ViewerScreen() {
  useKeepAwake();
  const params = useLocalSearchParams<{ serverUrl: string; pin: string }>();
  const serverUrl = params.serverUrl || '';
  const pin = params.pin || '';

  const [streamUrl, setStreamUrl] = useState('');
  const [status, setStatus] = useState('CONNECTING...');
  const [hudVisible, setHudVisible] = useState(true);
  const [fillMode, setFillMode] = useState(false);
  const [muted, setMuted] = useState(false);
  const [landscape, setLandscape] = useState(false);
  const [remoteOpen, setRemoteOpen] = useState(false);
  const [remoteAllowed, setRemoteAllowed] = useState(false);
  const [showLog, setShowLog] = useState(false);
  const [logs, setLogs] = useState<string[]>([]);
  const [sensitivity, setSensitivity] = useState(1.5);
  const [stats, setStats] = useState<StreamStats>({
    width: 0,
    height: 0,
    fps: 0,
    rttMs: 0,
    bitrateKbps: 0,
    path: 'WAIT',
    hasAudio: false,
  });

  const signalingRef = useRef<SignalingClient | null>(null);
  const webrtcRef = useRef<NativeWebRtcViewer | null>(null);
  const hudTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);

  const appendLog = (msg: string) => {
    const ts = new Date().toLocaleTimeString('en-US', { hour12: false });
    setLogs((prev) => [...prev.slice(-24), `[${ts}] ${msg}`]);
  };

  const bumpHud = () => {
    setHudVisible(true);
    if (hudTimerRef.current) clearTimeout(hudTimerRef.current);
    hudTimerRef.current = setTimeout(() => {
      if (!remoteOpen && !showLog) setHudVisible(false);
    }, 3200);
  };

  useEffect(() => {
    loadSensitivity().then(setSensitivity);
    let cancelled = false;

    const boot = async () => {
      try {
        const prevStep = await loadLastBreadcrumb();
        if (prevStep && !cancelled) {
          appendLog(`PREV_SESSION_LAST_STEP: ${prevStep}`);
        }

        const iceServers = await fetchIceConfig(serverUrl, pin);
        appendLog(`ICE servers loaded (${iceServers.length}).`);

        const sig = new SignalingClient({
          onLog: appendLog,
          onApproved: () => { if (!cancelled) setStatus('NEGOTIATING...'); },
          onRejected: (r) => { if (!cancelled) setStatus(r.toUpperCase()); },
          onKicked: (r) => { if (!cancelled) { setStatus(r.toUpperCase()); setStreamUrl(''); } },
          onHostDisconnected: () => { if (!cancelled) { setStatus('HOST ENDED BROADCAST'); setStreamUrl(''); } },
          onRemotePermissionChanged: (allowed) => { if (!cancelled) setRemoteAllowed(allowed); },
          onOffer: async (fromConnId, payload) => {
            try {
              await webrtcRef.current?.handleOffer(pin, fromConnId, payload, iceServers);
            } catch (err: any) {
              appendLog(`Offer error: ${err?.message || String(err)}`);
              if (!cancelled) setStatus('SDP ERROR');
            }
          },
          onIceCandidate: async (_fromConnId, payload) => {
            await webrtcRef.current?.handleIceCandidate(payload);
          },
        });

        const rtc = new NativeWebRtcViewer(
          sig,
          (url) => {
            if (!cancelled && typeof url === 'string' && url.trim().length > 0) {
              recordBreadcrumb('MOUNT_RTCVIEW', url.slice(0, 24));
              setStreamUrl(url);
              setStatus('LIVE');
            }
          },
          (st) => { if (!cancelled) setStats(st); },
          (state) => { if (!cancelled && state === 'failed') setStatus('ICE FAILED'); },
          appendLog
        );

        signalingRef.current = sig;
        webrtcRef.current = rtc;

        await sig.connect(serverUrl);
        const res = await sig.joinRoom(pin, Platform.OS === 'ios' ? 'iPhone App' : 'Android App');
        if (!res.success) {
          setStatus((res.error || 'JOIN FAILED').toUpperCase());
        } else if (res.pendingApproval) {
          setStatus('WAITING FOR APPROVAL...');
        }
      } catch (err: any) {
        if (!cancelled) setStatus((err?.message || 'ERROR').toUpperCase());
      }
    };

    boot();
    bumpHud();

    return () => {
      cancelled = true;
      if (hudTimerRef.current) clearTimeout(hudTimerRef.current);
      ScreenOrientation.unlockAsync().catch(() => {});
      webrtcRef.current?.close();
      signalingRef.current?.leaveRoom(pin);
      signalingRef.current?.disconnect();
    };
  }, [serverUrl, pin]);

  const toggleOrientation = async () => {
    const next = !landscape;
    setLandscape(next);
    await ScreenOrientation.lockAsync(
      next
        ? ScreenOrientation.OrientationLock.LANDSCAPE
        : ScreenOrientation.OrientationLock.PORTRAIT_UP
    ).catch(() => {});
    bumpHud();
  };

  const sendRemote = (cmd: Omit<RemoteCommandDto, 'roomPin' | 'viewerId'>) => {
    const payload: RemoteCommandDto = { ...cmd, roomPin: pin, viewerId: '' };
    if (webrtcRef.current?.sendRemoteOverDataChannel(payload)) return;
    signalingRef.current?.sendRemoteCommand(payload).catch(() => {});
  };

  return (
    <View style={styles.root}>
      <TouchableOpacity activeOpacity={1} style={styles.stage} onPress={bumpHud}>
        {typeof streamUrl === 'string' && streamUrl.trim().length > 0 ? (
          <RTCView
            streamURL={streamUrl}
            style={styles.video}
            objectFit={fillMode ? 'cover' : 'contain'}
            mirror={false}
            zOrder={0}
          />
        ) : (
          <View style={styles.waitBox}>
            <View style={styles.dotPending} />
            <Text style={styles.waitText}>{status}</Text>
          </View>
        )}
      </TouchableOpacity>

      {hudVisible && (
        <>
          <View style={styles.hudTop}>
            <TouchableOpacity style={styles.hudBtn} onPress={() => router.back()}>
              <ArrowLeft size={16} color={Colors.textPrimary} />
            </TouchableOpacity>
            <View style={styles.dotLive} />
            <Text style={styles.hudPin}>{pin}</Text>
            <Text style={styles.telemetry} numberOfLines={1}>
              {stats.width > 0 ? `${stats.width}x${stats.height}` : '--'} · {stats.fps}fps · {stats.rttMs}ms · {stats.path}{stats.hasAudio ? ' · OPUS' : ''}
            </Text>
          </View>

          <View style={styles.hudBottom}>
            <TouchableOpacity style={styles.hudBtn} onPress={() => setFillMode(!fillMode)}>
              <Maximize2 size={14} color={Colors.textPrimary} />
              <Text style={styles.hudBtnText}>{fillMode ? 'FILL' : 'FIT'}</Text>
            </TouchableOpacity>
            <TouchableOpacity style={styles.hudBtn} onPress={toggleOrientation}>
              <RotateCcw size={14} color={Colors.textPrimary} />
            </TouchableOpacity>
            <TouchableOpacity style={styles.hudBtn} onPress={() => setMuted(!muted)}>
              {muted ? <VolumeX size={15} color={Colors.stop} /> : <Volume2 size={15} color={Colors.textPrimary} />}
            </TouchableOpacity>
            <TouchableOpacity style={styles.hudBtn} onPress={() => setShowLog(!showLog)}>
              <Text style={styles.hudBtnText}>LOG</Text>
            </TouchableOpacity>
            <TouchableOpacity
              style={[styles.hudBtn, remoteOpen && { borderColor: Colors.accent }]}
              onPress={() => setRemoteOpen(!remoteOpen)}
            >
              <Sliders size={14} color={remoteOpen ? Colors.accent : Colors.textPrimary} />
              <Text style={[styles.hudBtnText, remoteOpen && { color: Colors.accent }]}>REMOTE</Text>
            </TouchableOpacity>
          </View>
        </>
      )}

      {showLog && (
        <ScrollView style={styles.logBox}>
          {logs.map((line, i) => (
            <Text key={i} style={styles.logLine}>{line}</Text>
          ))}
        </ScrollView>
      )}

      {remoteOpen && (
        <View style={styles.remoteOverlay}>
          <CouchRemotePanel
            roomPin={pin}
            remoteAllowed={remoteAllowed}
            sensitivity={sensitivity}
            onSend={sendRemote}
          />
        </View>
      )}
    </View>
  );
}

const styles = StyleSheet.create({
  root: { flex: 1, backgroundColor: Colors.viewport },
  stage: { flex: 1, alignItems: 'center', justifyContent: 'center' },
  video: { width: '100%', height: '100%', backgroundColor: Colors.viewport },
  waitBox: { alignItems: 'center', gap: 10 },
  dotPending: { width: 9, height: 9, borderRadius: 5, backgroundColor: Colors.accent },
  dotLive: { width: 7, height: 7, borderRadius: 4, backgroundColor: Colors.live },
  waitText: { fontFamily: MonoFont, fontSize: 12, color: Colors.textMuted },
  hudTop: {
    position: 'absolute',
    top: 0, left: 0, right: 0,
    paddingTop: Platform.OS === 'ios' ? 46 : 16,
    paddingBottom: 10,
    paddingHorizontal: 12,
    flexDirection: 'row',
    alignItems: 'center',
    gap: 8,
    backgroundColor: 'rgba(16, 21, 28, 0.90)',
    borderBottomWidth: 1,
    borderBottomColor: Colors.border,
  },
  hudBottom: {
    position: 'absolute',
    bottom: 0, left: 0, right: 0,
    paddingBottom: Platform.OS === 'ios' ? 28 : 12,
    paddingTop: 10,
    paddingHorizontal: 12,
    flexDirection: 'row',
    alignItems: 'center',
    justifyContent: 'space-between',
    gap: 6,
    backgroundColor: 'rgba(16, 21, 28, 0.90)',
    borderTopWidth: 1,
    borderTopColor: Colors.border,
  },
  hudBtn: {
    height: 32,
    paddingHorizontal: 10,
    backgroundColor: Colors.panel,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    flexDirection: 'row',
    alignItems: 'center',
    gap: 5,
  },
  hudBtnText: { fontFamily: MonoFont, fontSize: 10, fontWeight: '700', color: Colors.textPrimary },
  hudPin: { fontFamily: MonoFont, fontSize: 11, fontWeight: '700', color: Colors.textPrimary },
  telemetry: { flex: 1, textAlign: 'right', fontFamily: MonoFont, fontSize: 10, color: Colors.textMuted },
  logBox: {
    position: 'absolute',
    top: Platform.OS === 'ios' ? 92 : 62,
    left: 12, right: 12,
    maxHeight: 160,
    backgroundColor: 'rgba(11, 14, 19, 0.95)',
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    padding: 8,
  },
  logLine: { fontFamily: MonoFont, fontSize: 10, color: Colors.textMuted, lineHeight: 15 },
  remoteOverlay: {
    position: 'absolute',
    left: 0, right: 0, bottom: Platform.OS === 'ios' ? 70 : 54,
    backgroundColor: Colors.panel,
    borderTopWidth: 1,
    borderTopColor: Colors.border,
    padding: 12,
  },
});
