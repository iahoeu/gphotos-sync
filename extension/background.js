const BRIDGE_URL = "ws://127.0.0.1:47821/ws";
const KEEPALIVE_ALARM = "gphotos-sync-keepalive";
const RECONNECT_DELAY_MS = 5000;

let ws = null;
let reconnectTimer = null;
let syncTabId = null;
let lastStatus = "Odpojeno";
let lastActionAt = null;
let activeDownloads = new Map();
let trackDownloads = false;

function setStatus(status) {
  lastStatus = status;
}

function sendJson(obj) {
  if (ws && ws.readyState === WebSocket.OPEN) {
    ws.send(JSON.stringify(obj));
  }
}

function sendEvent(eventName, data) {
  sendJson({ type: "event", event: eventName, data });
}

function scheduleReconnect() {
  if (reconnectTimer) return;
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    connect();
  }, RECONNECT_DELAY_MS);
}

function connect() {
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) {
    return;
  }

  try {
    ws = new WebSocket(BRIDGE_URL);
  } catch (err) {
    setStatus("Chyba připojení");
    scheduleReconnect();
    return;
  }

  ws.onopen = () => {
    setStatus("Připojeno");
    sendJson({
      type: "hello",
      version: chrome.runtime.getManifest().version,
      userAgent: navigator.userAgent
    });
  };

  ws.onmessage = async (event) => {
    let msg;
    try {
      msg = JSON.parse(event.data);
    } catch {
      return;
    }

    if (!msg || !msg.id || !msg.cmd) return;
    lastActionAt = new Date().toISOString();

    try {
      const result = await handleCommand(msg.cmd, msg.params || {});
      sendJson({ type: "response", id: msg.id, ok: true, result });
    } catch (err) {
      sendJson({
        type: "response",
        id: msg.id,
        ok: false,
        error: err && err.message ? err.message : String(err)
      });
    }
  };

  ws.onclose = () => {
    ws = null;
    trackDownloads = false;
    setStatus("Odpojeno");
    scheduleReconnect();
  };

  ws.onerror = () => {
    try {
      if (ws) ws.close();
    } catch { }
  };
}

async function ensureSyncTab(url) {
  if (syncTabId !== null) {
    try {
      const existing = await chrome.tabs.get(syncTabId);
      if (existing && existing.id !== undefined) {
        return existing;
      }
    } catch {
      syncTabId = null;
    }
  }

  const targetUrl = url || "https://photos.google.com/";
  const created = await chrome.tabs.create({ url: targetUrl, active: false });
  syncTabId = created.id;
  return created;
}

function waitForTabComplete(tabId, timeoutMs) {
  return new Promise((resolve) => {
    let finished = false;

    const cleanup = () => {
      if (finished) return;
      finished = true;
      chrome.tabs.onUpdated.removeListener(onUpdated);
      chrome.tabs.onRemoved.removeListener(onRemoved);
      clearTimeout(timer);
    };

    const onUpdated = (updatedId, changeInfo, tab) => {
      if (updatedId !== tabId) return;
      if (changeInfo.status === "complete") {
        cleanup();
        resolve({ ok: true, url: (tab && tab.url) || "" });
      }
    };

    const onRemoved = (removedId) => {
      if (removedId !== tabId) return;
      syncTabId = null;
      cleanup();
      resolve({ ok: false, url: "", error: "Tab closed" });
    };

    const timer = setTimeout(async () => {
      let currentUrl = "";
      try {
        const t = await chrome.tabs.get(tabId);
        currentUrl = (t && t.url) || "";
      } catch { }
      cleanup();
      resolve({ ok: false, url: currentUrl, timedOut: true });
    }, Math.max(1000, timeoutMs || 12000));

    chrome.tabs.onUpdated.addListener(onUpdated);
    chrome.tabs.onRemoved.addListener(onRemoved);
  });
}

async function ensureContentScriptAndSend(tabId, action, args) {
  try {
    return await chrome.tabs.sendMessage(tabId, { type: "action", name: action, args: args || {} });
  } catch {
    await chrome.scripting.executeScript({
      target: { tabId },
      files: ["content.js"]
    });
    return await chrome.tabs.sendMessage(tabId, { type: "action", name: action, args: args || {} });
  }
}

async function readWizEmailFromMainWorld(tabId) {
  try {
    const results = await chrome.scripting.executeScript({
      target: { tabId },
      world: "MAIN",
      func: () => {
        try {
          const emailRegex = /([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,})/;
          if (window.WIZ_global_data && typeof window.WIZ_global_data === "object") {
            const wizEmail = window.WIZ_global_data.oPEP7c;
            if (typeof wizEmail === "string" && emailRegex.test(wizEmail)) {
              return wizEmail.match(emailRegex)[1];
            }
            for (const val of Object.values(window.WIZ_global_data)) {
              if (typeof val === "string" && val.length <= 120 && emailRegex.test(val)) {
                const m = val.match(emailRegex);
                if (m && !m[1].endsWith(".gserviceaccount.com")) {
                  return m[1];
                }
              }
            }
          }
        } catch { }
        return "";
      }
    });
    return (results && results[0] && results[0].result) || "";
  } catch {
    return "";
  }
}

