/**
 * DOOM Island — Content Media Detector & Controller
 * Prioritizes standard Web Media Session API (navigator.mediaSession) with
 * HTMLMediaElement (<audio>/<video>) fallback. Never bypasses DRM or auth.
 */
(() => {
  if (window.__doomIslandMediaBridgeInjected) return;
  window.__doomIslandMediaBridgeInjected = true;

  let lastSnapshotHash = '';
  let lastState = 'none';
  let lastPositionTick = 0;
  let lastSentPosition = 0;
  let lastSentPositionTime = 0;
  let lastSentRate = 1.0;
  let trackedElement = null;

  function recordPositionAnchor(snap, now) {
    lastPositionTick = now;
    lastSentPosition = Number.isFinite(snap.positionSeconds) ? snap.positionSeconds : 0;
    lastSentPositionTime = now;
    lastSentRate = snap.playbackRate > 0 ? snap.playbackRate : 1.0;
  }

  function isIgnoredCanvasOrMutedElement(el) {
    if (!el) return true;
    const host = location.hostname.toLowerCase();
    // Spotify Web renders 6-8s muted looping Canvas <video> clips; never use them as the song timeline.
    if (host.includes('spotify.com') && el.tagName === 'VIDEO') {
      return true;
    }
    if (el.muted && (el.loop || (Number.isFinite(el.duration) && el.duration > 0 && el.duration < 20))) {
      return true;
    }
    return false;
  }

  function findPrimaryMediaElement() {
    const elements = Array.from(document.querySelectorAll('video, audio'))
      .filter((el) => !isIgnoredCanvasOrMutedElement(el));
    if (elements.length === 0) return null;

    // Prefer actively playing unmuted element with audio/duration, then largest/most recent
    const playingUnmuted = elements.find((el) => !el.paused && !el.ended && !el.muted && el.readyState >= 2);
    if (playingUnmuted) return playingUnmuted;

    const playing = elements.find((el) => !el.paused && !el.ended && el.readyState >= 2);
    if (playing) return playing;

    const withDuration = elements.find((el) => !el.muted && Number.isFinite(el.duration) && el.duration > 3);
    if (withDuration) return withDuration;

    return elements.find((el) => Number.isFinite(el.duration) && el.duration > 3) || elements[0];
  }

  function parseClockTime(raw) {
    if (!raw) return 0;
    const parts = raw.trim().split(':').map((p) => parseInt(p, 10));
    if (parts.some((n) => !Number.isFinite(n) || n < 0)) return 0;
    if (parts.length === 2) return parts[0] * 60 + parts[1];
    if (parts.length === 3) return parts[0] * 3600 + parts[1] * 60 + parts[2];
    return 0;
  }

  function readSpotifyDomState() {
    if (!location.hostname.toLowerCase().includes('spotify.com')) return null;

    const posText = document.querySelector('[data-testid="playback-position"]')?.textContent || '';
    const durText = document.querySelector('[data-testid="playback-duration"]')?.textContent || '';
    const positionSeconds = parseClockTime(posText);
    const durationSeconds = parseClockTime(durText);

    const playPauseBtn = document.querySelector('[data-testid="control-button-playpause"]');
    const aria = (playPauseBtn?.getAttribute('aria-label') || '').toLowerCase();
    let playbackState = 'none';
    if (aria.includes('pause')) playbackState = 'playing';
    else if (aria.includes('play')) playbackState = 'paused';

    const title = (
      document.querySelector('[data-testid="context-item-info-title"]')?.textContent || ''
    ).trim();
    const artist = (
      document.querySelector('[data-testid="context-item-info-subtitles"]')?.textContent || ''
    ).trim();
    const artworkUrl =
      document.querySelector('[data-testid="cover-art-image"]')?.getAttribute('src') || '';

    return {
      title,
      artist,
      artworkUrl,
      positionSeconds,
      durationSeconds,
      playbackState,
      hasPlayerUi: Boolean(playPauseBtn || title || durationSeconds > 0),
    };
  }

  function cleanTitle(rawTitle) {
    if (!rawTitle) return '';
    return rawTitle
      .replace(/\s*-\s*YouTube$/i, '')
      .replace(/\s*-\s*YouTube Music$/i, '')
      .replace(/^\(\d+\)\s*/, '')
      .trim();
  }

  function extractSiteFallbackMetadata() {
    const host = location.hostname.toLowerCase();
    let title = '';
    let artist = '';
    let album = '';
    let artworkUrl = '';

    // Generic OpenGraph / media meta tags
    const ogTitle = document.querySelector('meta[property="og:title"]')?.getAttribute('content');
    const ogImage = document.querySelector('meta[property="og:image"]')?.getAttribute('content');

    if (host.includes('youtube.com')) {
      const ytTitle =
        document.querySelector('ytd-watch-metadata h1 yt-formatted-string')?.textContent ||
        document.querySelector('ytmusic-player-bar .title')?.textContent ||
        ogTitle;
      const ytArtist =
        document.querySelector('ytmusic-player-bar .byline a')?.textContent ||
        document.querySelector('#owner #channel-name a')?.textContent ||
        '';
      title = (ytTitle || cleanTitle(document.title)).trim();
      artist = ytArtist.trim();
      artworkUrl = ogImage || '';
    } else {
      title = cleanTitle(ogTitle || document.title);
      artist = host.replace(/^www\./, '');
      artworkUrl = ogImage || '';
    }

    return { title, artist, album, artworkUrl };
  }

  function readSnapshot() {
    const el = findPrimaryMediaElement();
    if (el !== trackedElement) {
      attachElementListeners(el);
      trackedElement = el;
    }

    const ms = navigator.mediaSession;
    const msMeta = ms?.metadata;
    const spotifyDom = readSpotifyDomState();
    const fallback = extractSiteFallbackMetadata();

    const title = (msMeta?.title || spotifyDom?.title || fallback.title || '').trim();
    const artist = (msMeta?.artist || spotifyDom?.artist || fallback.artist || location.hostname).trim();
    const album = (msMeta?.album || fallback.album || '').trim();

    let artworkUrl = spotifyDom?.artworkUrl || fallback.artworkUrl || null;
    if (msMeta?.artwork && msMeta.artwork.length > 0) {
      // Pick highest-resolution artwork entry
      const sorted = [...msMeta.artwork].sort((a, b) => {
        const aw = parseInt((a.sizes || '0').split('x')[0], 10) || 0;
        const bw = parseInt((b.sizes || '0').split('x')[0], 10) || 0;
        return bw - aw;
      });
      artworkUrl = sorted[0]?.src || artworkUrl;
    }

    let playbackState = 'none';
    if (el && !el.paused && !el.ended) {
      playbackState = 'playing';
    } else if (ms?.playbackState === 'playing') {
      playbackState = 'playing';
    } else if (spotifyDom && spotifyDom.playbackState !== 'none') {
      playbackState = spotifyDom.playbackState;
    } else if (el && (el.currentTime > 0 || el.readyState >= 2) && !el.ended) {
      playbackState = 'paused';
    } else if (ms?.playbackState === 'paused') {
      playbackState = 'paused';
    } else if (msMeta?.title) {
      playbackState = 'paused';
    }

    const elDur = el && Number.isFinite(el.duration) && el.duration > 0 ? el.duration : 0;
    const elPos = el && Number.isFinite(el.currentTime) ? el.currentTime : 0;
    const durationSeconds = spotifyDom && spotifyDom.durationSeconds > 0
      ? spotifyDom.durationSeconds
      : elDur;
    const positionSeconds = spotifyDom && spotifyDom.durationSeconds > 0
      ? spotifyDom.positionSeconds
      : elPos;
    const playbackRate = el && Number.isFinite(el.playbackRate) ? el.playbackRate : 1.0;

    // Detect if site registers MediaSession action handlers or HTMLMediaElement exists
    const hasDomMedia = Boolean(el) || Boolean(msMeta?.title) || Boolean(spotifyDom?.hasPlayerUi && title);
    const canPlayPause = Boolean(el) || playbackState !== 'none' || Boolean(spotifyDom?.hasPlayerUi);
    const canSeek = Boolean(elDur > 0) || Boolean(spotifyDom && spotifyDom.durationSeconds > 0);
    const hasNextButton = Boolean(
      document.querySelector('.ytp-next-button, .next-button, [data-testid="control-button-skip-forward"]')
    );
    const hasPrevButton = Boolean(
      document.querySelector('.ytp-prev-button, .previous-button, [data-testid="control-button-skip-back"]')
    );

    return {
      hasMedia: hasDomMedia,
      origin: location.origin,
      urlHost: location.hostname,
      tabTitle: document.title,
      title,
      artist,
      album,
      artworkUrl,
      durationSeconds,
      positionSeconds,
      playbackRate,
      playbackState,
      capabilities: {
        canPlayPause,
        canNext: hasNextButton || location.hostname.includes('youtube') || location.hostname.includes('spotify'),
        canPrevious: hasPrevButton || location.hostname.includes('youtube') || location.hostname.includes('spotify'),
        canSeek,
      },
    };
  }

  function emitIfChanged(forcePosition = false) {
    const snap = readSnapshot();
    if (!snap.hasMedia) {
      if (lastState !== 'none') {
        lastState = 'none';
        lastSnapshotHash = '';
        lastPositionTick = 0;
        lastSentPosition = 0;
        lastSentPositionTime = 0;
        lastSentRate = 1.0;
        safeSend({ kind: 'media_stopped', reason: 'stopped' });
      }
      return;
    }

    const now = Date.now();
    const metaHash = JSON.stringify([
      snap.title,
      snap.artist,
      snap.album,
      snap.artworkUrl,
      Math.round(snap.durationSeconds),
      snap.capabilities,
    ]);

    if (lastState === 'none') {
      lastSnapshotHash = metaHash;
      lastState = snap.playbackState;
      recordPositionAnchor(snap, now);
      safeSend({ kind: 'media_detected', snapshot: snap });
      return;
    }

    if (metaHash !== lastSnapshotHash) {
      lastSnapshotHash = metaHash;
      recordPositionAnchor(snap, now);
      safeSend({ kind: 'media_metadata_updated', snapshot: snap });
      forcePosition = false;
    }

    if (snap.playbackState !== lastState) {
      lastState = snap.playbackState;
      recordPositionAnchor(snap, now);
      safeSend({
        kind: 'playback_state_changed',
        playbackState: snap.playbackState,
        positionSeconds: snap.positionSeconds,
        playbackRate: snap.playbackRate,
      });
      return;
    }

    // Avoid spamming 1s position ticks during steady playback (prevents ~1s back-and-forth snap against app/SMTC clock).
    // Only emit position updates on explicit events (seeked/ratechange/command) or genuine seek/drift jumps.
    const elapsedSec = lastSentPositionTime > 0 ? Math.max(0, (now - lastSentPositionTime) / 1000) : 0;
    const expectedPosition = snap.playbackState === 'playing'
      ? lastSentPosition + elapsedSec * lastSentRate
      : lastSentPosition;
    const driftSeconds = Math.abs(snap.positionSeconds - expectedPosition);
    const rateChanged = Math.abs((snap.playbackRate > 0 ? snap.playbackRate : 1.0) - lastSentRate) > 0.01;
    const jumpedWhilePlaying = snap.playbackState === 'playing' && driftSeconds >= 2.2;
    const jumpedWhilePaused = snap.playbackState === 'paused' && driftSeconds >= 1.0;

    if (forcePosition || (now - lastPositionTick >= 950 && (rateChanged || jumpedWhilePlaying || jumpedWhilePaused))) {
      recordPositionAnchor(snap, now);
      safeSend({
        kind: 'playback_position_updated',
        positionSeconds: snap.positionSeconds,
        durationSeconds: snap.durationSeconds,
        playbackRate: snap.playbackRate,
      });
    }
  }

  function attachElementListeners(el) {
    if (!el || el.__doomAttached) return;
    el.__doomAttached = true;

    ['play', 'playing', 'pause', 'ended', 'loadedmetadata', 'durationchange'].forEach((evt) => {
      el.addEventListener(evt, () => emitIfChanged(true), { passive: true });
    });
    el.addEventListener('seeked', () => emitIfChanged(true), { passive: true });
    el.addEventListener('ratechange', () => emitIfChanged(true), { passive: true });
  }

  function executeCommand(action, seekPositionSeconds) {
    const el = findPrimaryMediaElement();

    try {
      switch (action) {
        case 'play':
          if (el) {
            el.play().catch(() => { });
            return { success: true, reason: 'ok' };
          }
          {
            const btn = document.querySelector('[data-testid="control-button-playpause"], .ytp-play-button, #play-pause-button');
            if (btn) {
              btn.click();
              return { success: true, reason: 'ok' };
            }
          }
          return { success: false, reason: 'no_media_element' };

        case 'pause':
          if (el) {
            el.pause();
            return { success: true, reason: 'ok' };
          }
          {
            const btn = document.querySelector('[data-testid="control-button-playpause"], .ytp-play-button, #play-pause-button');
            if (btn) {
              btn.click();
              return { success: true, reason: 'ok' };
            }
          }
          return { success: false, reason: 'no_media_element' };

        case 'toggle': {
          if (el) {
            if (el.paused) el.play().catch(() => { });
            else el.pause();
            return { success: true, reason: 'ok' };
          }
          const btn = document.querySelector(
            '.ytp-play-button, #play-pause-button, [data-testid="control-button-playpause"]'
          );
          if (btn) {
            btn.click();
            return { success: true, reason: 'ok' };
          }
          return { success: false, reason: 'unsupported' };
        }

        case 'next': {
          const nextBtn = document.querySelector(
            '.ytp-next-button, ytmusic-player-bar .next-button, [data-testid="control-button-skip-forward"], button[aria-label*="Next" i]'
          );
          if (nextBtn) {
            nextBtn.click();
            return { success: true, reason: 'ok' };
          }
          return { success: false, reason: 'unsupported' };
        }

        case 'previous': {
          const prevBtn = document.querySelector(
            '.ytp-prev-button, ytmusic-player-bar .previous-button, [data-testid="control-button-skip-back"], button[aria-label*="Previous" i]'
          );
          if (prevBtn && !prevBtn.hasAttribute('disabled')) {
            prevBtn.click();
            return { success: true, reason: 'ok' };
          }
          if (el && el.currentTime > 3) {
            el.currentTime = 0;
            return { success: true, reason: 'ok' };
          }
          return { success: false, reason: 'unsupported' };
        }

        case 'seek': {
          if (!el || !Number.isFinite(seekPositionSeconds)) {
            return { success: false, reason: 'unsupported' };
          }
          const target = Math.max(0, Math.min(seekPositionSeconds, el.duration || seekPositionSeconds));
          el.currentTime = target;
          emitIfChanged(true);
          return { success: true, reason: 'ok' };
        }

        default:
          return { success: false, reason: 'unknown_action' };
      }
    } catch {
      return { success: false, reason: 'execution_error' };
    }
  }

  function safeSend(msg) {
    try {
      if (!chrome.runtime?.id) return;
      chrome.runtime.sendMessage(msg).catch(() => { });
    } catch {
      // Extension context invalidated during reload
    }
  }

  chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (msg?.type === 'doom_execute_command') {
      const res = executeCommand(msg.action, msg.seekPositionSeconds);
      sendResponse(res);
      setTimeout(() => emitIfChanged(true), 120);
      return true;
    }
    if (msg?.type === 'doom_request_snapshot') {
      lastState = 'none';
      emitIfChanged(true);
      sendResponse({ ok: true });
      return true;
    }
    return false;
  });

  // Periodic lightweight sync for MediaSession-only players and position updates
  setInterval(() => emitIfChanged(false), 1000);
  const observer = new MutationObserver(() => emitIfChanged(false));
  if (document.body) {
    observer.observe(document.body, { childList: true, subtree: true });
  }
  setTimeout(() => emitIfChanged(true), 400);
})();

