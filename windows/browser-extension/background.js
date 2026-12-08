const API_BASE = "http://127.0.0.1:17801";
const CNL_URL = "http://127.0.0.1:9666/";
const BATCH_CONCURRENCY = 4; // D7：批量发送最多 4 路并发

// D8/E7：右键菜单与提示文案随浏览器语言切换，缺失键回退到 en。
function t(key, ...args) {
  return chrome.i18n.getMessage(key, args.map((value) => String(value))) || key;
}

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: "siphon-link",
      title: t("win_ctxLink"),
      contexts: ["link"]
    });
    chrome.contextMenus.create({
      id: "siphon-page",
      title: t("win_ctxPage"),
      contexts: ["page"]
    });
    chrome.contextMenus.create({
      id: "siphon-page-links",
      title: t("win_ctxPageLinks"),
      contexts: ["page"]
    });
    chrome.contextMenus.create({
      id: "siphon-cnl",
      title: t("win_ctxCnl"),
      contexts: ["link", "page"]
    });
  });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  try {
    const settings = await chrome.storage.local.get({ token: "", password: "" });

    if (info.menuItemId === "siphon-link") {
      await addTasks([info.linkUrl], settings.token);
    } else if (info.menuItemId === "siphon-page") {
      await addTasks([info.pageUrl || tab.url], settings.token);
    } else if (info.menuItemId === "siphon-page-links") {
      const links = await collectLinks(tab.id, info.frameId || 0);
      const summary = await enqueueBatch(links, settings.token);
      await report(true, t("win_batchDone", summary.done, summary.total));
    } else if (info.menuItemId === "siphon-cnl") {
      const links = info.linkUrl
        ? [info.linkUrl]
        : await collectLinks(tab.id, info.frameId || 0);
      await sendClickNLoad(links, settings.password);
    }
  } catch (error) {
    await report(false, error.message);
  }
});

// ---- 视频浮钮（content script -> background -> 本地 API）----
chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!message || typeof message.type !== "string") {
    return;
  }
  if (message.type === "siphon-send-video") {
    handleVideoSend(message, sender)
      .then((result) => sendResponse(result))
      .catch((error) => sendResponse({ ok: false, why: reasonCode(error), error: error.message }));
    return true; // 异步 sendResponse
  }
  if (message.type === "siphon-batch") {
    (async () => {
      try {
        const settings = await chrome.storage.local.get({ token: "" });
        const summary = await enqueueBatch(message.urls || [], settings.token);
        await report(true, t("win_batchDone", summary.done, summary.total));
        sendResponse({ ok: true, summary });
      } catch (error) {
        await report(false, error.message);
        sendResponse({ ok: false, error: error.message });
      }
    })();
    return true;
  }
});

