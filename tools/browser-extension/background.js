// AiAssistant 标签页采集（Manifest V3）。
// 只在用户启用后上报：当前标签页的标题 + 去掉查询串/锚点的 URL。不发截图、不发页面正文、不发 Cookie。

const DEFAULTS = { enabled: false, port: 47831, token: '' };
const MIN_INTERVAL_MS = 3000;

const lastReport = new Map();

async function readSettings() {
  const stored = await chrome.storage.local.get(DEFAULTS);
  return { ...DEFAULTS, ...stored };
}

function detectBrowser() {
  const ua = navigator.userAgent;
  if (/Edg\//.test(ua)) return 'edge';
  if (/Firefox\//.test(ua)) return 'firefox';
  if (/Chrome\//.test(ua)) return 'chrome';
  return 'browser';
}

async function reportTab(tabId, force) {
  const settings = await readSettings();
  if (!settings.enabled || !settings.token) return;

  const now = Date.now();
  if (!force && now - (lastReport.get(tabId) || 0) < MIN_INTERVAL_MS) return;

  // 用户离开键盘/鼠标超过 60 秒时不上报，避免把挂机的标签页算成工作内容。
  try {
    if ((await chrome.idle.queryState(60)) !== 'active') return;
  } catch {
    // idle 不可用时继续上报。
  }

  let tab;
  try {
    tab = await chrome.tabs.get(tabId);
  } catch {
    return;
  }

  if (!tab || !tab.url || !/^https?:/i.test(tab.url)) return;
  if (tab.incognito) return;

  lastReport.set(tabId, now);

  const endpoint = `http://127.0.0.1:${settings.port}/ingest/browser-tab`;
  try {
    await fetch(endpoint, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Authorization: `Bearer ${settings.token}`
      },
      body: JSON.stringify({
        url: tab.url,
        title: tab.title || '',
        browser: detectBrowser(),
        incognito: Boolean(tab.incognito),
        audible: Boolean(tab.audible)
      })
    });
  } catch {
    // AiAssistant 未运行或未开启本地端点；静默失败，不缓存、不重试。
  }
}

chrome.tabs.onActivated.addListener(({ tabId }) => {
  void reportTab(tabId, true);
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo) => {
  if (changeInfo.status === 'complete' || changeInfo.url || changeInfo.title) {
    void reportTab(tabId, false);
  }
});

chrome.runtime.onInstalled.addListener(() => {
  void chrome.runtime.openOptionsPage();
});
