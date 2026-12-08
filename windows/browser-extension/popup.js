const API_BASE = "http://127.0.0.1:17801";
const CNL_URL = "http://127.0.0.1:9666/";
const VIDEO_TOGGLE_KEY = "siphonVideoBtnHidden";

// D8/E7：所有界面文案走扩展 locale（51 种，缺失键回退到 en）。
function t(key, ...args) {
  return chrome.i18n.getMessage(key, args.map((value) => String(value))) || key;
}

const tokenInput = document.getElementById("token");
const passwordInput = document.getElementById("password");
const statusText = document.getElementById("status");
const batchProgress = document.getElementById("batch-progress");
const videoToggle = document.getElementById("video-toggle");

(async function restore() {
  const settings = await chrome.storage.local.get({
    token: "",
    password: "",
    lastResult: null,
    batchState: null,
    [VIDEO_TOGGLE_KEY]: false
  });
  tokenInput.value = settings.token || "";
  passwordInput.value = settings.password || "";
  if (settings.lastResult) {
    showStatus(settings.lastResult.success, settings.lastResult.message);
  }
  // 注意：键值 true 表示「隐藏浮钮」，复选框语义相反。
  videoToggle.checked = !settings[VIDEO_TOGGLE_KEY];
  renderBatchState(settings.batchState);
})();

videoToggle.addEventListener("change", async () => {
  await chrome.storage.local.set({ [VIDEO_TOGGLE_KEY]: !videoToggle.checked });
});

// 批量队列状态由 background 写入 storage.local.batchState，弹窗实时显示。
chrome.storage.onChanged.addListener((changes) => {
  if (changes.batchState) {
    renderBatchState(changes.batchState.newValue);
  }
  if (changes.lastResult) {
    const value = changes.lastResult.newValue;
    if (value) {
      showStatus(value.success, value.message);
    }
  }
});

function renderBatchState(state) {
  if (!state || (!state.running && state.done + state.failed === 0)) {
    batchProgress.style.display = "none";
    batchProgress.textContent = "";
    return;
  }
  if (!state.running) {
    batchProgress.style.display = "none";
    return;
  }
  batchProgress.style.display = "block";
  batchProgress.textContent = t(
    "win_batchProgress",
    state.done,
    state.total,
    state.failed,
    state.active,
    state.pending
  );
}

document.getElementById("save").addEventListener("click", async () => {
  await chrome.storage.local.set({
    token: tokenInput.value.trim(),
    password: passwordInput.value
  });
  showStatus(true, t("win_saved"));
});

document.getElementById("send-page").addEventListener("click", async () => {
  const tab = await activeTab();
  await sendViaApi([tab.url]);
});

document.getElementById("send-links").addEventListener("click", async () => {
  const links = await collectLinks();
  // 批量通道走 background 的 4 路限流队列，弹窗只展示进度。
  showStatus(true, t("win_batchQueued", links.length));
  chrome.runtime.sendMessage({ type: "siphon-batch", urls: links }, () => {});
});

document.getElementById("send-cnl").addEventListener("click", async () => {
  await sendViaCnl(await collectLinks());
});

async function activeTab() {
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  return tab;
}

async function collectLinks() {
  const tab = await activeTab();
  const results = await chrome.scripting.executeScript({
    target: { tabId: tab.id },
    func: () => Array.from(document.querySelectorAll("a[href]"))
      .map((anchor) => anchor.href)
      .filter((href) => /^(https?|ftp):\/\//i.test(href))
  });
  const links = (results && results[0] && results[0].result) || [];
  const unique = Array.from(new Set(links));
  if (unique.length === 0) {
    throw new Error(t("win_noLinks"));
  }
  return unique;
}

async function sendViaApi(urls) {
  try {
    const token = tokenInput.value.trim();
    if (!token) {
      throw new Error(t("win_needToken"));
    }
    const response = await fetch(`${API_BASE}/add`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "Authorization": `Bearer ${token}`
      },
      body: JSON.stringify({ urls: Array.from(new Set(urls.filter(Boolean))) })
    });
    const payload = await response.json();
    if (!response.ok || !payload.ok) {
      throw new Error(payload.error || `HTTP ${response.status}`);
    }
    showStatus(true, t("win_sentCount", payload.count || urls.length));
  } catch (error) {
    showStatus(false, error.message);
  }
}

async function sendViaCnl(urls) {
  try {
    const password = passwordInput.value;
    if (!password) {
      throw new Error(t("win_needPassword"));
    }
    const plaintext = "urls=" + encodeURIComponent(Array.from(new Set(urls)).join("\n"));
    const encrypted = await encrypt(plaintext, password);
    const response = await fetch(CNL_URL, {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
      body: "data=" + encodeURIComponent(encrypted)
    });
    const payload = await response.json();
    if (!response.ok || !payload.ok) {
      throw new Error(payload.error || `HTTP ${response.status}`);
    }
    showStatus(true, t("win_cnlSentCount", payload.added));
  } catch (error) {
    showStatus(false, error.message);
  }
}

async function encrypt(text, password) {
  const encoder = new TextEncoder();
  const digest = await crypto.subtle.digest("SHA-256", encoder.encode(password));
  const keyBytes = new Uint8Array(digest).slice(0, 16);
  const key = await crypto.subtle.importKey("raw", keyBytes, { name: "AES-CBC" }, false, ["encrypt"]);
  const cipher = await crypto.subtle.encrypt({ name: "AES-CBC", iv: keyBytes }, key, encoder.encode(text));
  const bytes = new Uint8Array(cipher);
  let binary = "";
  bytes.forEach((value) => {
    binary += String.fromCharCode(value);
  });
  return btoa(binary);
}

function showStatus(success, message) {
  statusText.textContent = message;
  statusText.style.color = success ? "#34d399" : "#f87171";
  chrome.storage.local.set({ lastResult: { success, message, at: new Date().toISOString() } });
}