const NAMED_MEDIA = /\.(mp4|mkv|webm|mov|avi|flv|m3u8|mpd|mp3|flac|wav)(\?|#|$)/i;
const SEGMENT_HINT = /(\.m4s(\?|#|$)|\.ts(\?|#|$)|\.cmf[a-z]*(\?|#|$)|iso\.segment|video\/mp2t)/i;

async function handleVideoSend(message, sender) {
  const settings = await chrome.storage.local.get({ token: "" });
  const pageUrl = (sender.tab && sender.tab.url) || message.pageUrl || "";
  const candidate = message.url || pageUrl;
  const url = /^(https?|ftp):\/\//i.test(candidate || "") ? candidate : pageUrl;
  if (!url) {
    return { ok: false, why: "unnamed", error: t("win_noLinks") };
  }

  // 有明确文件名的媒体直接交给下载器；blob:/MSE 分片交给 App 用 yt-dlp 解析页面。
  if (NAMED_MEDIA.test(url)) {
    try {
      await addTasks([url], settings.token);
      return { ok: true, why: "" };
    } catch (error) {
      return { ok: false, why: reasonCode(error), error: String(error && error.message || error) };
    }
  }

  try {
    const response = await fetch(`${API_BASE}/browser/video`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "Authorization": `Bearer ${settings.token}`
      },
      body: JSON.stringify({ url, pageUrl, title: message.title || "" })
    });
    const payload = await response.json().catch(() => ({}));
    if (!response.ok || !payload.ok) {
      const why = String(payload.error || payload.why || "");
      return {
        ok: false,
        why: why.startsWith("no-ytdlp") ? "no-ytdlp" :
             why.startsWith("parse-failed") ? "unnamed" :
             response.status === 401 ? "unauthorized" : why || "failed",
        error: why
      };
    }

    const video = payload.video || {};
    const direct = video.directUrl || (video.formats || []).map((f) => f.url).find(Boolean);
    if (!direct) {
      return { ok: false, why: "unnamed", error: t("win_noLinks") };
    }
    await addTasks([direct], settings.token);
    return { ok: true, why: "", title: video.title || "" };
  } catch (error) {
    return { ok: false, why: "not-running", error: String(error && error.message || error) };
  }
}

function reasonCode(error) {
  const text = String(error && error.message || error || "");
  if (/令牌|token|401/i.test(text)) {
    return "unauthorized";
  }
  if (/无法连接|failed to fetch|network/i.test(text)) {
    return "not-running";
  }
  return "failed";
}

// ---- 批量 4 路限流队列（popup「发送页面全部链接」与右键菜单共用）----
let batchState = null;

async function enqueueBatch(urls, token) {
  if (!token) {
    throw new Error(t("win_needToken"));
  }
  const unique = Array.from(new Set((urls || []).filter(Boolean)));
  if (unique.length === 0) {
    throw new Error(t("win_noLinks"));
  }

  batchState = {
    running: true,
    total: unique.length,
    done: 0,
    failed: 0,
    active: 0,
    pending: unique.length
  };
  await publishBatchState();

  const queue = [...unique];
  const workers = Array.from(
    { length: Math.min(BATCH_CONCURRENCY, queue.length) },
    () => batchWorker(queue, token)
  );
  await Promise.all(workers);

  batchState.running = false;
  batchState.active = 0;
  batchState.pending = 0;
  await publishBatchState();
  return { ...batchState };
}

async function batchWorker(queue, token) {
  while (queue.length > 0) {
    const url = queue.shift();
    batchState.active += 1;
    batchState.pending = queue.length;
    await publishBatchState();
    try {
      const response = await fetch(`${API_BASE}/add`, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "Authorization": `Bearer ${token}`
        },
        body: JSON.stringify({ urls: [url] })
      });
      const payload = await response.json().catch(() => ({}));
      if (!response.ok || !payload.ok) {
        throw new Error(payload.error || `HTTP ${response.status}`);
      }
      batchState.done += 1;
    } catch (error) {
      batchState.failed += 1;
    }
    batchState.active = Math.max(0, batchState.active - 1);
    await publishBatchState();
  }
}

async function publishBatchState() {
  if (!batchState) {
    return;
  }
  try {
    await chrome.storage.local.set({ batchState: { ...batchState } });
  } catch (error) {
    // storage 不可用时忽略，队列本身继续运行。
  }
}

// ---- 早期拦截：webRequest 启发式发现可下载资源（观察，不修改请求）----
const MEDIA_EXT = /\.(mp4|mkv|webm|m3u8|mpd|zip|rar|7z|avi|mov|flv|ts|iso|mp3|flac|wav)(\?|#|$)/i;
const MEDIA_CONTENT_TYPES = /^(video\/|audio\/|application\/(zip|x-rar|x-7z-compressed|vnd\.apple\.mpegurl|dash\+xml|octet-stream))/i;
// 无状态可恢复：每个 tab 一个已提示 URL 集合，SW 被回收后集合清空，
// 最多只会对同一资源多提示一次，不影响正确性。
const notifiedPerTab = new Map();

chrome.webRequest.onBeforeRequest.addListener(
  (details) => {
    if (details.type === "main_frame") {
      return;
    }
    if (/^https?:\/\/(127\.0\.0\.1|localhost)(:\d+)?\//i.test(details.url)) {
      return;
    }
    if (SEGMENT_HINT.test(details.url)) {
      return;
    }
    if (!MEDIA_EXT.test(details.url)) {
      return;
    }
    notifyFoundResource(details.tabId, details.url);
  },
  { urls: ["<all_urls>"] }
);

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.type === "main_frame") {
      return;
    }
    if (/^https?:\/\/(127\.0\.0\.1|localhost)(:\d+)?\//i.test(details.url)) {
      return;
    }
    const headers = (details.responseHeaders || []).filter(
      (h) => h.name.toLowerCase() === "content-type"
    );
    const contentType = headers.length > 0 ? headers[0].value || "" : "";
    if (SEGMENT_HINT.test(contentType) || SEGMENT_HINT.test(details.url)) {
      return;
    }
    if (!MEDIA_CONTENT_TYPES.test(contentType)) {
      return;
    }
    notifyFoundResource(details.tabId, details.url);
  },
  { urls: ["<all_urls>"] },
  ["responseHeaders"]
);

// 新导航开始时清理该 tab 的去重集合与角标。
chrome.tabs.onUpdated.addListener((tabId, changeInfo) => {
  if (changeInfo.status === "loading") {
    notifiedPerTab.delete(tabId);
    try {
      const cleared = chrome.action.setBadgeText({ tabId, text: "" });
      if (cleared && typeof cleared.catch === "function") {
        cleared.catch(() => {});
      }
    } catch (e) {}
  }
});

