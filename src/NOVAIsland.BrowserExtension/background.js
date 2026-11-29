/**
 * DOOM Island — MV3 Service Worker
 * Maintains Native Messaging port, arbitrates multiple media tabs, deduplicates state,
 * and routes commands between DOOM Island and active browser media tabs.
 */
const HOST_NAME = 'com.doomisland.host';
const WS_URL = 'ws://127.0.0.1:47392/doomisland';
const WS_HEALTH_URL = 'http://127.0.0.1:47392/health';
const MAX_QUEUE_SIZE = 100;

let nativePort = null;
let nativeConfirmed = false;
let nativeConfirmTimer = null;
let nativeFailed = false;
let wsSocket = null;
let connecting = false;
let bridgeEnabled = true;
let reconnectAttempt = 0;
let reconnectTimer = null;
let keepaliveTimer = null;
let activeMediaTabId = null;

/** @type {any[]} */
const outboundQueue = [];

/** @type {Map<number, { tabId: number, windowId: number, isAudible: boolean, isActiveBrowserTab: boolean, snapshot: any, updatedAt: number }>} */
const mediaTabs = new Map();

function detectBrowserName() {
  const ua = navigator.userAgent || '';
  if (ua.includes('Edg/')) return 'Microsoft Edge';
  if (ua.includes('OPR/') || ua.includes('Opera/')) return 'Opera';
  if (ua.includes('Chrome/')) return 'Google Chrome';
  return 'Chromium';
}

function makeEnvelope(type, tabId, windowId, payload) {
  return {
    version: 1,
    type,
    messageId: crypto.randomUUID(),
    timestampUtc: new Date().toISOString(),
    browser: detectBrowserName(),
    tabId: tabId ?? 0,
    windowId: windowId ?? 0,
    payload: payload ?? {},
  };
}

function isTransportReady() {
  return Boolean(
    (nativePort && nativeConfirmed) ||
    (wsSocket && wsSocket.readyState === WebSocket.OPEN)
  );
}

function transmitEnvelope(envelope) {
  if (nativePort && nativeConfirmed) {
    try {
      nativePort.postMessage(envelope);
      return true;
    } catch {
      handleNativeDisconnect();
      return false;
    }
  }
  if (wsSocket && wsSocket.readyState === WebSocket.OPEN) {
    try {
      wsSocket.send(JSON.stringify(envelope));
      return true;
    } catch {
      handleWsDisconnect();
      return false;
    }
  }
  return false;
}

function flushOutboundQueue() {
  while (outboundQueue.length > 0 && isTransportReady()) {
    const next = outboundQueue.shift();
    if (!transmitEnvelope(next)) {
      outboundQueue.unshift(next);
      break;
    }
  }
}

function sendNative(type, tabId, windowId, payload) {
  if (!bridgeEnabled) return;
  const envelope = makeEnvelope(type, tabId, windowId, payload);
  if (transmitEnvelope(envelope)) {
    return;
  }

  if (outboundQueue.length >= MAX_QUEUE_SIZE) {
    outboundQueue.shift();
  }
  outboundQueue.push(envelope);
  connectBridge();
}

function publishInitialState() {
  transmitEnvelope(makeEnvelope('browser_connected', null, null, {
    extensionVersion: chrome.runtime.getManifest().version,
    browserName: detectBrowserName(),
  }));

  for (const entry of mediaTabs.values()) {
    if (entry.snapshot) {
      transmitEnvelope(makeEnvelope('media_detected', entry.tabId, entry.windowId ?? null, {
        ...entry.snapshot,
        isAudible: entry.isAudible,
        isActiveBrowserTab: entry.isActiveBrowserTab,
      }));
    }
  }
  flushOutboundQueue();
  syncExistingMediaTabs();
  ensureKeepalive();
}

function ensureKeepalive() {
  if (keepaliveTimer) return;
  keepaliveTimer = setInterval(() => {
    if (!bridgeEnabled || !isTransportReady()) {
      clearInterval(keepaliveTimer);
      keepaliveTimer = null;
      return;
    }
    if (wsSocket && wsSocket.readyState === WebSocket.OPEN) {
      try {
        wsSocket.send(JSON.stringify({ version: 1, type: 'ping' }));
      } catch {
        handleWsDisconnect();
      }
    }
  }, 20000);
}

let resyncTimer = null;

