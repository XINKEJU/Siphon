// 视频浮钮 content script（D7）：
// - 检测页面中的 <video> 元素，在视频角落显示一个可拖拽的小浮钮；
// - 点击浮钮后把视频 src（不可用时回退到页面 URL）发给 background，
//   由 background 复用既有的本地 API 发送逻辑与令牌存储；
// - 浮钮可关闭，关闭偏好保存在 chrome.storage.local（siphonVideoBtnHidden），
//   可在扩展弹窗（popup）中重新开启。
(() => {
  if (window.__siphonVideoBtnLoaded) {
    return;
  }
  window.__siphonVideoBtnLoaded = true;

  const HIDDEN_KEY = "siphonVideoBtnHidden";
  const BTN_ID = "siphon-video-float";
  let hidden = false;

  function t(key, ...args) {
    try {
      return chrome.i18n.getMessage(key, args.map((v) => String(v))) || key;
    } catch (e) {
      return key;
    }
  }

  chrome.storage.local.get({ [HIDDEN_KEY]: false }, (settings) => {
    hidden = !!settings[HIDDEN_KEY];
    if (!hidden) {
      scan();
    }
  });

  chrome.storage.onChanged.addListener((changes) => {
    if (HIDDEN_KEY in changes) {
      hidden = !!changes[HIDDEN_KEY].newValue;
      if (hidden) {
        removeButton();
      } else {
        scan();
      }
    }
  });

  // SPA / 动态插入 <video> 的站点：MutationObserver + 低频兜底轮询。
  const observer = new MutationObserver(() => {
    if (!hidden && document.querySelector("video")) {
      scan();
    }
  });

  function start() {
    observer.observe(document.documentElement, { childList: true, subtree: true });
    setInterval(() => {
      if (!hidden && document.querySelector("video") && !document.getElementById(BTN_ID)) {
        scan();
      }
    }, 3000);
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", start);
  } else {
    start();
  }

  function scan() {
    if (hidden || document.getElementById(BTN_ID)) {
      return;
    }
    const video = document.querySelector("video");
    if (!video) {
      return;
    }
    placeNear(video);
  }

  function placeNear(video) {
    const host = document.createElement("div");
    host.id = BTN_ID;
    host.style.cssText =
      "all:initial; position:fixed; z-index:2147483647; top:12px; right:12px;";

    const shadow = host.attachShadow({ mode: "closed" });
    const style = document.createElement("style");
    style.textContent = `
      .wrap { display:flex; align-items:center; gap:4px;
        font: 12px/1.4 system-ui, sans-serif; user-select:none; }
      .main { width:34px; height:34px; border-radius:50%;
        background:rgba(37,99,235,.92); color:#fff; border:none;
        font-size:17px; cursor:pointer; display:flex; align-items:center;
        justify-content:center; box-shadow:0 2px 8px rgba(0,0,0,.45); }
      .main:hover { filter:brightness(1.12); }
      .close { width:16px; height:16px; border-radius:50%;
        background:rgba(0,0,0,.55); color:#fff; border:none; font-size:10px;
        cursor:pointer; display:flex; align-items:center; justify-content:center; }
      .toast { margin-top:6px; max-width:260px; padding:4px 8px; border-radius:6px;
        background:rgba(15,23,42,.9); color:#fff; font:12px/1.4 system-ui, sans-serif; }
    `;
    const wrap = document.createElement("div");
    wrap.className = "wrap";
    const main = document.createElement("button");
    main.className = "main";
    main.textContent = "\u2B07"; // ⬇
    main.title = t("win_videoBtnTitle");
    const close = document.createElement("button");
    close.className = "close";
    close.textContent = "\u00D7"; // ×
    close.title = t("win_videoBtnClose");
    const toast = document.createElement("div");
    toast.className = "toast";
    toast.style.display = "none";
    wrap.append(main, close);
    shadow.append(style, wrap, toast);

    // 拖拽与点击区分：移动超过阈值视为拖拽。
    let dragging = false;
    let moved = false;
    let offsetX = 0;
    let offsetY = 0;
    const rect = video.getBoundingClientRect();
    if (rect.width > 0) {
      const left = Math.max(8, rect.right - 46);
      const top = Math.max(8, rect.top + 8);
      if (Number.isFinite(left) && Number.isFinite(top)) {
        host.style.left = left + "px";
        host.style.top = top + "px";
        host.style.right = "auto";
      }
    }

    main.addEventListener("mousedown", (e) => {
      dragging = true;
      moved = false;
      offsetX = e.clientX - host.getBoundingClientRect().left;
      offsetY = e.clientY - host.getBoundingClientRect().top;
      e.preventDefault();
    });
    document.addEventListener("mousemove", onMove);
    document.addEventListener("mouseup", onUp);

    function onMove(e) {
      if (!dragging) {
        return;
      }
      const x = Math.max(0, Math.min(window.innerWidth - 40, e.clientX - offsetX));
      const y = Math.max(0, Math.min(window.innerHeight - 40, e.clientY - offsetY));
      if (Math.abs(e.movementX) + Math.abs(e.movementY) > 0 && e.buttons) {
        moved = true;
      }
      host.style.left = x + "px";
      host.style.top = y + "px";
      host.style.right = "auto";
    }

    function onUp() {
      dragging = false;
    }

    main.addEventListener("click", async () => {
      if (moved) {
        moved = false;
        return;
      }
      await sendVideo(video, toast);
    });

    close.addEventListener("click", () => {
      chrome.storage.local.set({ [HIDDEN_KEY]: true });
    });

    (document.body || document.documentElement).appendChild(host);
  }

  function removeButton() {
    const host = document.getElementById(BTN_ID);
    if (host) {
      host.remove();
    }
  }

  function showToast(toast, text) {
    toast.textContent = text;
    toast.style.display = "block";
    setTimeout(() => {
      toast.style.display = "none";
    }, 2500);
  }

  async function sendVideo(video, toast) {
    const src = pickVideoUrl(video);
    try {
      const response = await chrome.runtime.sendMessage({
        type: "siphon-send-video",
        url: src,
        pageUrl: location.href,
        title: document.title || ""
      });
      if (response && response.ok) {
        showToast(toast, t("win_videoSent"));
      } else {
        showToast(toast, describeFailure(response));
      }
    } catch (e) {
      showToast(toast, t("win_videoFail", String(e && e.message)));
    }
  }

  function describeFailure(response) {
    const why = (response && response.why) || "";
    const raw = (response && response.error) || "";
    const localized = chrome.i18n.getMessage("win_videoWhy_" + why);
    if (localized) {
      return localized;
    }
    const friendly = {
      "no-ytdlp": "未安装 yt-dlp",
      "app-outdated": "请更新 Siphon",
      "not-running": "Siphon 未响应",
      "unnamed": "无法识别此视频",
      "unauthorized": "令牌无效"
    };
    return t("win_videoFail", friendly[why] || raw || "发送失败");
  }

  function pickVideoUrl(video) {
    const candidates = [
      video && (video.currentSrc || video.src),
      video && video.querySelector("source") && video.querySelector("source").src
    ].filter(Boolean);
    const direct = candidates.find((u) => /^(https?|ftp):\/\//i.test(u));
    return direct || location.href;
  }
})();
