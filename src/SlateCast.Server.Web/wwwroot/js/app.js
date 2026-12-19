import { SignalingClient } from './signaling.js';
import { WebRtcViewer } from './webrtc-client.js';

const el = {
  entryView: document.getElementById('entryView'),
  streamView: document.getElementById('streamView'),
  connectForm: document.getElementById('connectForm'),
  connectBtn: document.getElementById('connectBtn'),
  pinInputs: Array.from(document.querySelectorAll('.pin-digit')),
  entryStatus: document.getElementById('entryStatus'),
  serverDot: document.getElementById('serverDot'),
  serverStateLabel: document.getElementById('serverStateLabel'),
  iceModeBadge: document.getElementById('iceModeBadge'),
  logToggle: document.getElementById('logToggle'),
  logChevron: document.getElementById('logChevron'),
  iceLog: document.getElementById('iceLog'),
  videoStage: document.getElementById('videoStage'),
  remoteVideo: document.getElementById('remoteVideo'),
  waitingOverlay: document.getElementById('waitingOverlay'),
  waitingText: document.getElementById('waitingText'),
  tapToPlayBtn: document.getElementById('tapToPlayBtn'),
  audioUnmuteBanner: document.getElementById('audioUnmuteBanner'),
  remoteToggleBtn: document.getElementById('remoteToggleBtn'),
  remoteDrawer: document.getElementById('remoteDrawer'),
  remoteCloseBtn: document.getElementById('remoteCloseBtn'),
  remotePermBadge: document.getElementById('remotePermBadge'),
  trackpad: document.getElementById('trackpad'),
  trackpadSens: document.getElementById('trackpadSens'),
  remoteTextInput: document.getElementById('remoteTextInput'),
  remoteSendTextBtn: document.getElementById('remoteSendTextBtn'),
  remoteOpenUrlBtn: document.getElementById('remoteOpenUrlBtn'),
  remoteClipBtn: document.getElementById('remoteClipBtn'),
  hudTop: document.getElementById('hudTop'),
  hudBottom: document.getElementById('hudBottom'),
  hudRoomLabel: document.getElementById('hudRoomLabel'),
  teleRes: document.getElementById('teleRes'),
  teleFps: document.getElementById('teleFps'),
  teleRtt: document.getElementById('teleRtt'),
  telePath: document.getElementById('telePath'),
  disconnectBtn: document.getElementById('disconnectBtn'),
  fitToggleBtn: document.getElementById('fitToggleBtn'),
  fitToggleLabel: document.getElementById('fitToggleLabel'),
  zoomResetBtn: document.getElementById('zoomResetBtn'),
  zoomLabel: document.getElementById('zoomLabel'),
  muteBtn: document.getElementById('muteBtn'),
  muteLabel: document.getElementById('muteLabel'),
  muteWave: document.getElementById('muteWave'),
  fullscreenBtn: document.getElementById('fullscreenBtn')
};

let signaling = null;
let viewer = null;
let iceServers = [{ urls: ['stun:stun.cloudflare.com:3478'] }];
let activePin = '';
let hudHideTimer = null;
let fillMode = false;

// Pinch zoom / pan state
let zoom = 1;
let panX = 0;
let panY = 0;
const activePointers = new Map();
let lastPinchDistance = 0;
let lastTapTime = 0;

function appendLog(line) {
  const ts = new Date().toLocaleTimeString('en-US', { hour12: false });
  el.iceLog.textContent += `[${ts}] ${line}\n`;
  el.iceLog.scrollTop = el.iceLog.scrollHeight;
}

function setEntryStatus(text, kind = '') {
  el.entryStatus.className = `status-banner mono ${kind}`.trim();
  const dotClass = kind === 'live' ? 'live' : kind === 'error' ? 'error' : kind === 'pending' ? 'pending' : '';
  el.entryStatus.innerHTML = `<span class="dot ${dotClass}"></span><span></span>`;
  el.entryStatus.lastElementChild.textContent = text;
}

function getPin() {
  return el.pinInputs.map((i) => i.value.trim()).join('');
}

function setPin(pin) {
  const clean = (pin || '').replace(/\D/g, '').slice(0, 6);
  el.pinInputs.forEach((input, idx) => {
    input.value = clean[idx] || '';
  });
}