function syncExistingMediaTabs(scheduleFollowUp = true) {
  chrome.tabs.query({}, async (tabs) => {
    if (chrome.runtime.lastError || !Array.isArray(tabs)) return;
    for (const tab of tabs) {
      if (!tab.id || !tab.url || (!tab.url.startsWith('http://') && !tab.url.startsWith('https://'))) {
        continue;
      }
      try {
        await chrome.tabs.sendMessage(tab.id, { type: 'doom_request_snapshot' });
      } catch {
        // Tab was open before extension install/reload or still restoring: inject content.js then request snapshot.
        try {
          await chrome.scripting.executeScript({
            target: { tabId: tab.id },
            files: ['content.js'],
          });
          await chrome.tabs.sendMessage(tab.id, { type: 'doom_request_snapshot' });
        } catch {
          // Restricted pages (e.g. Chrome Web Store) cannot be scripted; ignore cleanly.
        }
      }
    }
  });

  if (scheduleFollowUp && !resyncTimer) {
    // Restored SPAs like Spotify Web mount MediaSession 1-3s after Chrome startup.
    resyncTimer = setTimeout(() => {
      resyncTimer = null;
      if (bridgeEnabled) {
        syncExistingMediaTabs(false);
      }
    }, 2500);
  }
}

async function probeWebSocketHealth() {
  try {
    const res = await fetch(WS_HEALTH_URL, { cache: 'no-store' });
    return res.ok;
  } catch {
    return false;
  }
}

async function connectBridge() {
  if (!bridgeEnabled || connecting) return false;
  if ((nativePort && nativeConfirmed) || (wsSocket && wsSocket.readyState === WebSocket.OPEN)) {
    return true;
  }
  if (nativePort || (wsSocket && wsSocket.readyState === WebSocket.CONNECTING)) {
    return false;
  }

  connecting = true;
  try {
    // Prefer loopback WebSocket whenever the desktop app is listening (avoids missing native host errors in MSIX/Store).
    if (await probeWebSocketHealth()) {
      return await connectWebSocket();
    }

    if (!nativeFailed) {
      connectNative();
      return false;
    }

    scheduleReconnect();
    return false;
  } finally {
    connecting = false;
  }
}

function connectNative() {
  if (!bridgeEnabled || nativePort) return;
  try {
    nativeConfirmed = false;
    nativePort = chrome.runtime.connectNative(HOST_NAME);

    nativePort.onMessage.addListener((msg) => {
      if (!nativeConfirmed) {
        nativeConfirmed = true;
        if (nativeConfirmTimer) {
          clearTimeout(nativeConfirmTimer);
          nativeConfirmTimer = null;
        }
        reconnectAttempt = 0;
        publishInitialState();
      }
      handleNativeMessage(msg);
    });

    nativePort.onDisconnect.addListener(() => {
      // Read lastError to prevent Chrome MV3 from logging "Unchecked runtime.lastError" onto the extension Errors badge.
      void chrome.runtime.lastError;
      handleNativeDisconnect();
    });

    if (nativeConfirmTimer) {
      clearTimeout(nativeConfirmTimer);
    }
    nativeConfirmTimer = setTimeout(() => {
      nativeConfirmTimer = null;
      if (nativePort && !nativeConfirmed) {
        nativeConfirmed = true;
        reconnectAttempt = 0;
        publishInitialState();
      }
    }, 300);
  } catch {
    nativeFailed = true;
    connectWebSocket();
  }
}

function handleNativeDisconnect() {
  if (nativeConfirmTimer) {
    clearTimeout(nativeConfirmTimer);
    nativeConfirmTimer = null;
  }
  const wasConfirmed = nativeConfirmed;
  nativePort = null;
  nativeConfirmed = false;

  if (!wasConfirmed) {
    // Native host missing or blocked (e.g. MSIX/Store install): stop retrying Native Messaging and wait for WebSocket bridge.
    nativeFailed = true;
    scheduleReconnect();
    return;
  }
  scheduleReconnect();
}

function connectWebSocket() {
  if (!bridgeEnabled) return Promise.resolve(false);
  if (wsSocket && wsSocket.readyState === WebSocket.OPEN) {
    return Promise.resolve(true);
  }
  if (wsSocket && wsSocket.readyState === WebSocket.CONNECTING) {
    return Promise.resolve(false);
  }

  return new Promise((resolve) => {
    let settled = false;
    const settle = (ok) => {
      if (!settled) {
        settled = true;
        resolve(ok);
      }
    };

    try {
      const socket = new WebSocket(WS_URL);
      wsSocket = socket;

      socket.onopen = () => {
        if (wsSocket !== socket) {
          settle(false);
          return;
        }
        reconnectAttempt = 0;
        publishInitialState();
        settle(true);
      };

      socket.onmessage = (evt) => {
        try {
          const msg = JSON.parse(evt.data);
          handleNativeMessage(msg);
        } catch {
          // Ignore malformed server frames
        }
      };

      socket.onerror = () => {
        settle(false);
      };

      socket.onclose = () => {
        settle(false);
        if (wsSocket === socket) {
          handleWsDisconnect();
        }
      };
    } catch {
      scheduleReconnect();
      settle(false);
    }
  });
}

