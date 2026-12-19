import React, { useRef, useState } from 'react';
import {
  PanResponder,
  StyleSheet,
  Text,
  TextInput,
  TouchableOpacity,
  View,
} from 'react-native';
import * as Haptics from 'expo-haptics';
import * as Clipboard from 'expo-clipboard';
import {
  ClipboardPaste,
  CornerDownLeft,
  ExternalLink,
  Maximize2,
  Pause,
  SkipBack,
  SkipForward,
  Volume2,
  VolumeX,
} from 'lucide-react-native';
import { Colors, MonoFont } from '../theme';
import type { RemoteCommandDto } from '../types';

interface Props {
  roomPin: string;
  remoteAllowed: boolean;
  sensitivity: number;
  onSend: (cmd: Omit<RemoteCommandDto, 'roomPin' | 'viewerId'>) => void;
  onSensitivityChange?: (val: number) => void;
}

export function CouchRemotePanel({
  remoteAllowed,
  sensitivity,
  onSend,
}: Props) {
  const [textValue, setTextValue] = useState('');
  const [tvCode, setTvCode] = useState('');
  const lastTouch = useRef<{ x: number; y: number; moved: boolean; count: number }>({
    x: 0,
    y: 0,
    moved: false,
    count: 0,
  });

  const fire = (cmd: Omit<RemoteCommandDto, 'roomPin' | 'viewerId'>, haptic = true) => {
    if (haptic) {
      Haptics.impactAsync(Haptics.ImpactFeedbackStyle.Light).catch(() => {});
    }
    onSend(cmd);
  };

  const panResponder = useRef(
    PanResponder.create({
      onStartShouldSetPanResponder: () => true,
      onMoveShouldSetPanResponder: () => true,
      onPanResponderGrant: (evt) => {
        const touches = evt.nativeEvent.touches;
        lastTouch.current = {
          x: evt.nativeEvent.pageX,
          y: evt.nativeEvent.pageY,
          moved: false,
          count: touches.length,
        };
      },
      onPanResponderMove: (evt) => {
        const touches = evt.nativeEvent.touches;
        const dx = evt.nativeEvent.pageX - lastTouch.current.x;
        const dy = evt.nativeEvent.pageY - lastTouch.current.y;
        lastTouch.current.x = evt.nativeEvent.pageX;
        lastTouch.current.y = evt.nativeEvent.pageY;
        lastTouch.current.count = Math.max(lastTouch.current.count, touches.length);
        if (Math.hypot(dx, dy) > 1.5) lastTouch.current.moved = true;

        if (touches.length >= 2) {
          onSend({ kind: 'scroll', dy: -dy * 0.12 });
        } else {
          onSend({ kind: 'mouse_move', dx: dx * sensitivity, dy: dy * sensitivity });
        }
      },
      onPanResponderRelease: () => {
        if (!lastTouch.current.moved) {
          const isRight = lastTouch.current.count >= 2;
          Haptics.impactAsync(
            isRight ? Haptics.ImpactFeedbackStyle.Medium : Haptics.ImpactFeedbackStyle.Light
          ).catch(() => {});
          onSend({ kind: 'mouse_click', action: isRight ? 'right' : 'left' });
        }
      },
    })
  ).current;

  const pushClipboard = async () => {
    const clip = textValue.trim() || (await Clipboard.getStringAsync());
    if (clip) {
      fire({ kind: 'clipboard', text: clip });
    }
  };

  return (
    <View style={styles.container}>
      <View style={styles.statusRow}>
        <View
          style={[
            styles.dot,
            { backgroundColor: remoteAllowed ? Colors.live : Colors.stop },
          ]}
        />
        <Text
          style={[
            styles.statusText,
            { color: remoteAllowed ? Colors.live : Colors.stop },
          ]}
        >
          {remoteAllowed ? 'REMOTE ACTIVE' : 'HOST LOCKED — ENABLE IN WPF'}
        </Text>
      </View>

      {/* Media Deck */}
      <View style={styles.row}>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'media', action: 'prev' })}>
          <SkipBack size={15} color={Colors.textPrimary} />
        </TouchableOpacity>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'media', action: 'seek_back' })}>
          <Text style={styles.btnMono}>-10s</Text>
        </TouchableOpacity>
        <TouchableOpacity
          style={[styles.btn, styles.btnAmber]}
          onPress={() => fire({ kind: 'media', action: 'play_pause' })}
        >
          <Pause size={15} color={Colors.base} />
        </TouchableOpacity>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'media', action: 'seek_fwd' })}>
          <Text style={styles.btnMono}>+10s</Text>
        </TouchableOpacity>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'media', action: 'next' })}>
          <SkipForward size={15} color={Colors.textPrimary} />
        </TouchableOpacity>
      </View>

      <View style={styles.row}>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'media', action: 'vol_down' })}>
          <Text style={styles.btnMono}>VOL-</Text>
        </TouchableOpacity>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'media', action: 'mute' })}>
          <VolumeX size={15} color={Colors.textPrimary} />
        </TouchableOpacity>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'media', action: 'vol_up' })}>
          <Volume2 size={15} color={Colors.textPrimary} />
        </TouchableOpacity>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'media', action: 'fullscreen' })}>
          <Maximize2 size={14} color={Colors.textPrimary} />
        </TouchableOpacity>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'media', action: 'escape' })}>
          <Text style={styles.btnMono}>ESC</Text>
        </TouchableOpacity>
      </View>

      {/* Precision Haptic Trackpad */}
      <View style={styles.trackpad} {...panResponder.panHandlers}>
        <Text style={styles.trackpadHint}>
          TRACKPAD · TAP=CLICK · 2F=RIGHT/SCROLL
        </Text>
      </View>

      {/* Keyboard / URL / Clipboard */}
      <View style={styles.row}>
        <TextInput
          style={styles.input}
          value={textValue}
          onChangeText={setTextValue}
          placeholder="Text, URL, or clipboard..."
          placeholderTextColor="#5E718B"
          autoCapitalize="none"
          autoCorrect={false}
        />
        <TouchableOpacity
          style={styles.btnFixed}
          onPress={() => {
            if (textValue) {
              fire({ kind: 'text', text: textValue });
              setTextValue('');
            }
          }}
        >
          <CornerDownLeft size={14} color={Colors.textPrimary} />
        </TouchableOpacity>
        <TouchableOpacity
          style={styles.btnFixed}
          onPress={() => {
            if (textValue.trim()) fire({ kind: 'open_url', text: textValue.trim() });
          }}
        >
          <ExternalLink size={14} color={Colors.accent} />
        </TouchableOpacity>
        <TouchableOpacity style={styles.btnFixed} onPress={pushClipboard}>
          <ClipboardPaste size={14} color={Colors.textPrimary} />
        </TouchableOpacity>
      </View>

      {/* Hardware Hotkeys */}
      <View style={styles.row}>
        {(['Enter', 'Backspace', 'Space', 'F11'] as const).map((k) => (
          <TouchableOpacity key={k} style={styles.btn} onPress={() => fire({ kind: 'key', action: k })}>
            <Text style={styles.btnMono}>{k === 'Backspace' ? 'BKSP' : k.toUpperCase()}</Text>
          </TouchableOpacity>
        ))}
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'hotkey', action: 'Ctrl+C' })}>
          <Text style={styles.btnMono}>^C</Text>
        </TouchableOpacity>
        <TouchableOpacity style={styles.btn} onPress={() => fire({ kind: 'hotkey', action: 'Ctrl+V' })}>
          <Text style={styles.btnMono}>^V</Text>
        </TouchableOpacity>
      </View>

      {/* Host Actions & TV Pairing Push */}
      <View style={styles.row}>
        <TouchableOpacity
          style={styles.btn}
          onPress={() => fire({ kind: 'host_action', action: 'toggle_curtain' })}
        >
          <Text style={styles.btnMono}>CURTAIN</Text>
        </TouchableOpacity>
        <TouchableOpacity
          style={styles.btn}
          onPress={() => fire({ kind: 'host_action', action: 'focus_window' })}
        >
          <Text style={styles.btnMono}>FOCUS</Text>
        </TouchableOpacity>
        <TouchableOpacity
          style={styles.btn}
          onPress={() => fire({ kind: 'host_action', action: 'preset_720p30' })}
        >
          <Text style={styles.btnMono}>720p</Text>
        </TouchableOpacity>
        <TouchableOpacity
          style={styles.btn}
          onPress={() => fire({ kind: 'host_action', action: 'preset_1080p30' })}
        >
          <Text style={styles.btnMono}>1080p</Text>
        </TouchableOpacity>
      </View>

      <View style={styles.row}>
        <TextInput
          style={styles.input}
          value={tvCode}
          onChangeText={(t) => setTvCode(t.toUpperCase().slice(0, 4))}
          placeholder="TV Code (e.g. K7M2)"
          placeholderTextColor="#5E718B"
          autoCapitalize="characters"
          maxLength={4}
        />
        <TouchableOpacity
          style={[styles.btnFixed, { paddingHorizontal: 14, borderColor: Colors.accent }]}
          onPress={() => {
            if (tvCode.length === 4) {
              fire({ kind: 'host_action', action: `pair_tv:${tvCode}` });
              setTvCode('');
            }
          }}
        >
          <Text style={[styles.btnMono, { color: Colors.accent }]}>PAIR TV</Text>
        </TouchableOpacity>
      </View>
    </View>
  );
}

