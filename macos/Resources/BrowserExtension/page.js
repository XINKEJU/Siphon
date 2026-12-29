// Runs at document_start on every page.
//
// Two jobs:
//   1. "Keep in browser": holding Option/Alt while clicking a link or media
//      tells the worker to leave the resulting download alone. That decision
//      must be recorded before Chrome starts the download, which is why this
//      listener is in the page and not in the popup.
//   2. Floating "send to Siphon" button over each video, in MDM's style: it
//      follows the video, keeps its own state (sending / sent / failed) and
//      asks the worker for the tab's sniffed HLS/DASH stream.
(() => {
  // Dynamic registration and the one-time injection into already-open tabs
  // can race on the same frame; duplicate listeners would send twice.
  if (window.__siphonPageInjected) return;
  window.__siphonPageInjected = true;
  const api = (typeof browser !== "undefined" && browser.runtime) ? browser : chrome;
  const t = (key, fallback) => {
    try {
      return (api.i18n && api.i18n.getMessage(key)) || fallback;
    } catch (_) {
      return fallback;
    }
  };

  function urlFromEvent(event) {
    const target = event.target;
    if (!target || !target.closest) return "";
    const anchor = target.closest("a[href]");
    if (anchor && /^https?:/i.test(anchor.href)) return anchor.href;
    const media = target.closest("video, audio, img, source");
    if (media) {
      const src = media.currentSrc || media.src || media.getAttribute("src") || "";
      try {
        const url = new URL(src, location.href);
        if (/^https?:/i.test(url.href)) return url.href.split("#")[0];
      } catch (_) {}
    }
    return "";
  }

  function notePass(event) {
    if (!event.altKey) return;            // Option on macOS, Alt elsewhere
    const url = urlFromEvent(event);
    if (!url) return;
    try {
      api.runtime.sendMessage({ type: "browserPass", url });
    } catch (_) {}
  }

  window.addEventListener("mousedown", notePass, true);
  window.addEventListener("auxclick", notePass, true);
  window.addEventListener("click", notePass, true);

  // MARK: - early interception
  //
  // Known file links are taken before the browser issues the request. Some
  // download URLs are single-use (signed tokens), so letting Chrome fetch the
  // file first and cancelling afterwards would burn the link. If Siphon does
  // not take it, the page navigates so the browser downloads as usual.

  const EARLY_PATH_RE = new RegExp(
    "\\.(zip|rar|7z|tar|gz|bz2|xz|tgz|tbz2|lz|lzma|pdf|doc|docx|xls|xlsx|ppt|pptx"
    + "|odt|ods|odp|rtf|epub|mobi|azw|azw3|djvu|exe|msi|dmg|pkg|deb|rpm|apk|ipa"
    + "|appimage|iso|img|vmdk|vdi|vhd|torrent)$", "i");

  function earlyTarget(event) {
    if (!event.isTrusted || event.defaultPrevented || event.button !== 0) return null;
    if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return null;
    const target = event.target;
    const anchor = target && target.closest ? target.closest("a[href]") : null;
    if (!anchor) return null;
    const raw = anchor.href;
    if (!/^https?:/i.test(raw)) return null;
    let parsed;
    try { parsed = new URL(raw); } catch (_) { return null; }
    if (!EARLY_PATH_RE.test(parsed.pathname)) return null;
    return {
      url: raw,
      blank: (anchor.getAttribute("target") || "").toLowerCase() === "_blank",
    };
  }

  function restoreNavigation(hit) {
    try {
      if (hit.blank) {
        const opened = window.open(hit.url, "_blank", "noopener");
        if (opened) return;
      }
      location.assign(hit.url);
    } catch (_) {
      try { location.href = hit.url; } catch (_) {}
    }
  }

  // MARK: - page toast
  //
  // The early-click hand-off can take a moment while Siphon starts. A small
  // non-blocking toast tells the user the click was not ignored, and doubles
  // as the "not taken over" notice when the browser gets the file instead.

  let toastHost = null;
  let toastBox = null;
  let toastTimer = 0;
  let earlyBusy = false;

  function ensureToast() {
    if (toastHost && toastHost.isConnected) return;
    toastHost = document.createElement("div");
    toastHost.id = "siphon-toast";
    toastHost.style.cssText =
      "position:fixed;right:16px;bottom:16px;z-index:2147483647;pointer-events:none;";
    const root = toastHost.attachShadow({ mode: "closed" });
    const style = document.createElement("style");
    style.textContent = `
      .box {
        max-width: 320px;
        padding: 8px 12px;
        border-radius: 8px;
        background: rgba(28, 28, 30, 0.94);
        color: #fff;
        font: 500 12px/1.4 -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
        box-shadow: 0 4px 16px rgba(0, 0, 0, 0.3);
        opacity: 0;
        transform: translateY(4px);
        transition: opacity 0.16s ease, transform 0.16s ease;
      }
      .box[data-tone="ok"] { background: #2f9e63; }
      .box[data-tone="fail"] { background: #cf443b; }
      .box.show { opacity: 1; transform: none; }
    `;
    toastBox = document.createElement("div");
    toastBox.className = "box";
    root.appendChild(style);
    root.appendChild(toastBox);
    (document.body || document.documentElement).appendChild(toastHost);
  }

  function showToast(text, tone = "busy", hold = 0) {
    ensureToast();
    toastBox.textContent = text;
    toastBox.dataset.tone = tone;
    toastBox.classList.add("show");
    if (toastTimer) { clearTimeout(toastTimer); toastTimer = 0; }
    if (hold > 0) {
      toastTimer = setTimeout(() => {
        toastTimer = 0;
        toastBox.classList.remove("show");
      }, hold);
    }
  }

  window.addEventListener("click", async event => {
    const hit = earlyTarget(event);
    if (!hit) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    if (earlyBusy) return;               // a hand-off is already in flight
    earlyBusy = true;
    showToast(t("page_toastSending", "正在发送到 Siphon…"));
    let reply = null;
    try {
      reply = await api.runtime.sendMessage({
        type: "earlyClick",
        url: hit.url,
        referrer: location.href,
      });
    } catch (_) {}
    earlyBusy = false;
    if (reply && reply.ok) {
      showToast(t("page_toastSent", "已发送到 Siphon"), "ok", 1600);
      return;                            // Siphon accepted; the browser stays put.
    }
    showToast(t("page_toastNoResponse", "Siphon 未响应，已交给浏览器"), "fail", 1800);
    restoreNavigation(hit);
  }, true);

  // MARK: - floating video button

  const BUTTON_ID = "siphon-video-button";
  const MIN_WIDTH = 220;
  const MIN_HEIGHT = 120;
  const IDLE_LABEL = t("page_btnIdle", "发送到 Siphon");

  const entries = new Map();   // video → { host, button, state, timer }
  // A Set (not a WeakSet) so the button can be removed and re-added when the
  // user flips the app's "videoLookup" rule without reloading the page.
  const marked = new Set();
  let positionFrame = 0;
  let scanFrame = 0;
  let ticker = 0;
  // BrowserCaptureRules.videoLookup, delivered in the cached `rules` reply.
  // Defaults to true so the button works before the first rules refresh.
  let videoLookupEnabled = true;
  let lookupStarted = false;

  function videoSource(video) {
    const direct = video.currentSrc || video.src
      || (video.querySelector && video.querySelector("source")
        ? video.querySelector("source").src : "");
    return /^https?:/i.test(direct || "") ? direct.split("#")[0] : "";
  }

  // The address the app looks the video up by — the video's own page, not the
  // page it happens to be played on. A player that plays from a blob: has no
  // source address at all, so the page is the only thing yt-dlp can read; and a
  // YouTube home, search, channel or playlist page carries a list in its
  // address, which yt-dlp would take as "download the whole feed" instead of
  // the one video the button is over. The player itself is asked in the
  // background (its API lives in the page's own world) and this is the
  // fallback for what the DOM names.
  function videoPage(video) {
    const watch = id =>
      /^[\w-]+$/.test(id || "") ? `https://www.youtube.com/watch?v=${id}` : null;
    try {
      const url = new URL(location.href);
      const name = url.hostname.replace(/^(www|m|music)\./, "");
      if (name === "youtu.be") {
        const id = url.pathname.split("/")[1];
        if (watch(id)) return `https://youtu.be/${id}`;
      }
      if (name === "youtube.com" || name === "youtube-nocookie.com") {
        if (url.pathname.startsWith("/embed/")) {
          const id = watch(url.pathname.split("/")[2]);
          if (id) return id;
        }
        const [, kind, pathId] = url.pathname.split("/");
        if (kind === "shorts" || kind === "live") {
          const id = watch(pathId);
          if (id) return id;
        }
        if (url.pathname.startsWith("/watch")) {
          const own = watch(url.searchParams.get("v"))
            || watch(document.querySelector("ytd-watch-flexy")?.getAttribute("video-id"))
            || watch(document.querySelector("#movie_player")?.getAttribute("video-id"));
          if (own) return own;
        }
        // A player inside the card it belongs to (a feed, a search, a
        // playlist): the card links to the video. Only a container that names
        // exactly one video counts — walking on would find another card's link.
        for (let node = video, i = 0; node && i < 12; i += 1, node = node.parentElement) {
          const ids = new Set();
          for (const a of node.querySelectorAll?.('a[href*="/watch?"], a[href*="youtu.be/"]') || []) {
            const link = new URL(a.href, location.href);
            const id = link.hostname.endsWith("youtu.be")
              ? link.pathname.split("/")[1]
              : link.searchParams.get("v");
            if (watch(id)) ids.add(id);
          }
          if (ids.size === 1) return watch([...ids][0]);
          if (ids.size > 1) break;
        }
        // A page that plays a video and names none: not the video's page.
        return "";
      }
    } catch (_) {
      // Not an address this page can reason about: its own follows.
    }
    return location.href;
  }

  function videoTitle() {
    const og = document.querySelector('meta[property="og:title"]')?.content || "";
    return (og || document.title || "").trim().slice(0, 300);
  }

  function isCandidate(video) {
    if (!video || !(video instanceof HTMLVideoElement)) return false;
    if (videoSource(video)) return true;
    if (video.readyState > 0) return true;
    return !!(video.querySelector && video.querySelector("source"));
  }

  function setState(entry, state, label) {
    entry.state = state;
    entry.button.dataset.state = state;
    entry.button.textContent = label;
    if (entry.timer) { clearTimeout(entry.timer); entry.timer = 0; }
    if (state === "sent" || state === "failed") {
      entry.timer = setTimeout(() => {
        entry.timer = 0;
        setState(entry, "idle", IDLE_LABEL);
      }, 2200);
    }
  }

  /// EME media cannot be fetched by a downloader; say so instead of letting
  /// the click fail with a generic "未找到媒体".
  function markDrm(entry) {
    if (!entry || entry.state === "drm") return;
    if (entry.timer) { clearTimeout(entry.timer); entry.timer = 0; }
    entry.state = "drm";
    entry.button.dataset.state = "drm";
    entry.button.textContent = t("page_btnDrm", "受 DRM 保护");
    entry.button.title = t("page_btnDrmTitle", "受 DRM 保护的视频无法下载");
    entry.button.disabled = true;
  }

  function createEntry(video) {
    const host = document.createElement("div");
    host.id = BUTTON_ID;
    host.style.cssText = "position:fixed;z-index:2147483647;display:none;pointer-events:auto;"
      + "transform:translateX(-100%);";
    const root = host.attachShadow({ mode: "closed" });
    const style = document.createElement("style");
    style.textContent = `
      button {
        all: unset;
        box-sizing: border-box;
        display: inline-flex;
        align-items: center;
        gap: 6px;
        padding: 7px 12px;
        border-radius: 999px;
        background: #3f7df6;
        color: #fff;
        font: 600 12px/1 -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
        white-space: nowrap;
        cursor: pointer;
        box-shadow: 0 2px 8px rgba(0, 0, 0, 0.28);
        transition: background 0.15s ease;
      }
      button:hover { background: #3468d8; }
      button[data-state="sent"] { background: #2f9e63; }
      button[data-state="failed"] { background: #cf443b; }
      button[data-state="drm"] { background: #8a929b; cursor: not-allowed; }
    `;
    const button = document.createElement("button");
    button.type = "button";
    button.textContent = IDLE_LABEL;
    button.title = t("page_btnTitle", "把此视频的媒体流发送到 Siphon")
      + " · " + t("page_btnMediaHint", "右键查看本页全部媒体");
    button.dataset.state = "idle";
    button.addEventListener("contextmenu", event => {
      event.preventDefault();
      event.stopPropagation();
      try { api.runtime.sendMessage({ type: "openMediaPanel" }); } catch (_) {}
    });
    root.appendChild(style);
    root.appendChild(button);
    // Options → General → Download panels: the app's scale for the button.
    try {
      const stored = api.storage && api.storage.local;
      if (stored) {
        stored.get("rules").then(result => {
          const scale = Number(result && result.rules && result.rules.panelSize);
          if (scale >= 0.7 && scale <= 1.6) {
            button.style.transform = `scale(${scale})`;
            button.style.transformOrigin = "right center";
          }
        }).catch(() => {});
      }
    } catch (_) {}

    const entry = { host, button, state: "idle", timer: 0 };
    const stop = event => event.stopPropagation();
    button.addEventListener("mousedown", stop);
    button.addEventListener("auxclick", stop);
    button.addEventListener("click", async event => {
      event.preventDefault();
      event.stopPropagation();
      if (entry.state === "sending") return;
      setState(entry, "sending", t("page_btnSending", "发送中…"));
      // The middle of the video: where the background asks the page's own
      // player what it plays (a feed's previews share one <video>).
      const box = video.getBoundingClientRect();
      let reply = null;
      let sendError = "";
      try {
        reply = await api.runtime.sendMessage({
          type: "pageMedia",
          pageUrl: location.href,
          url: videoPage(video),
          src: videoSource(video),
          title: videoTitle(),
          at: { x: box.left + box.width / 2, y: box.top + box.height / 2 },
        });
      } catch (error) {
        sendError = String((error && error.message) || error || "");
      }
      if (reply && reply.ok) {
        setState(entry, "sent", t("page_btnSent", "已发送"));
      } else {
        // The reason decides the message: "nothing to download here", "yt-dlp is
        // missing", "the app is unreachable" and "the app is outdated" are four
        // problems with four different fixes. A tab that was open before an
        // extension update still runs the old script and throws instead of
        // getting an answer — that one needs a reload, not a retry.
        const why = (reply && reply.why) || "";
        const detail = (reply && reply.error) || sendError;
        const stale = /context invalidated|extension context|message port closed/i
          .test(sendError);
        const label = stale ? t("page_btnReload", "请刷新页面")
          : why === "no-ytdlp" ? t("page_btnNoYtdlp", "未安装 yt-dlp")
          : why === "app-outdated" ? t("page_btnAppOutdated", "请更新 Siphon")
          : why === "not-running" ? t("page_btnNotRunning", "Siphon 未响应")
          : why === "unnamed" ? t("page_btnUnnamed", "无法识别此视频")
          : (reply && reply.status === 401) ? t("page_btnToken", "令牌无效")
          : (detail || reply) ? t("page_btnFailed", "发送失败")
          : t("page_btnNoMedia", "未找到媒体");
        setState(entry, "failed", label);
        // Hovering says what the app or the gateway actually answered.
        entry.button.title = detail
          || t("page_btnTitle", "把此视频的媒体流发送到 Siphon");
      }
    });

    (document.body || document.documentElement).appendChild(host);
    entries.set(video, entry);
    marked.add(video);
    ensureTicker();
    return entry;
  }

  function attach(video) {
    if (!videoLookupEnabled || !isCandidate(video) || marked.has(video)) return;
    createEntry(video);
    if (video.mediaKeys) markDrm(entries.get(video));
    schedulePosition();
  }

  function scan() {
    if (!videoLookupEnabled) return;
    for (const video of document.querySelectorAll("video")) attach(video);
  }

  function scheduleScan() {
    if (scanFrame) return;
    scanFrame = requestAnimationFrame(() => {
      scanFrame = 0;
      scan();
    });
  }

  function schedulePosition() {
    if (positionFrame) return;
    positionFrame = requestAnimationFrame(() => {
      positionFrame = 0;
      positionAll();
    });
  }

  function positionAll() {
    const fullscreen = document.fullscreenElement;
    for (const [video, entry] of entries) {
      if (!video.isConnected) {
        entry.host.remove();
        entries.delete(video);
        marked.delete(video);
        continue;
      }
      const rect = video.getBoundingClientRect();
      const visible = rect.width >= MIN_WIDTH && rect.height >= MIN_HEIGHT
        && rect.bottom > 0 && rect.top < window.innerHeight
        && rect.right > 0 && rect.left < window.innerWidth
        && fullscreen !== video;
      if (!visible) {
        entry.host.style.display = "none";
        continue;
      }
      entry.host.style.display = "block";
      entry.host.style.left = Math.round(rect.right - 12) + "px";
      entry.host.style.top = Math.round(rect.top + 12) + "px";
    }
  }

  // A fullscreen container hides anything left in <body>; re-parent the
  // buttons into it. Fullscreen on the <video> itself cannot host overlays,
  // so the button stays hidden there.
  function rehost() {
    const target = document.fullscreenElement;
    for (const [video, entry] of entries) {
      const parent = target && target !== video && target.contains(video)
        ? target : (document.body || document.documentElement);
      if (entry.host.parentNode !== parent) parent.appendChild(entry.host);
    }
    schedulePosition();
  }

  function ensureTicker() {
    if (ticker) return;
    ticker = setInterval(() => {
      if (!entries.size) {
        clearInterval(ticker);
        ticker = 0;
        return;
      }
      scan();
      positionAll();
    }, 800);
  }

  /// Turn the floating button on/off at runtime. Removing the hosts and
  /// clearing `marked` lets the very same videos be re-attached when the rule
  /// is switched back on, without a page reload.
  function setVideoLookup(enabled) {
    if (enabled === videoLookupEnabled) return;
    videoLookupEnabled = enabled;
    if (!enabled) {
      for (const [, entry] of entries) entry.host.remove();
      entries.clear();
      marked.clear();
      if (ticker) { clearInterval(ticker); ticker = 0; }
      if (scanFrame) { cancelAnimationFrame(scanFrame); scanFrame = 0; }
      if (positionFrame) { cancelAnimationFrame(positionFrame); positionFrame = 0; }
    } else {
      scan();
    }
  }

  function startVideoLookup() {
    if (lookupStarted) return;
    lookupStarted = true;
    if (document.documentElement) {
      new MutationObserver(scheduleScan).observe(document.documentElement, {
        childList: true,
        subtree: true,
      });
    }
    document.addEventListener("play", event => {
      if (event.target instanceof HTMLVideoElement) {
        attach(event.target);
        schedulePosition();
      }
    }, true);
    document.addEventListener("encrypted", event => {
      const video = event.target;
      if (!(video instanceof HTMLVideoElement)) return;
      attach(video);
      markDrm(entries.get(video));
    }, true);
    document.addEventListener("fullscreenchange", rehost);
    window.addEventListener("scroll", schedulePosition, true);
    window.addEventListener("resize", schedulePosition, true);
    scan();
    document.addEventListener("DOMContentLoaded", scan);
  }

  // Read the app's rule before injecting anything, so a disabled button never
  // flashes on page load. The worker caches the hello/rules reply in storage.
  function initVideoLookup() {
    try {
      const stored = api.storage && api.storage.local;
      if (stored) {
        stored.get("rules").then(result => {
          const r = result && result.rules;
          videoLookupEnabled = !(r && r.videoLookup === false);
          startVideoLookup();
        }).catch(() => startVideoLookup());
      } else {
        startVideoLookup();
      }
    } catch (_) {
      startVideoLookup();
    }
  }
  initVideoLookup();

  // Live toggle: the app pushes new rules via refreshRules.
  try {
    api.storage.onChanged.addListener((changes, area) => {
      if (area !== "local" || !changes.rules) return;
      const r = changes.rules.newValue;
      setVideoLookup(!(r && r.videoLookup === false));
    });
  } catch (_) {}
})();