function handleWsDisconnect() {
  wsSocket = null;
  scheduleReconnect();
}

function scheduleReconnect() {
  if (!bridgeEnabled || reconnectTimer) return;
  const delayMs = Math.min(15000, 1000 * Math.pow(2, reconnectAttempt));
  reconnectAttempt = Math.min(reconnectAttempt + 1, 5);
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    connectBridge();
  }, delayMs);
}

function selectPrimaryTabId() {
  if (mediaTabs.size === 0) return null;
  const entries = [...mediaTabs.values()];

  // 1. Playing + audible
  const playing = entries
    .filter((t) => t.snapshot?.playbackState === 'playing')
    .sort((a, b) => Number(b.isActiveBrowserTab) - Number(a.isActiveBrowserTab) || b.updatedAt - a.updatedAt);
  if (playing.length > 0) return playing[0].tabId;

  // 2. Active browser tab with paused media
  const activePaused = entries.find((t) => t.isActiveBrowserTab);
  if (activePaused) return activePaused.tabId;

  // 3. Most recently updated tab
  entries.sort((a, b) => b.updatedAt - a.updatedAt);
  return entries[0].tabId;
}

function evaluateActiveTabSwitch() {
  const nextId = selectPrimaryTabId();
  if (nextId !== activeMediaTabId) {
    activeMediaTabId = nextId;
    if (nextId !== null) {
      const entry = mediaTabs.get(nextId);
      sendNative('active_tab_changed', nextId, entry?.windowId ?? null, {
        tabId: nextId,
        origin: entry?.snapshot?.origin ?? '',
        isAudible: entry?.isAudible ?? false,
        isActiveBrowserTab: entry?.isActiveBrowserTab ?? false,
      });
    }
  }
}