function setupPinInputs() {
  el.pinInputs.forEach((input, idx) => {
    input.addEventListener('input', () => {
      const cleaned = input.value.replace(/\D/g, '');
      if (cleaned.length > 1) {
        setPin(cleaned);
        el.pinInputs[Math.min(cleaned.length, 5)].focus();
        return;
      }
      input.value = cleaned;
      if (cleaned && idx < 5) {
        el.pinInputs[idx + 1].focus();
      }
    });

    input.addEventListener('keydown', (e) => {
      if (e.key === 'Backspace' && !input.value && idx > 0) {
        el.pinInputs[idx - 1].focus();
      }
    });

    input.addEventListener('paste', (e) => {
      const text = (e.clipboardData || window.clipboardData).getData('text');
      const digits = text.replace(/\D/g, '').slice(0, 6);
      if (digits.length > 0) {
        e.preventDefault();
        setPin(digits);
        el.pinInputs[Math.min(digits.length - 1, 5)].focus();
      }
    });
  });

  const params = new URLSearchParams(window.location.search);
  const roomParam = params.get('room');
  if (roomParam) {
    setPin(roomParam);
    appendLog(`PIN pre-filled from QR link: ${getPin()}`);
  } else {
    el.pinInputs[0]?.focus();
  }
}

async function fetchIceConfig(pin = '') {
  try {
    const query = /^\d{6}$/.test(pin) ? `?room=${encodeURIComponent(pin)}` : '';
    const iceRes = await fetch(`/api/ice-config${query}`, { cache: 'no-store' });
    if (iceRes.ok) {
      const cfg = await iceRes.json();
      if (Array.isArray(cfg.iceServers) && cfg.iceServers.length > 0) {
        iceServers = cfg.iceServers;
      }
      const hasTurn = Boolean(cfg.hasTurnConfigured);
      el.iceModeBadge.textContent = hasTurn ? 'STUN + TURN' : 'STUN';
      appendLog(`ICE config loaded (${hasTurn ? 'STUN + TURN' : 'STUN only'}).`);
    }
  } catch (err) {
    appendLog(`ICE config fetch failed: ${err.message}`);
  }
}

async function fetchIceAndHealth() {
  try {
    const initialPin = getPin();
    const [, healthRes] = await Promise.all([
      fetchIceConfig(initialPin),
      fetch('/health', { cache: 'no-store' })
    ]);

    if (healthRes.ok) {
      el.serverDot.className = 'dot live';
      el.serverStateLabel.textContent = 'ONLINE';
    }
  } catch (err) {
    el.serverDot.className = 'dot error';
    el.serverStateLabel.textContent = 'OFFLINE';
    appendLog(`Server health check failed: ${err.message}`);
  }
}

function showStreamView(pin) {
  el.entryView.classList.add('hidden');
  el.streamView.classList.remove('hidden');
  el.hudRoomLabel.textContent = pin;
  el.waitingOverlay.classList.remove('hidden');
  el.waitingText.textContent = 'NEGOTIATING MEDIA...';
  revealHud();
}

function showEntryView(statusMessage = 'READY', kind = '') {
  clearTimeout(hudHideTimer);
  el.streamView.classList.add('hidden');
  el.entryView.classList.remove('hidden');
  el.connectBtn.disabled = false;
  setEntryStatus(statusMessage, kind);
  resetZoom();
}

function revealHud() {
  el.hudTop.classList.remove('auto-hidden');
  el.hudBottom.classList.remove('auto-hidden');
  clearTimeout(hudHideTimer);
  hudHideTimer = setTimeout(() => {
    if (!el.streamView.classList.contains('hidden')) {
      el.hudTop.classList.add('auto-hidden');
      el.hudBottom.classList.add('auto-hidden');
    }
  }, 3000);
}

function applyTransform() {
  el.remoteVideo.style.transform = `translate3d(${panX}px, ${panY}px, 0) scale(${zoom})`;
  el.zoomLabel.textContent = `${zoom.toFixed(1)}x`;
}

