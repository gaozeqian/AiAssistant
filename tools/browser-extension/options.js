const DEFAULTS = { enabled: false, port: 47831, token: '' };

const enabledInput = document.getElementById('enabled');
const tokenInput = document.getElementById('token');
const portInput = document.getElementById('port');
const statusLine = document.getElementById('status');

function setStatus(text, ok) {
  statusLine.textContent = text;
  statusLine.className = ok ? 'ok' : 'bad';
}

async function load() {
  const stored = await chrome.storage.local.get(DEFAULTS);
  enabledInput.checked = Boolean(stored.enabled);
  tokenInput.value = stored.token || '';
  portInput.value = stored.port || DEFAULTS.port;
}

async function save() {
  const port = Number(portInput.value) || DEFAULTS.port;
  await chrome.storage.local.set({
    enabled: enabledInput.checked,
    token: tokenInput.value.trim(),
    port
  });
  setStatus('已保存。', true);
}

async function sendTest() {
  const token = tokenInput.value.trim();
  const port = Number(portInput.value) || DEFAULTS.port;
  if (!token) {
    setStatus('请先填入访问令牌。', false);
    return;
  }

  try {
    const response = await fetch(`http://127.0.0.1:${port}/ingest/browser-tab`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Authorization: `Bearer ${token}`
      },
      body: JSON.stringify({
        url: 'https://example.com/aiassistant-connection-test',
        title: 'AiAssistant 连接测试',
        browser: 'chrome',
        incognito: false,
        audible: false
      })
    });

    const payload = await response.json().catch(() => ({}));
    if (response.ok && payload.stored) {
      setStatus('连接成功，AiAssistant 已收到测试标签页。', true);
    } else if (response.status === 401) {
      setStatus('令牌无效：请在 AiAssistant 中重新复制。', false);
    } else if (response.status === 403) {
      setStatus('已被拒绝：请确认 AiAssistant 已开启本地端点，且未禁用标签页采集。', false);
    } else {
      setStatus(`未写入（${payload.reason || response.status}）。`, false);
    }
  } catch {
    setStatus('无法连接 127.0.0.1：请确认 AiAssistant 正在运行。', false);
  }
}

document.getElementById('save').addEventListener('click', () => void save());
document.getElementById('test').addEventListener('click', () => void sendTest());
void load();