const styles = StyleSheet.create({
  container: { gap: 8 },
  statusRow: { flexDirection: 'row', alignItems: 'center', gap: 6, marginBottom: 2 },
  dot: { width: 7, height: 7, borderRadius: 4 },
  statusText: { fontFamily: MonoFont, fontSize: 10, fontWeight: '700', letterSpacing: 0.6 },
  row: { flexDirection: 'row', gap: 6 },
  btn: {
    flex: 1,
    height: 36,
    backgroundColor: Colors.chrome,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    alignItems: 'center',
    justifyContent: 'center',
  },
  btnFixed: {
    height: 36,
    minWidth: 38,
    paddingHorizontal: 8,
    backgroundColor: Colors.chrome,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    alignItems: 'center',
    justifyContent: 'center',
  },
  btnAmber: { backgroundColor: Colors.accent, borderColor: Colors.accent },
  btnMono: { fontFamily: MonoFont, fontSize: 10, fontWeight: '700', color: Colors.textPrimary },
  trackpad: {
    height: 136,
    backgroundColor: Colors.viewport,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    alignItems: 'center',
    justifyContent: 'center',
  },
  trackpadHint: { fontFamily: MonoFont, fontSize: 10, color: '#5E718B', letterSpacing: 0.6 },
  input: {
    flex: 1,
    height: 36,
    paddingHorizontal: 10,
    backgroundColor: Colors.viewport,
    borderWidth: 1,
    borderColor: Colors.border,
    borderRadius: 4,
    color: Colors.textPrimary,
    fontFamily: MonoFont,
    fontSize: 12,
  },
});
