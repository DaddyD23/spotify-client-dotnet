// The player bar. Spotify's Web Playback SDK turns this tab into a Spotify
// device (it has to run in the browser); every command (play, seek, volume...)
// goes to our ASP.NET Core API, which calls Spotify on the server.
(() => {
  'use strict';

  const PLAYER_NAME = 'Spotify Client (Web)';
  const $ = (id) => document.getElementById(id);
  const sc = () => window.sc;

  let player = null;
  let deviceId = null;
  let state = null;     // last /api/player/state response
  let stateAt = 0;      // when it was fetched, so the progress bar can move smoothly
  let dragging = null;  // seek position while the user drags the slider
  let refreshTimer = null;
  let volumeTimer = null;
  let tracking = null;  // the song being listened to, for the Stats page
  let focusSearchAfterNav = false;

  const fmt = (ms) => {
    const s = Math.max(0, Math.floor(ms / 1000));
    return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`;
  };

  /** Spotify's device list can report a different ID than the SDK gave us, so also match by name. */
  const isThisBrowser = (d) => !!d && !!deviceId && (d.id === deviceId || d.name === PLAYER_NAME);

  const livePosition = () => {
    if (!state) return 0;
    const pos = state.progressMs + (state.isPlaying ? Date.now() - stateAt : 0);
    return Math.min(pos, state.track.durationMs);
  };

  // ---------------------------------------------------------------- SDK

  function loadSdk() {
    return new Promise((resolve, reject) => {
      if (window.Spotify) return resolve();
      window.onSpotifyWebPlaybackSDKReady = resolve;
      const script = document.createElement('script');
      script.src = 'https://sdk.scdn.co/spotify-player.js';
      script.async = true;
      script.onerror = () => reject(new Error('Could not load the Spotify player.'));
      document.head.appendChild(script);
    });
  }

  async function startPlayer() {
    try {
      await loadSdk();
    } catch (e) {
      sc().toast(e.message, 'error');
      return;
    }

    player = new window.Spotify.Player({
      name: PLAYER_NAME,
      // Asked for at start-up and whenever the token expires. The server hands
      // out a short-lived access token; the refresh token never comes here.
      getOAuthToken: (cb) => {
        sc().get('/api/player/token').then((t) => t?.accessToken && cb(t.accessToken)).catch(() => {});
      },
      volume: 0.7,
    });

    player.addListener('ready', async ({ device_id }) => {
      deviceId = device_id;
      setReady(true);
      try {
        await sc().post('/api/player/device-ready', { deviceId });
      } catch {
        /* not critical: the user can still pick this device */
      }
      refreshSoon(800);
    });
    player.addListener('not_ready', () => {
      deviceId = null;
      setReady(false);
    });
    player.addListener('player_state_changed', () => refreshSoon(300));
    player.addListener('initialization_error', ({ message }) => sc().toast(`This browser can't play Spotify audio: ${message}`, 'error'));
    player.addListener('authentication_error', () => sc().toast('The in-browser player could not sign in. Try logging out and back in.', 'error'));
    player.addListener('account_error', () => sc().toast('The in-browser player needs Spotify Premium.', 'error'));
    player.addListener('playback_error', ({ message }) => sc().toast(`Playback error: ${message}`, 'error'));
    player.addListener('autoplay_failed', () => sc().toast('Your browser blocked autoplay. Press play to start.', 'error'));
    player.connect();
  }

  function setReady(ready) {
    const pill = $('pb-ready');
    pill.textContent = ready ? '● Browser player ready' : '○ Browser player loading';
    pill.classList.toggle('is-on', ready);
    render();
  }

  // ---------------------------------------------------------------- State

  async function refresh() {
    try {
      const res = await fetch('/api/player/state', {
        headers: { 'Accept': 'application/json', 'X-Requested-With': 'fetch' },
        cache: 'no-store',
      });
      if (res.status === 401) {
        window.location.href = '/account/login';
        return;
      }
      if (res.status === 204) state = null;
      else if (res.ok) state = await res.json();
      stateAt = Date.now();
      trackListening(state);
      render();
    } catch {
      /* offline for a moment; the next poll retries */
    }
  }

  function refreshSoon(ms = 400) {
    clearTimeout(refreshTimer);
    refreshTimer = setTimeout(refresh, ms);
  }

  // Poll every 5 s while visible, every 15 s in a background tab (music often plays there).
  function schedulePoll() {
    setTimeout(async () => {
      await refresh();
      schedulePoll();
    }, document.visibilityState === 'visible' ? 5000 : 15000);
  }

  // ---------------------------------------------------------------- Rendering

  function setPct(input, value) {
    const max = Number(input.max) || 1;
    input.style.setProperty('--pct', `${(100 * Number(value)) / max}%`);
  }

  function render() {
    const has = !!state;
    const empty = $('pb-empty');
    empty.classList.toggle('hidden', has);
    empty.textContent = deviceId
      ? 'Ready to play in this browser. Pick a song to start.'
      : 'Loading the in-browser player… then pick a song to start.';
    for (const id of ['pb-now', 'pb-controls', 'pb-right']) {
      $(id).classList.toggle('hidden', !has);
      $(id).classList.toggle('flex', has);
    }

    document.querySelectorAll('[data-track-id].is-playing').forEach((el) => el.classList.remove('is-playing'));
    if (!has) return;

    const t = state.track;
    document.querySelectorAll(`[data-track-id="${CSS.escape(t.id)}"]`).forEach((el) => el.classList.add('is-playing'));

    const img = $('pb-art-img');
    if (img.dataset.src !== (t.image ?? '')) {
      img.src = t.image || 'data:,';
      img.dataset.src = t.image ?? '';
    }
    $('pb-title').textContent = t.name;
    $('pb-artist').textContent = t.artists;

    const play = $('pb-play');
    play.querySelector('.icon-play').classList.toggle('hidden', state.isPlaying);
    play.querySelector('.icon-pause').classList.toggle('hidden', !state.isPlaying);

    const shuffle = $('pb-shuffle');
    shuffle.classList.toggle('is-on', state.shuffle);
    shuffle.setAttribute('aria-pressed', String(state.shuffle));

    const repeat = $('pb-repeat');
    repeat.classList.toggle('is-on', state.repeat !== 'off');
    repeat.title = { off: 'Repeat off', context: 'Repeat all', track: 'Repeat one' }[state.repeat] ?? 'Repeat';
    $('pb-repeat-one').classList.toggle('hidden', state.repeat !== 'track');

    $('pb-device-name').textContent = state.device
      ? (isThisBrowser(state.device) ? 'This browser' : state.device.name)
      : '';

    const volume = $('pb-volume');
    if (state.device?.volume != null && document.activeElement !== volume) volume.value = String(state.device.volume);
    volume.disabled = state.device?.supportsVolume === false;
    setPct(volume, volume.value);

    renderProgress();
  }

  function renderProgress() {
    if (!state) return;
    const seek = $('pb-seek');
    const duration = state.track.durationMs;
    const position = dragging ?? livePosition();
    seek.max = String(duration);
    if (dragging === null) seek.value = String(position);
    setPct(seek, position);
    $('pb-time').textContent = fmt(position);
    $('pb-duration').textContent = fmt(duration);
  }

  // ---------------------------------------------------------------- Commands

  /** Send a player command to our API. `optimistic` updates the UI before Spotify confirms. */
  function command(path, body, optimistic) {
    // Browsers only allow audio to start from a click or key press, so "unlock"
    // the in-browser player while we're still inside that event.
    try {
      player?.activateElement?.()?.catch?.(() => {});
    } catch {
      /* older SDK */
    }
    if (optimistic && state) {
      optimistic();
      render();
    }
    sc().post(path, body)
      .catch((e) => {
        if (e.message !== 'Signed out') sc().toast(e.message, 'error');
      })
      .finally(() => refreshSoon(500));
  }

  function seekTo(ms) {
    if (!state) return;
    const target = Math.max(0, Math.min(ms, state.track.durationMs - 1000));
    command('/api/player/seek', { positionMs: Math.round(target) }, () => {
      state.progressMs = target;
      stateAt = Date.now();
    });
  }

  function togglePlay() {
    if (!state) return;
    const wasPlaying = state.isPlaying;
    command(wasPlaying ? '/api/player/pause' : '/api/player/resume', undefined, () => {
      state.progressMs = livePosition();
      stateAt = Date.now();
      state.isPlaying = !wasPlaying;
    });
  }

  // ---------------------------------------------------------------- Listening history

  function trackListening(s) {
    const now = Date.now();
    if (tracking) {
      if (tracking.playing) tracking.listenedMs += now - tracking.lastTick;
      tracking.lastTick = now;
    }

    const id = s?.track?.id ?? null;
    const restartedSameSong = tracking && id === tracking.trackId &&
      tracking.listenedMs >= tracking.durationMs - 2000 && (s?.progressMs ?? 0) < 5000;

    if (tracking && (tracking.trackId !== id || restartedSameSong)) {
      report(tracking);
      tracking = null;
    }
    if (!tracking && s?.track) {
      tracking = {
        trackId: s.track.id,
        artistId: s.track.artistId ?? null,
        durationMs: s.track.durationMs,
        listenedMs: 0,
        lastTick: now,
        playing: s.isPlaying,
      };
    }
    if (tracking) tracking.playing = !!s?.isPlaying;
  }

  function report(t) {
    if (t.listenedMs < 5000) return; // a tap, not a listen
    fetch('/api/plays', {
      method: 'POST',
      keepalive: true, // still delivered if the tab is closing
      headers: {
        'Content-Type': 'application/json',
        'X-Requested-With': 'fetch',
        'X-CSRF-TOKEN': sc().csrfToken(),
      },
      body: JSON.stringify({
        trackId: t.trackId,
        artistId: t.artistId,
        durationMs: t.durationMs,
        listenedMs: Math.round(t.listenedMs),
      }),
    }).catch(() => {});
  }

  // ---------------------------------------------------------------- Wiring

  /** The songs after the clicked one in the same list, then the ones before it. */
  function upcomingAfter(btn) {
    const list = btn.closest('[data-song-list]');
    if (!list) return [];
    const uris = [...list.querySelectorAll('[data-play]')].map((b) => b.dataset.play);
    const i = uris.indexOf(btn.dataset.play);
    return i < 0 ? uris : [...uris.slice(i + 1), ...uris.slice(0, i)];
  }

  function heading(text) {
    const el = document.createElement('div');
    el.className = 'menu-heading';
    el.textContent = text;
    return el;
  }

  async function openDevices(event) {
    event.stopPropagation();
    const menu = $('pb-devices-menu');
    if (!menu.classList.contains('hidden')) {
      menu.classList.add('hidden');
      return;
    }
    menu.replaceChildren(heading('Play on'), heading('Loading…'));
    menu.classList.remove('hidden');
    try {
      const devices = await sc().get('/api/player/devices');
      menu.replaceChildren(heading('Play on'), ...devices.map((d) => {
        const b = document.createElement('button');
        b.type = 'button';
        b.className = 'menu-item' + (d.active ? ' text-accent' : '');
        b.textContent = `${d.active ? '● ' : ''}${isThisBrowser(d) ? 'This browser' : d.name} · ${d.type}`;
        b.disabled = !d.id;
        b.addEventListener('click', () => {
          menu.classList.add('hidden');
          if (d.id && !d.active) command('/api/player/transfer', { deviceId: d.id });
        });
        return b;
      }));
    } catch (e) {
      menu.classList.add('hidden');
      if (e.message !== 'Signed out') sc().toast(e.message, 'error');
    }
  }

  function showArt() {
    if (!state) return;
    const t = state.track;
    $('art-overlay-img').src = t.imageLarge || t.image || 'data:,';
    $('art-overlay-img').alt = `Album art for ${t.album ?? t.name}`;
    $('art-overlay-title').textContent = t.name;
    $('art-overlay-sub').textContent = [t.artists, t.album].filter(Boolean).join(' · ');
    const overlay = $('art-overlay');
    overlay.classList.remove('hidden');
    overlay.classList.add('flex');
  }

  function hideArt() {
    const overlay = $('art-overlay');
    overlay.classList.add('hidden');
    overlay.classList.remove('flex');
  }

  function onKey(e) {
    if (e.key === 'Escape') hideArt();
    const target = e.target instanceof Element ? e.target : null;
    if (target?.closest('input, textarea, select, [contenteditable="true"]')) return;
    if (e.ctrlKey || e.metaKey || e.altKey) return;

    if (e.code === 'Space') {
      if (target?.closest('button, a, summary')) return; // Space already "clicks" those
      e.preventDefault();
      togglePlay();
    } else if (e.key === 'ArrowRight') {
      e.preventDefault();
      if (e.shiftKey) command('/api/player/next');
      else seekTo(livePosition() + 10_000);
    } else if (e.key === 'ArrowLeft') {
      e.preventDefault();
      if (e.shiftKey) command('/api/player/previous');
      else seekTo(livePosition() - 10_000);
    } else if (e.key === '/') {
      e.preventDefault();
      const input = $('search-input');
      if (input) input.focus();
      else {
        focusSearchAfterNav = true;
        sc().navigate('/search');
      }
    }
  }

  function init() {
    if (!$('pb')) return; // not an app page (e.g. login)

    // Any "play" button anywhere on any page.
    document.addEventListener('click', (e) => {
      const btn = e.target.closest('[data-play]');
      if (!btn) return;
      command('/api/player/play', {
        uri: btn.dataset.play,
        contextUri: btn.dataset.context || null,
        deviceId,
        upcoming: btn.dataset.context ? null : upcomingAfter(btn),
        shuffle: !!state?.shuffle,
      });
    });

    $('pb-play').addEventListener('click', togglePlay);
    $('pb-next').addEventListener('click', () => command('/api/player/next'));
    $('pb-prev').addEventListener('click', () => command('/api/player/previous'));
    $('pb-back10').addEventListener('click', () => seekTo(livePosition() - 10_000));
    $('pb-fwd30').addEventListener('click', () => seekTo(livePosition() + 30_000));
    $('pb-shuffle').addEventListener('click', () => {
      if (!state) return;
      const on = !state.shuffle;
      command('/api/player/shuffle', { on }, () => { state.shuffle = on; });
    });
    $('pb-repeat').addEventListener('click', () => {
      if (!state) return;
      const mode = { off: 'context', context: 'track', track: 'off' }[state.repeat] ?? 'off';
      command('/api/player/repeat', { mode }, () => { state.repeat = mode; });
    });

    const seek = $('pb-seek');
    seek.addEventListener('input', () => {
      dragging = Number(seek.value);
      renderProgress();
    });
    seek.addEventListener('change', () => {
      if (dragging === null) return;
      const target = dragging;
      dragging = null;
      seekTo(target);
    });

    const volume = $('pb-volume');
    volume.addEventListener('input', () => {
      const v = Number(volume.value);
      setPct(volume, v);
      // On this browser, change volume locally (instant, no request).
      if (player && state && isThisBrowser(state.device)) {
        player.setVolume(v / 100);
        return;
      }
      // Other devices: send once the slider stops moving.
      clearTimeout(volumeTimer);
      volumeTimer = setTimeout(() => {
        sc().post('/api/player/volume', { percent: v }).catch((e) => sc().toast(e.message, 'error'));
      }, 300);
    });

    $('pb-devices-btn').addEventListener('click', openDevices);
    document.addEventListener('click', (e) => {
      if (!e.target.closest('#pb-devices-menu')) $('pb-devices-menu').classList.add('hidden');
    });

    $('pb-art').addEventListener('click', showArt);
    $('art-overlay').addEventListener('click', hideArt);
    document.addEventListener('keydown', onKey);

    // After a soft navigation: highlight the playing song in the new page.
    window.addEventListener('sc:page', () => {
      render();
      if (focusSearchAfterNav) {
        focusSearchAfterNav = false;
        $('search-input')?.focus();
      }
    });

    window.addEventListener('pagehide', () => {
      if (!tracking) return;
      trackListening(state); // count the time up to now
      report(tracking);
      tracking = null;
    });

    setInterval(renderProgress, 500);
    refresh();
    schedulePoll();
    startPlayer();
  }

  document.addEventListener('DOMContentLoaded', init);
})();