async function handleNativeMessage(msg) {
  if (!msg || msg.type !== 'media_command' || !msg.payload) return;
  const { commandId, targetTabId, action, seekPositionSeconds } = msg.payload;
  const tabId = targetTabId || activeMediaTabId;

  if (!tabId) {
    sendNative('command_result', null, null, { commandId, success: false, reason: 'no_active_tab' });
    return;
  }

  if (action === 'focus_tab') {
    try {
      const tab = await chrome.tabs.update(tabId, { active: true });
      if (tab?.windowId) {
        await chrome.windows.update(tab.windowId, { focused: true });
      }
      sendNative('command_result', tabId, tab?.windowId ?? null, { commandId, success: true, reason: 'ok' });
    } catch {
      sendNative('command_result', tabId, null, { commandId, success: false, reason: 'tab_not_found' });
    }
    return;
  }

  try {
    const res = await chrome.tabs.sendMessage(tabId, {
      type: 'doom_execute_command',
      action,
      seekPositionSeconds,
    });
    sendNative('command_result', tabId, null, {
      commandId,
      success: Boolean(res?.success),
      reason: res?.reason || 'ok',
    });
  } catch {
    sendNative('command_result', tabId, null, {
      commandId,
      success: false,
      reason: 'tab_unreachable',
    });
  }
}

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (msg?.type === 'doom_popup_status') {
    const current = activeMediaTabId ? mediaTabs.get(activeMediaTabId) : null;
    sendResponse({
      connected: isTransportReady(),
      enabled: bridgeEnabled,
      activeTab: current?.snapshot ?? null,
      tabCount: mediaTabs.size,
    });
    return true;
  }

  if (msg?.type === 'doom_popup_toggle') {
    bridgeEnabled = Boolean(msg.enabled);
    chrome.storage.local.set({ bridgeEnabled });
    if (!bridgeEnabled) {
      if (reconnectTimer) {
        clearTimeout(reconnectTimer);
        reconnectTimer = null;
      }
      if (keepaliveTimer) {
        clearInterval(keepaliveTimer);
        keepaliveTimer = null;
      }
      if (nativePort) {
        try {
          nativePort.postMessage(makeEnvelope('browser_disconnected', 0, 0, { reason: 'disabled_by_user' }));
          nativePort.disconnect();
        } catch { }
        nativePort = null;
        nativeConfirmed = false;
      }
      if (wsSocket) {
        const oldSocket = wsSocket;
        wsSocket = null;
        try {
          if (oldSocket.readyState === WebSocket.OPEN) {
            oldSocket.send(JSON.stringify(makeEnvelope('browser_disconnected', 0, 0, { reason: 'disabled_by_user' })));
          }
          oldSocket.close(1000, 'disabled_by_user');
        } catch { }
      }
      sendResponse({ ok: true, enabled: bridgeEnabled, connected: false });
      return true;
    }

    nativeFailed = false;
    reconnectAttempt = 0;
    connecting = false;
    if (reconnectTimer) {
      clearTimeout(reconnectTimer);
      reconnectTimer = null;
    }
    connectBridge()
      .then(() => {
        sendResponse({ ok: true, enabled: bridgeEnabled, connected: isTransportReady() });
      })
      .catch(() => {
        sendResponse({ ok: true, enabled: bridgeEnabled, connected: isTransportReady() });
      });
    return true;
  }

  const tab = sender.tab;
  if (!tab?.id || !bridgeEnabled) return false;

  const tabId = tab.id;
  const windowId = tab.windowId;
  const entry = mediaTabs.get(tabId) || {
    tabId,
    windowId,
    isAudible: Boolean(tab.audible),
    isActiveBrowserTab: Boolean(tab.active),
    snapshot: null,
    updatedAt: Date.now(),
  };

  entry.isAudible = Boolean(tab.audible);
  entry.isActiveBrowserTab = Boolean(tab.active);
  entry.updatedAt = Date.now();

  if (msg.kind === 'media_detected' || msg.kind === 'media_metadata_updated') {
    entry.snapshot = msg.snapshot;
    mediaTabs.set(tabId, entry);
    sendNative(msg.kind, tabId, windowId, {
      ...msg.snapshot,
      isAudible: entry.isAudible,
      isActiveBrowserTab: entry.isActiveBrowserTab,
    });
    evaluateActiveTabSwitch();
  } else if (msg.kind === 'playback_state_changed') {
    if (entry.snapshot) {
      entry.snapshot.playbackState = msg.playbackState;
      entry.snapshot.positionSeconds = msg.positionSeconds;
    }
    mediaTabs.set(tabId, entry);
    sendNative('playback_state_changed', tabId, windowId, {
      playbackState: msg.playbackState,
      positionSeconds: msg.positionSeconds,
      playbackRate: msg.playbackRate,
    });
    evaluateActiveTabSwitch();
  } else if (msg.kind === 'playback_position_updated') {
    if (entry.snapshot) {
      entry.snapshot.positionSeconds = msg.positionSeconds;
      entry.snapshot.durationSeconds = msg.durationSeconds;
    }
    sendNative('playback_position_updated', tabId, windowId, {
      positionSeconds: msg.positionSeconds,
      durationSeconds: msg.durationSeconds,
      playbackRate: msg.playbackRate,
    });
  } else if (msg.kind === 'media_stopped') {
    mediaTabs.delete(tabId);
    sendNative('media_stopped', tabId, windowId, { tabId, reason: msg.reason || 'stopped' });
    evaluateActiveTabSwitch();
  }

  return false;
});

chrome.tabs.onRemoved.addListener((tabId) => {
  if (mediaTabs.has(tabId)) {
    mediaTabs.delete(tabId);
    sendNative('media_stopped', tabId, null, { tabId, reason: 'tab_closed' });
    evaluateActiveTabSwitch();
  }
});

chrome.tabs.onActivated.addListener((activeInfo) => {
  for (const [id, entry] of mediaTabs.entries()) {
    entry.isActiveBrowserTab = id === activeInfo.tabId;
  }
  evaluateActiveTabSwitch();
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  if (!bridgeEnabled || mediaTabs.has(tabId)) return;
  if (changeInfo.audible !== true && changeInfo.status !== 'complete' && !changeInfo.title) return;
  if (!tab?.url || (!tab.url.startsWith('http://') && !tab.url.startsWith('https://'))) return;
  chrome.tabs.sendMessage(tabId, { type: 'doom_request_snapshot' }).catch(async () => {
    try {
      await chrome.scripting.executeScript({ target: { tabId }, files: ['content.js'] });
      await chrome.tabs.sendMessage(tabId, { type: 'doom_request_snapshot' });
    } catch { }
  });
});

chrome.runtime.onInstalled.addListener(() => {
  if (bridgeEnabled) {
    connectBridge();
    syncExistingMediaTabs();
  }
});

chrome.storage.local.get(['bridgeEnabled'], (res) => {
  if (chrome.runtime.lastError) return;
  bridgeEnabled = res?.bridgeEnabled !== false;
  if (bridgeEnabled) {
    connectBridge();
  }
});