function setAudioMuted(isMuted) {
  el.remoteVideo.muted = isMuted;
  el.muteLabel.textContent = isMuted ? 'Muted' : 'Audio';
  el.muteWave.style.opacity = isMuted ? '0.25' : '1';
  if (!isMuted) {
    el.audioUnmuteBanner?.classList.add('hidden');
  }
  el.remoteVideo.play().catch(() => {});
  revealHud();
}

function resetZoom() {
  zoom = 1;
  panX = 0;
  panY = 0;
  applyTransform();
}

async function disconnectSession(message = 'DISCONNECTED', kind = '') {
  if (viewer) {
    viewer.close();
    viewer = null;
  }
  if (signaling) {
    await signaling.leaveRoom(activePin);
    await signaling.disconnect();
    signaling = null;
  }
  activePin = '';
  showEntryView(message, kind);
}

async function connectToRoom(e) {
  e.preventDefault();
  const pin = getPin();
  if (!/^\d{6}$/.test(pin)) {
    setEntryStatus('ENTER 6-DIGIT PIN', 'error');
    return;
  }

  el.connectBtn.disabled = true;
  setEntryStatus('CONNECTING...', 'pending');

  try {
    activePin = pin;
    await fetchIceConfig(activePin);

    signaling = new SignalingClient(
      '/hub/signal',
      {
        onApproved: () => {
          showStreamView(activePin);
        },
        onRejected: (reason) => {
          disconnectSession(reason.toUpperCase(), 'error');
        },
        onKicked: (reason) => {
          disconnectSession(reason.toUpperCase(), 'error');
        },
        onHostDisconnected: (reason) => {
          disconnectSession(reason.toUpperCase(), 'error');
        },
        onOffer: async (fromConnId, payload) => {
          if (viewer) {
            await viewer.handleOffer(activePin, fromConnId, payload);
          }
        },
        onIceCandidate: async (_fromConnId, payload) => {
          if (viewer) {
            await viewer.handleIceCandidate(payload);
          }
        },
        onTelemetry: (snapshot) => {
          if (snapshot.width && snapshot.height) {
            el.teleRes.textContent = `${snapshot.width}x${snapshot.height}`;
          }
        },
        onPinRotated: (newPin) => {
          activePin = newPin;
          el.hudRoomLabel.textContent = newPin;
          setPin(newPin);
        },
        onRemotePermissionChanged: (allowed) => {
          if (el.remotePermBadge) {
            el.remotePermBadge.textContent = allowed ? 'ACTIVE' : 'HOST LOCKED';
            el.remotePermBadge.className = `mono ${allowed ? 'remote-perm-on' : 'remote-perm-off'}`;
          }
        },
        onConnectionState: (state) => {
          if (state === 'connected') {
            el.serverDot.className = 'dot live';
            el.serverStateLabel.textContent = 'ONLINE';
          } else if (state === 'reconnecting') {
            el.serverDot.className = 'dot pending';
            el.serverStateLabel.textContent = 'RECONNECT';
          } else {
            el.serverDot.className = 'dot error';
            el.serverStateLabel.textContent = 'OFFLINE';
          }
        }
      },
      appendLog
    );

    viewer = new WebRtcViewer(
      el.remoteVideo,
      signaling,
      iceServers,
      appendLog,
      (stats) => {
        if (stats.width && stats.height) {
          el.teleRes.textContent = `${stats.width}x${stats.height}`;
        }
        el.teleFps.textContent = `${stats.fps}fps`;
        el.teleRtt.textContent = `${stats.rttMs}ms`;
        el.telePath.textContent = stats.path;
      },
      (state) => {
        if (state === 'streaming' || state === 'connected' || state === 'completed') {
          if (el.tapToPlayBtn.classList.contains('hidden')) {
            el.waitingOverlay.classList.add('hidden');
          }
        } else if (state === 'failed') {
          el.waitingOverlay.classList.remove('hidden');
          el.waitingText.textContent = 'ICE FAILED — CHECK TURN / NETWORK';
        }
      },
      (blocked) => {
        if (blocked) {
          el.waitingOverlay.classList.remove('hidden');
          el.waitingText.textContent = 'AUTOPLAY PAUSED BY BROWSER';
          el.tapToPlayBtn.classList.remove('hidden');
        } else {
          el.tapToPlayBtn.classList.add('hidden');
          el.waitingOverlay.classList.add('hidden');
        }
      },
      () => {
        if (el.remoteVideo.muted) {
          el.audioUnmuteBanner?.classList.remove('hidden');
        }
      }
    );

    await signaling.connect();
    const res = await signaling.joinRoom(pin);

    if (!res?.success) {
      await disconnectSession((res?.error || 'CONNECTION FAILED').toUpperCase(), 'error');
      return;
    }

    if (res.pendingApproval) {
      setEntryStatus('WAITING FOR HOST APPROVAL...', 'pending');
    } else {
      showStreamView(pin);
    }
  } catch (err) {
    appendLog(`Connect error: ${err.message}`);
    await disconnectSession(err.message.toUpperCase(), 'error');
  }
}

