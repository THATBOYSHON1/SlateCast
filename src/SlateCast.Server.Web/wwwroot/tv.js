/*
 * SlateCast TV / PS4 WebKit Viewer
 * Strictly conservative ES5 classic script syntax (NO ?., NO ??, NO external CDN dependencies).
 */
(function () {
  var pairScreen = document.getElementById('pairScreen');
  var playerScreen = document.getElementById('playerScreen');
  var pairCodeEl = document.getElementById('pairCode');
  var pairStatusEl = document.getElementById('pairStatus');
  var btnRetryHls = document.getElementById('btnRetryHls');
  var btnNewCode = document.getElementById('btnNewCode');
  var tvVideo = document.getElementById('tvVideo');
  var tvHud = document.getElementById('tvHud');
  var tvModeLabel = document.getElementById('tvModeLabel');
  var btnUnmute = document.getElementById('btnUnmute');
  var btnBackPair = document.getElementById('btnBackPair');

  var currentCode = '';
  var pollTimer = null;
  var hudTimer = null;
  var activeMode = 'IDLE';

  function generateCode() {
    var chars = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789';
    var out = '';
    var i;
    for (i = 0; i < 4; i++) {
      out += chars.charAt(Math.floor(Math.random() * chars.length));
    }
    return out;
  }

  function showHud() {
    tvHud.className = 'tv-hud';
    if (hudTimer) {
      clearTimeout(hudTimer);
    }
    hudTimer = setTimeout(function () {
      tvHud.className = 'tv-hud hud-hidden';
    }, 3500);
  }

  function setPairingCode(code) {
    currentCode = code;
    pairCodeEl.textContent = code;
    pairStatusEl.textContent = 'Enter code ' + code + ' in SlateCast -> TV/LAN on your PC';
  }

  function stopPolling() {
    if (pollTimer) {
      clearInterval(pollTimer);
      pollTimer = null;
    }
  }

  function startHlsPlayback(hlsUrl) {
    stopPolling();
    activeMode = 'HLS';
    pairScreen.className = 'pair-screen hidden';
    playerScreen.className = 'player-screen';
    tvModeLabel.textContent = 'HLS LAN · ' + currentCode;

    tvVideo.muted = true;
    tvVideo.setAttribute('playsinline', 'playsinline');
    tvVideo.setAttribute('webkit-playsinline', 'webkit-playsinline');

    var srcUrl = hlsUrl || '/hls/stream.m3u8';
    var canNative = tvVideo.canPlayType && (
      tvVideo.canPlayType('application/vnd.apple.mpegurl') !== '' ||
      tvVideo.canPlayType('application/x-mpegURL') !== ''
    );

    if (canNative) {
      tvVideo.src = srcUrl;
      var playPromise = tvVideo.play ? tvVideo.play() : null;
      if (playPromise && playPromise.catch) {
        playPromise.catch(function () {});
      }
    } else {
      // Fallback: try direct assignment (some Smart TV WebKit engines accept m3u8 directly)
      tvVideo.src = srcUrl;
      if (tvVideo.play) {
        try { tvVideo.play(); } catch (e) {}
      }
    }

    showHud();
  }

  function pollPairingStatus() {
    var xhr = new XMLHttpRequest();
    xhr.open('GET', '/api/tv/status?code=' + encodeURIComponent(currentCode), true);
    xhr.onreadystatechange = function () {
      if (xhr.readyState !== 4) return;
      if (xhr.status === 200) {
        try {
          var data = JSON.parse(xhr.responseText);
          if (data && data.paired) {
            if (data.hlsReady && data.hlsUrl) {
              startHlsPlayback(data.hlsUrl);
            } else {
              pairStatusEl.textContent = 'Paired! Waiting for HLS segments from PC...';
            }
          }
        } catch (e) {
          // ignore parse errors
        }
      }
    };
    try { xhr.send(); } catch (e) {}
  }

  function startPairingLoop() {
    stopPolling();
    pollTimer = setInterval(pollPairingStatus, 1500);
    pollPairingStatus();
  }

  function returnToPairing() {
    if (tvVideo.pause) {
      try { tvVideo.pause(); } catch (e) {}
    }
    tvVideo.src = '';
    playerScreen.className = 'player-screen hidden';
    pairScreen.className = 'pair-screen';
    startPairingLoop();
  }

  btnRetryHls.onclick = function () {
    startHlsPlayback('/hls/stream.m3u8');
  };

  btnNewCode.onclick = function () {
    setPairingCode(generateCode());
  };

  btnUnmute.onclick = function () {
    tvVideo.muted = !tvVideo.muted;
    btnUnmute.textContent = tvVideo.muted ? 'Unmute' : 'Mute';
    if (tvVideo.play) {
      try { tvVideo.play(); } catch (e) {}
    }
    showHud();
  };

  btnBackPair.onclick = function () {
    returnToPairing();
  };

  playerScreen.onclick = function () {
    showHud();
  };

  document.onkeydown = function () {
    if (playerScreen.className.indexOf('hidden') === -1) {
      showHud();
    }
  };

  setPairingCode(generateCode());
  startPairingLoop();
})();