function notifyFoundResource(tabId, url) {
  if (tabId < 0) {
    return;
  }
  let seen = notifiedPerTab.get(tabId);
  if (!seen) {
    seen = new Set();
    notifiedPerTab.set(tabId, seen);
  }
  if (seen.has(url)) {
    return;
  }
  seen.add(url);

  const fileName = decodeURIComponent((url.split("?")[0] || "").split("/").pop() || "")
    .slice(0, 80);

  // Firefox 部分回调 API 不返回 Promise，这里统一兼容。
  const ignore = (promise) => {
    try {
      if (promise && typeof promise.catch === "function") {
        promise.catch(() => {});
      }
    } catch (e) {}
  };
  ignore(chrome.action.setBadgeBackgroundColor({ tabId, color: "#F59E0B" }));
  ignore(chrome.action.setBadgeText({ tabId, text: "\u2193" }));

  if (chrome.notifications) {
    const notificationId = `siphon-found-${tabId}-${seen.size}-${Date.now()}`;
    const options = {
      type: "basic",
      iconUrl: chrome.runtime.getURL("icons/icon128.png"),
      title: t("win_foundTitle"),
      message: t("win_foundBody", fileName)
    };
    try {
      const created = chrome.notifications.create(notificationId, options, () => {});
      ignore(created);
    } catch (e) {
      try {
        chrome.notifications.create(notificationId, options);
      } catch (e2) {}
    }
    chrome.notifications.onClicked.addListener((clickedId) => {
      if (clickedId === notificationId && tabId >= 0) {
        ignore(chrome.tabs.update(tabId, { active: true }));
        ignore(chrome.notifications.clear(notificationId));
      }
    });
  }
}

async function collectLinks(tabId, frameId) {
  const results = await chrome.scripting.executeScript({
    target: { tabId, frameIds: [frameId] },
    func: () => Array.from(document.querySelectorAll("a[href]"))
      .map((anchor) => anchor.href)
      .filter((href) => /^(https?|ftp):\/\//i.test(href))
  });
  const links = (results && results[0] && results[0].result) || [];
  return Array.from(new Set(links));
}

async function addTasks(urls, token) {
  if (!token) {
    throw new Error(t("win_needToken"));
  }
  const unique = Array.from(new Set((urls || []).filter(Boolean)));
  if (unique.length === 0) {
    throw new Error(t("win_noLinks"));
  }

  const response = await fetch(`${API_BASE}/add`, {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "Authorization": `Bearer ${token}`
    },
    body: JSON.stringify({ urls: unique })
  });
  const payload = await response.json();
  if (!response.ok || !payload.ok) {
    throw new Error(payload.error || `HTTP ${response.status}`);
  }

  await report(true, t("win_sentCount", payload.count || unique.length));
}

async function sendClickNLoad(urls, password) {
  if (!password) {
    throw new Error(t("win_needPassword"));
  }
  const unique = Array.from(new Set((urls || []).filter(Boolean)));
  if (unique.length === 0) {
    throw new Error(t("win_noLinks"));
  }

  const plaintext = "urls=" + encodeURIComponent(unique.join("\n"));
  const encrypted = await encrypt(plaintext, password);
  const body = "data=" + encodeURIComponent(encrypted);

  const response = await fetch(CNL_URL, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body
  });
  const payload = await response.json();
  if (!response.ok || !payload.ok) {
    throw new Error(payload.error || `HTTP ${response.status}`);
  }

  await report(true, t("win_cnlSentCount", payload.added));
}

async function encrypt(text, password) {
  const encoder = new TextEncoder();
  const digest = await crypto.subtle.digest("SHA-256", encoder.encode(password));
  const keyBytes = new Uint8Array(digest).slice(0, 16);
  const key = await crypto.subtle.importKey("raw", keyBytes, { name: "AES-CBC" }, false, ["encrypt"]);
  const cipher = await crypto.subtle.encrypt({ name: "AES-CBC", iv: keyBytes }, key, encoder.encode(text));
  return bytesToBase64(new Uint8Array(cipher));
}

function bytesToBase64(bytes) {
  let binary = "";
  bytes.forEach((value) => {
    binary += String.fromCharCode(value);
  });
  return btoa(binary);
}

async function report(success, message) {
  await chrome.storage.local.set({
    lastResult: {
      success,
      message,
      at: new Date().toISOString()
    }
  });
  await chrome.action.setBadgeBackgroundColor({ color: success ? "#059669" : "#DC2626" });
  await chrome.action.setBadgeText({ text: success ? "OK" : "!" });
  setTimeout(() => chrome.action.setBadgeText({ text: "" }), 4000);
}