function setupControls() {
  el.connectForm.addEventListener('submit', connectToRoom);

  el.logToggle.addEventListener('click', () => {
    const isHidden = el.iceLog.classList.toggle('hidden');
    el.logChevron.textContent = isHidden ? '+' : '−';
  });

  el.disconnectBtn.addEventListener('click', () => disconnectSession('DISCONNECTED'));

  el.tapToPlayBtn.addEventListener('click', (e) => {
    e.stopPropagation();
    // Inside user tap gesture: try unmuted play first, fall back to muted play if Safari blocks unmuted
    el.remoteVideo.muted = false;
    const p = el.remoteVideo.play();
    if (p && typeof p.then === 'function') {
      p.then(() => {
        setAudioMuted(false);
        el.tapToPlayBtn.classList.add('hidden');
        el.waitingOverlay.classList.add('hidden');
      }).catch(() => {
        el.remoteVideo.muted = true;
        el.remoteVideo.play().catch(() => {});
        setAudioMuted(true);
        el.tapToPlayBtn.classList.add('hidden');
        el.waitingOverlay.classList.add('hidden');
        el.audioUnmuteBanner?.classList.remove('hidden');
      });
    } else {
      el.tapToPlayBtn.classList.add('hidden');
      el.waitingOverlay.classList.add('hidden');
    }
    revealHud();
  });

  el.fitToggleBtn.addEventListener('click', () => {
    fillMode = !fillMode;
    el.remoteVideo.classList.toggle('fill-mode', fillMode);
    el.fitToggleLabel.textContent = fillMode ? 'Fill' : 'Fit';
    revealHud();
  });

  el.zoomResetBtn.addEventListener('click', () => {
    resetZoom();
    revealHud();
  });

  el.muteBtn.addEventListener('click', () => {
    setAudioMuted(!el.remoteVideo.muted);
  });

  el.audioUnmuteBanner?.addEventListener('click', () => {
    setAudioMuted(false);
  });

  // ---- Couch Remote dual-transport wiring (DataChannel first, SignalR fallback) ----
  const sendRemote = (cmd) => {
    const payload = { roomPin: activePin, viewerId: '', ...cmd };
    if (viewer?.sendRemoteOverDataChannel(payload)) return;
    signaling?.sendRemoteCommand(payload).catch(() => {});
  };

  el.remoteToggleBtn?.addEventListener('click', () => {
    el.remoteDrawer?.classList.toggle('hidden');
    revealHud();
  });
  el.remoteCloseBtn?.addEventListener('click', () => el.remoteDrawer?.classList.add('hidden'));

  document.querySelectorAll('[data-media]').forEach((b) =>
    b.addEventListener('click', () => sendRemote({ kind: 'media', action: b.dataset.media })));
  document.querySelectorAll('[data-key]').forEach((b) =>
    b.addEventListener('click', () => sendRemote({ kind: 'key', action: b.dataset.key })));
  document.querySelectorAll('[data-hotkey]').forEach((b) =>
    b.addEventListener('click', () => sendRemote({ kind: 'hotkey', action: b.dataset.hotkey })));
  document.querySelectorAll('[data-host]').forEach((b) =>
    b.addEventListener('click', () => sendRemote({ kind: 'host_action', action: b.dataset.host })));

  el.remoteSendTextBtn?.addEventListener('click', () => {
    const t = el.remoteTextInput?.value || '';
    if (t) sendRemote({ kind: 'text', text: t });
  });
  el.remoteOpenUrlBtn?.addEventListener('click', () => {
    const t = el.remoteTextInput?.value || '';
    if (t) sendRemote({ kind: 'open_url', text: t });
  });
  el.remoteClipBtn?.addEventListener('click', () => {
    const t = el.remoteTextInput?.value || '';
    if (t) sendRemote({ kind: 'clipboard', text: t });
  });

  // Precision Trackpad
  if (el.trackpad) {
    const tpPts = new Map();
    let moved = false;
    let maxTouches = 0;
    el.trackpad.addEventListener('pointerdown', (e) => {
      e.stopPropagation();
      el.trackpad.setPointerCapture?.(e.pointerId);
      tpPts.set(e.pointerId, { x: e.clientX, y: e.clientY });
      maxTouches = Math.max(maxTouches, tpPts.size);
      moved = false;
    });
    el.trackpad.addEventListener('pointermove', (e) => {
      if (!tpPts.has(e.pointerId)) return;
      e.stopPropagation();
      const prev = tpPts.get(e.pointerId);
      const dx = e.clientX - prev.x;
      const dy = e.clientY - prev.y;
      tpPts.set(e.pointerId, { x: e.clientX, y: e.clientY });
      if (Math.hypot(dx, dy) > 1.5) moved = true;
      const sens = parseFloat(el.trackpadSens?.value || '1.5');
      if (tpPts.size === 1) {
        sendRemote({ kind: 'mouse_move', dx: dx * sens, dy: dy * sens });
      } else if (tpPts.size === 2) {
        sendRemote({ kind: 'scroll', dy: -dy * 0.12 });
      }
    });
    const tpEnd = (e) => {
      if (!tpPts.has(e.pointerId)) return;
      e.stopPropagation();
      tpPts.delete(e.pointerId);
      if (tpPts.size === 0) {
        if (!moved) {
          sendRemote({ kind: 'mouse_click', action: maxTouches >= 2 ? 'right' : 'left' });
        }
        maxTouches = 0;
      }
    };
    el.trackpad.addEventListener('pointerup', tpEnd);
    el.trackpad.addEventListener('pointercancel', tpEnd);
  }

  el.fullscreenBtn.addEventListener('click', async () => {
    try {
      if (!document.fullscreenElement) {
        await el.streamView.requestFullscreen?.();
      } else {
        await document.exitFullscreen?.();
      }
    } catch {
      // iOS Safari may restrict element fullscreen
    }
    revealHud();
  });

  // Tap to reveal HUD, double-tap to reset zoom, pinch-zoom & pan
  el.videoStage.addEventListener('pointerdown', (e) => {
    activePointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
    const now = Date.now();
    if (activePointers.size === 1 && now - lastTapTime < 280) {
      resetZoom();
    }
    lastTapTime = now;
    revealHud();
  });

  el.videoStage.addEventListener('pointermove', (e) => {
    if (!activePointers.has(e.pointerId)) return;
    const prev = activePointers.get(e.pointerId);
    activePointers.set(e.pointerId, { x: e.clientX, y: e.clientY });

    if (activePointers.size === 1 && zoom > 1.01) {
      panX += e.clientX - prev.x;
      panY += e.clientY - prev.y;
      applyTransform();
    } else if (activePointers.size === 2) {
      const pts = Array.from(activePointers.values());
      const dist = Math.hypot(pts[0].x - pts[1].x, pts[0].y - pts[1].y);
      if (lastPinchDistance > 0) {
        const delta = dist / lastPinchDistance;
        zoom = Math.max(1, Math.min(4, zoom * delta));
        if (zoom === 1) { panX = 0; panY = 0; }
        applyTransform();
      }
      lastPinchDistance = dist;
    }
  });

  const endPointer = (e) => {
    activePointers.delete(e.pointerId);
    if (activePointers.size < 2) {
      lastPinchDistance = 0;
    }
  };
  el.videoStage.addEventListener('pointerup', endPointer);
  el.videoStage.addEventListener('pointercancel', endPointer);
}

if ('serviceWorker' in navigator) {
  navigator.serviceWorker.register('/sw.js').catch(() => {});
}

setupPinInputs();
setupControls();
fetchIceAndHealth();