async function handleCommand(cmd, params) {
  switch (cmd) {
    case "ping": {
      return { ok: true, status: lastStatus };
    }

    case "getUrl": {
      if (syncTabId === null) return { url: "" };
      try {
        const tab = await chrome.tabs.get(syncTabId);
        return { url: (tab && tab.url) || "" };
      } catch {
        syncTabId = null;
        return { url: "" };
      }
    }

    case "navigate": {
      const url = params.url || "https://photos.google.com/";
      const timeoutMs = params.timeoutMs || 12000;
      const tab = await ensureSyncTab();
      const waitPromise = waitForTabComplete(tab.id, timeoutMs);
      await chrome.tabs.update(tab.id, { url });
      const res = await waitPromise;
      try {
        const latest = await chrome.tabs.get(tab.id);
        res.url = (latest && latest.url) || res.url;
      } catch { }
      return res;
    }

    case "getCookies": {
      const urls = Array.isArray(params.urls) && params.urls.length > 0
        ? params.urls
        : ["https://accounts.google.com/", "https://photos.google.com/"];
      const all = [];
      for (const u of urls) {
        try {
          const list = await chrome.cookies.getAll({ url: u });
          for (const c of list) {
            all.push({
              name: c.name || "",
              domain: c.domain || "",
              expiresUnix: typeof c.expirationDate === "number" ? c.expirationDate : 0,
              isSession: !!c.session
            });
          }
        } catch { }
      }
      return { cookies: all };
    }

    case "action": {
      const tab = await ensureSyncTab();
      const res = await ensureContentScriptAndSend(tab.id, params.name, params.args || {});
      if (params.name === "probeLogin" && res && !res.email) {
        const wizEmail = await readWizEmailFromMainWorld(tab.id);
        if (wizEmail) res.email = wizEmail;
      }
      let currentUrl = "";
      try {
        const latest = await chrome.tabs.get(tab.id);
        currentUrl = (latest && latest.url) || "";
      } catch { }
      return { data: res, url: currentUrl };
    }

    case "setDownloadTracking": {
      trackDownloads = !!params.enabled;
      return { ok: true };
    }

    case "downloadUrl": {
      const url = params.url || "";
      if (!url) throw new Error("Missing download url");
      const id = await chrome.downloads.download({
        url,
        conflictAction: "uniquify",
        saveAs: false
      });
      activeDownloads.set(id, { tracked: true });
      return { guid: String(id) };
    }

    case "cancelDownload": {
      const id = Number(params.guid);
      if (!Number.isNaN(id) && id > 0) {
        try {
          await chrome.downloads.cancel(id);
        } catch { }
        try {
          await chrome.downloads.erase({ id });
        } catch { }
      }
      return { ok: true };
    }

    case "eraseDownload": {
      const id = Number(params.guid);
      if (!Number.isNaN(id) && id > 0) {
        try {
          await chrome.downloads.erase({ id });
        } catch { }
      }
      return { ok: true };
    }

    case "openTab": {
      const url = params.url || "https://photos.google.com/";
      const tab = await chrome.tabs.create({ url, active: true });
      return { tabId: tab.id };
    }

    default:
      throw new Error(`Unknown command: ${cmd}`);
  }
}

chrome.downloads.onCreated.addListener((item) => {
  if (!trackDownloads) return;
  activeDownloads.set(item.id, { tracked: true });
  sendEvent("downloadBegin", {
    guid: String(item.id),
    url: item.finalUrl || item.url || "",
    suggestedFilename: item.filename || ""
  });
});

chrome.downloads.onChanged.addListener(async (delta) => {
  if (!activeDownloads.has(delta.id) && !trackDownloads) return;

  let items;
  try {
    items = await chrome.downloads.search({ id: delta.id });
  } catch {
    return;
  }
  if (!items || items.length === 0) return;
  const item = items[0];

  if (delta.state && delta.state.current === "complete") {
    activeDownloads.delete(delta.id);
    sendEvent("downloadProgress", {
      guid: String(delta.id),
      state: "completed",
      receivedBytes: item.bytesReceived || item.fileSize || 0,
      totalBytes: item.totalBytes || item.fileSize || 0,
      filename: item.filename || ""
    });
  } else if (delta.state && delta.state.current === "interrupted") {
    activeDownloads.delete(delta.id);
    sendEvent("downloadProgress", {
      guid: String(delta.id),
      state: "canceled",
      receivedBytes: item.bytesReceived || 0,
      totalBytes: item.totalBytes || 0,
      filename: item.filename || ""
    });
  } else if (delta.bytesReceived || delta.totalBytes) {
    sendEvent("downloadProgress", {
      guid: String(delta.id),
      state: "inProgress",
      receivedBytes: item.bytesReceived || 0,
      totalBytes: item.totalBytes || 0,
      filename: item.filename || ""
    });
  }
});

chrome.tabs.onRemoved.addListener((tabId) => {
  if (tabId === syncTabId) {
    syncTabId = null;
  }
});

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg && msg.type === "getStatus") {
    sendResponse({
      connected: !!(ws && ws.readyState === WebSocket.OPEN),
      status: lastStatus,
      lastActionAt,
      syncTabId
    });
    return true;
  }
  if (msg && msg.type === "reconnect") {
    connect();
    sendResponse({ ok: true });
    return true;
  }
  return false;
});

chrome.alarms.create(KEEPALIVE_ALARM, { periodInMinutes: 1 });
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === KEEPALIVE_ALARM) {
    if (!ws || ws.readyState !== WebSocket.OPEN) {
      connect();
    } else {
      sendJson({ type: "keepalive" });
    }
  }
});

connect();
