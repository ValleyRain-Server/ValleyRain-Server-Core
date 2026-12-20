// ValleyRain WebUI — vanilla SPA built on UI Moments design tokens and interaction patterns.

/* ------------------------------------------------------------------ helpers */
// Panel-hosted WebUI lives under /i/<id>/; resolve API/wiki URLs against that prefix.
const APP_BASE = (() => {
  const match = location.pathname.match(/^\/i\/[^/]+/);
  return match ? match[0] : '';
})();
const url = (path) => (APP_BASE && String(path).startsWith('/') ? APP_BASE + path : path);

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));

const esc = (value) => String(value ?? '').replace(/[&<>"']/g, (ch) => ({
  '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
}[ch]));

const fmtNum = (value, decimals = 0) => {
  const n = Number(value);
  if (!Number.isFinite(n)) return '—';
  return n.toLocaleString('zh-CN', { minimumFractionDigits: decimals, maximumFractionDigits: decimals });
};

const fmtBytes = (bytes) => {
  const n = Number(bytes) || 0;
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
  if (n < 1024 * 1024 * 1024) return `${(n / 1024 / 1024).toFixed(1)} MB`;
  return `${(n / 1024 / 1024 / 1024).toFixed(2)} GB`;
};

const fmtCompact = (value) => {
  const n = Number(value) || 0;
  if (n >= 1e6) return `${(n / 1e6).toFixed(1)}M`;
  if (n >= 1e3) return `${(n / 1e3).toFixed(1)}K`;
  return String(n);
};

const fmtDuration = (seconds) => {  let s = Math.max(0, Math.floor(Number(seconds) || 0));
  const d = Math.floor(s / 86400); s -= d * 86400;
  const h = Math.floor(s / 3600); s -= h * 3600;
  const m = Math.floor(s / 60); s -= m * 60;
  if (d > 0) return `${d}天 ${h}时 ${m}分`;
  if (h > 0) return `${h}时 ${m}分 ${s}秒`;
  if (m > 0) return `${m}分 ${s}秒`;
  return `${s}秒`;
};

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function saveBlob(blob, filename) {
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement('a');
  anchor.href = url;
  anchor.download = filename || 'download';
  document.body.append(anchor);
  anchor.click();
  anchor.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

class ApiError extends Error {
  constructor(status, message, data) {
    super(message);
    this.status = status;
    this.data = data;
  }
}

const S = {
  token: localStorage.getItem('vr.token') || localStorage.getItem('vr.panel.token') || '',
  page: 'dashboard',
  overview: null,
  access: null,
  frp: null,
  frpText: '',
  sakuraPanel: null,
  config: null,
  configGroup: '',
  configQuery: '',
  manageTab: 'players',
  settingsTab: 'frp',
  backups: null,
  timer: null,
  logSince: 0,
  logLevel: 'debug',
  logCategory: '',
  logAuto: true,
  logTimer: null,
  logSource: '',
  logFilePath: '',
  historyTimer: null,
  updateResult: null,
  extensionPanels: [],
  extensionIndex: 0,
  extensionTimer: 0,
  pluginsTab: 'list',
  pendingPanelPlugin: '',
  modsTab: 'installed',
  busy: false
};

async function api(path, { method = 'GET', body = null, timeout = 20000 } = {}) {
  const headers = {};
  if (body !== null) headers['Content-Type'] = 'application/json';
  if (S.token) headers['X-Auth-Token'] = S.token;

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeout);

  let response;
  try {
    response = await fetch(url(path), {
      method,
      headers,
      body: body !== null ? JSON.stringify(body) : undefined,
      signal: controller.signal
    });
  } catch (error) {
    clearTimeout(timer);
    throw new ApiError(0, error.name === 'AbortError' ? '请求超时' : '无法连接服务端', null);
  }
  clearTimeout(timer);

  const text = await response.text();
  let data = {};
  if (text) {
    try { data = JSON.parse(text); } catch { data = { raw: text }; }
  }

  if (!response.ok) {
    throw new ApiError(response.status, data.error || data.message || `HTTP ${response.status}`, data);
  }
  return data;
}

function toast(message, kind = 'info', ms = 3200) {
  const node = document.createElement('div');
  node.className = `toast ${kind}`;
  node.textContent = message;
  $('#toasts').appendChild(node);
  requestAnimationFrame(() => node.classList.add('show'));
  setTimeout(() => {
    node.classList.remove('show');
    setTimeout(() => node.remove(), 250);
  }, ms);
}

function setBusy(button, busy) {
  if (!button) return;
  button.disabled = busy;
  button.classList.toggle('is-busy', busy);
}

function setText(id, text) {
  const node = typeof id === 'string' ? $(id) : id;
  if (node) node.textContent = text;
}

function animateNumber(id, target, decimals = 0) {
  const node = typeof id === 'string' ? $(id) : id;
  if (!node) return;
  const to = Number(target) || 0;
  const from = Number(node.dataset.value || '0');
  node.dataset.value = String(to);

  if (matchMedia('(prefers-reduced-motion: reduce)').matches) {
    node.textContent = fmtNum(to, decimals);
    return;
  }

  const start = performance.now();
  const duration = 520;
  const step = (now) => {
    const t = Math.min(1, (now - start) / duration);
    const eased = 1 - Math.pow(1 - t, 3);
    node.textContent = fmtNum(from + (to - from) * eased, decimals);
    if (t < 1) requestAnimationFrame(step);
  };
  requestAnimationFrame(step);
}

function attachHold(button, ms, done) {
  let frame = 0;
  let start = 0;
  let holding = false;

  const reset = () => {
    holding = false;
    cancelAnimationFrame(frame);
    button.style.setProperty('--p', 0);
  };

  const tick = () => {
    if (!holding) return;
    const p = Math.min(1, (performance.now() - start) / ms);
    button.style.setProperty('--p', p);
    if (p >= 1) { reset(); done(); return; }
    frame = requestAnimationFrame(tick);
  };

  button.addEventListener('pointerdown', (event) => {
    if (holding) return;
    event.preventDefault();
    holding = true;
    start = performance.now();
    try { button.setPointerCapture(event.pointerId); } catch { }
    frame = requestAnimationFrame(tick);
  });
  ['pointerup', 'pointercancel', 'pointerleave'].forEach((name) => {
    button.addEventListener(name, () => { if (holding) reset(); });
  });
  button.addEventListener('click', (event) => { if (holding) event.preventDefault(); });
}

function dialog({ title, body, confirm = '确定', cancel = '取消', danger = false, hold = 0, hideCancel = false }) {
  return new Promise((resolve) => {
    const dlg = document.createElement('dialog');
    dlg.className = 'dialog';

    const inner = document.createElement('div');
    inner.className = 'dialog-inner';

    const heading = document.createElement('h3');
    heading.textContent = title;

    const content = document.createElement('div');
    content.className = 'dialog-body';
    content.innerHTML = body || '';

    const actions = document.createElement('div');
    actions.className = 'dialog-actions';

    const cancelBtn = document.createElement('button');
    cancelBtn.className = 'btn ghost';
    cancelBtn.textContent = cancel;

    const okBtn = document.createElement('button');
    okBtn.className = `btn ${danger ? 'danger' : 'primary'}`;
    okBtn.textContent = confirm;

    if (!hideCancel) actions.append(cancelBtn);
    actions.append(okBtn);
    inner.append(heading, content, actions);
    dlg.append(inner);
    document.body.append(dlg);

    let settled = false;
    const finish = (value) => {
      if (settled) return;
      settled = true;
      try { dlg.close(); } catch { }
      dlg.remove();
      resolve(value);
    };

    cancelBtn.addEventListener('click', () => finish(false));
    dlg.addEventListener('cancel', (event) => { event.preventDefault(); finish(false); });
    dlg.addEventListener('click', (event) => { if (event.target === dlg) finish(false); });

    if (hold > 0) {
      okBtn.classList.add('hold');
      okBtn.type = 'button';
      attachHold(okBtn, hold, () => finish(true));
    } else {
      okBtn.addEventListener('click', () => finish(true));
    }

    dlg.showModal();
    if (hold > 0) okBtn.focus();
  });
}

/* ------------------------------------------------------------------ theme + shell */
function applyTheme(theme) {
  document.documentElement.dataset.theme = theme;
  localStorage.setItem('vr.theme', theme);
  const frame = document.getElementById('wiki-frame');
  if (frame?.contentWindow) {
    try { frame.contentWindow.postMessage({ type: 'vr-wiki-theme', theme }, '*'); } catch { /* 忽略跨窗口错误 */ }
  }
}

function initTheme() {
  const saved = localStorage.getItem('vr.theme');
  applyTheme(saved || (matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark'));
  $('#theme-btn')?.addEventListener('click', () => {
    applyTheme(document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark');
  });
}

function initRail() {
  const app = $('#app');
  $$('.nav-item').forEach((btn) => {
    const label = btn.querySelector('span')?.textContent?.trim() || '';
    btn.dataset.label = label;
    btn.title = label;
  });

  if (localStorage.getItem('vr.rail') === '1') app.classList.add('rail');

  $('#rail-btn')?.addEventListener('click', () => {
    app.classList.toggle('rail');
    localStorage.setItem('vr.rail', app.classList.contains('rail') ? '1' : '0');
  });
}

function setConnection(ok) {
  const dot = $('#conn-dot');
  const text = $('#conn-text');
  if (!dot || !text) return;
  dot.classList.toggle('ok', ok);
  dot.classList.toggle('bad', !ok);
  text.textContent = ok ? '已连接' : '连接已断开';
}

const PAGE_LABELS = {
  dashboard: '概览', console: '控制台', logs: '日志', plugins: '插件', mods: 'SMAPI mod',
  editor: '文本编辑器', wiki: 'Wiki', manage: '服务器管理', settings: '设置', about: '关于'
};

function go(page) {
  if (!PAGE_LABELS[page]) page = 'dashboard';
  S.page = page;
  S.configQuery = '';
  stopLogPolling();
  stopHistoryPolling();
  stopExtensionTimer();

  $$('.nav-item').forEach((btn) => btn.classList.toggle('active', btn.dataset.page === page));
  setText('#crumb-page', PAGE_LABELS[page]);
  closeSidebar();

  const view = $('#view');
  view.onclick = null;
  view.innerHTML = '';
  VIEWS[page]?.(view);
}

function openSidebar() {
  $('#sidebar')?.classList.add('open');
  $('#scrim')?.classList.add('show');
}

function closeSidebar() {
  $('#sidebar')?.classList.remove('open');
  $('#scrim')?.classList.remove('show');
}

/* ------------------------------------------------------------------ management + settings shells */
function sectionHeader(title, subtitle, actions, embedded) {
  if (embedded) {
    return `<div class="section-bar"><span class="card-title">${esc(title)}</span><div class="page-actions">${actions || ''}</div></div>`;
  }
  return `<div class="page-head"><div><h2>${esc(title)}</h2>${subtitle ? `<p>${esc(subtitle)}</p>` : ''}</div><div class="page-actions">${actions || ''}</div></div>`;
}

const MANAGE_TABS = [
  ['players', '玩家'],
  ['access', '访问控制'],
  ['world', '世界'],
  ['backups', '备份'],
  ['config', '游戏配置']
];

const SETTINGS_TABS = [
  ['frp', '樱花 FRP'],
  ['network', '网络与远程'],
  ['diagnostics', '诊断与更新'],
  ['interface', '界面与日志'],
  ['plugins', '插件系统'],
  ['access', '访问与备份']
];

const SETTINGS_GROUPS = {
  network: ['网络', '远程控制'],
  diagnostics: ['诊断', '更新', '维护'],
  interface: ['界面与日志'],
  plugins: ['插件配置'],
  access: ['访问控制', '备份']
};

function openManageTab(tab) {
  S.manageTab = tab;
  if (S.page === 'manage') renderManagePanel();
  else go('manage');
}

function openSettingsTab(tab) {
  S.settingsTab = tab;
  if (S.page === 'settings') renderSettingsPanel();
  else go('settings');
}

function renderManageTabs() {
  const tabs = $('#manage-tabs');
  if (!tabs) return;
  tabs.innerHTML = MANAGE_TABS.map(([id, label]) =>
    `<button class="tab ${id === S.manageTab ? 'active' : ''}" data-tab="${id}">${esc(label)}</button>`).join('');
}

function renderManagePanel() {
  renderManageTabs();
  const panel = $('#manage-panel');
  if (!panel) return;
  panel.onclick = null;
  panel.innerHTML = '';

  switch (S.manageTab) {
    case 'access': viewAccess(panel, true); break;
    case 'world': viewWorld(panel, true); break;
    case 'backups': viewBackups(panel, true); break;
    case 'config': viewGameConfig(panel); break;
    default: viewPlayers(panel, true); break;
  }
}

function viewManage(root) {
  root.innerHTML = `
    <div class="page-head"><div><h2>服务器管理</h2><p>玩家、访问控制、世界、备份与游戏配置</p></div></div>
    <div class="tabs" id="manage-tabs"></div>
    <div class="tab-panel" id="manage-panel"></div>`;

  $('#manage-tabs').addEventListener('click', (event) => {
    const tab = event.target.closest('button[data-tab]');
    if (!tab) return;
    S.manageTab = tab.dataset.tab;
    renderManagePanel();
  });

  renderManagePanel();
}

function renderSettingsTabs() {
  const tabs = $('#settings-tabs');
  if (!tabs) return;
  tabs.innerHTML = SETTINGS_TABS.map(([id, label]) =>
    `<button class="tab ${id === S.settingsTab ? 'active' : ''}" data-tab="${id}">${esc(label)}</button>`).join('');
}

function renderSettingsPanel() {
  renderSettingsTabs();
  const panel = $('#settings-panel');
  if (!panel) return;
  panel.onclick = null;
  panel.innerHTML = '';

  if (S.settingsTab === 'frp') {
    viewFrp(panel, true);
    return;
  }

  if (S.settingsTab === 'diagnostics') {
    viewDiagnostics(panel);
    return;
  }

  renderConfigStack(panel, SETTINGS_GROUPS[S.settingsTab] || []);
}

function viewDiagnostics(panel) {
  panel.innerHTML = `
    <div class="card" style="margin-bottom:14px">
      <div class="card-head"><span class="card-title">配置导入导出</span><span class="card-sub">导出会脱敏 Token / 访问密钥</span></div>
      <div class="row-inline">
        <button class="btn" id="cfg-export">导出配置</button>
        <button class="btn" id="cfg-import">导入配置</button>
        <button class="btn danger" id="cfg-reset">恢复默认</button>
        <input type="file" id="cfg-file" accept=".json,application/json" hidden>
      </div>
      <div class="hint" id="cfg-hint">导入前会自动备份当前 config.json。</div>
    </div>

    <div class="card" style="margin-bottom:14px">
      <div class="card-head"><span class="card-title">磁盘占用</span><span class="card-sub" id="storage-free">—</span></div>
      <div id="storage-list" class="mini-list"><div class="empty">载入中…</div></div>
      <div class="row-inline" style="margin-top:10px">
        <button class="btn" id="storage-logs">清理 30 天前日志</button>
        <button class="btn" id="storage-backups">清理 30 天前备份</button>
      </div>
    </div>

    <div class="card" style="margin-bottom:14px">
      <div class="card-head"><span class="card-title">版本更新</span><span class="card-sub" id="update-current">—</span></div>
      <div class="hint" id="update-body">载入中…</div>
      <div class="row-inline" style="margin-top:12px">
        <button class="btn primary" id="update-check">检查更新</button>
        <button class="btn" id="update-download" hidden>下载更新包</button>
        <a class="btn" id="update-link" hidden target="_blank" rel="noreferrer">下载页面</a>
      </div>
    </div>
    <div id="update-config"></div>`;

  $('#update-check').addEventListener('click', (event) => checkUpdate(event.currentTarget));
  $('#update-download').addEventListener('click', (event) => downloadUpdate(event.currentTarget));
  $('#cfg-export').addEventListener('click', () => exportConfig());
  $('#cfg-import').addEventListener('click', () => $('#cfg-file').click());
  $('#cfg-file').addEventListener('change', (event) => importConfig(event));
  $('#cfg-reset').addEventListener('click', () => resetConfig());
  $('#storage-logs').addEventListener('click', (event) => cleanupStorage('logs', event.currentTarget));
  $('#storage-backups').addEventListener('click', (event) => cleanupStorage('backups', event.currentTarget));

  loadUpdateStatus();
  loadStorage();
  renderConfigStack($('#update-config'), ['诊断', '更新', '维护']);
}

async function exportConfig() {
  try {
    const data = await api('/api/config/export');
    saveBlob(new Blob([data.json], { type: 'application/json' }), 'valleyrain-config.json');
    toast('配置已导出', 'success');
  } catch (error) {
    toast(error.message, 'error');
  }
}

async function importConfig(event) {
  const file = event.target.files?.[0];
  event.target.value = '';
  if (!file) return;

  const text = await file.text();
  const ok = await dialog({
    title: '导入配置',
    body: `将用 <b>${esc(file.name)}</b> 覆盖当前 config.json，并自动备份旧配置。确定继续吗？`,
    confirm: '导入',
    danger: true
  });
  if (!ok) return;

  try {
    const result = await api('/api/config/import', { method: 'POST', body: { json: text }, timeout: 40000 });
    toast(result.message || (result.ok ? '导入完成' : '导入失败'), result.ok ? 'success' : 'error', 6000);
    if (result.ok) {
      S.config = null;
      await refreshOverview();
    }
  } catch (error) {
    toast(error.message, 'error');
  }
}

async function resetConfig() {
  const ok = await dialog({
    title: '恢复默认配置',
    body: '将把 config.json 恢复为内置默认值，并自动备份当前配置。确定继续吗？',
    confirm: '恢复默认',
    danger: true
  });
  if (!ok) return;

  try {
    const result = await api('/api/config/reset', { method: 'POST', body: {}, timeout: 40000 });
    toast(result.message || (result.ok ? '已恢复默认' : '操作失败'), result.ok ? 'success' : 'error', 6000);
    if (result.ok) {
      S.config = null;
      await refreshOverview();
    }
  } catch (error) {
    toast(error.message, 'error');
  }
}

async function loadStorage() {
  const list = $('#storage-list');
  if (!list) return;
  try {
    const data = await api('/api/storage');
    setText('#storage-free', `磁盘可用：${data.freeText}`);
    list.innerHTML = (data.folders || []).map((folder) => `
      <div class="setting">
        <div class="setting-main">
          <div class="setting-label">${esc(folder.name)}</div>
          <div class="setting-hint">${esc(folder.path)}</div>
        </div>
        <div class="setting-control"><span class="mono">${esc(folder.sizeText)}</span><span class="muted">${folder.files} 个文件</span></div>
      </div>`).join('');
  } catch (error) {
    list.innerHTML = `<div class="empty">读取失败：${esc(error.message)}</div>`;
  }
}

async function cleanupStorage(target, button) {
  setBusy(button, true);
  try {
    const result = await api('/api/storage/cleanup', {
      method: 'POST',
      body: { target, days: 30 },
      timeout: 60000
    });
    toast(result.message || result.error || '清理完成', result.ok ? 'success' : 'error', 6000);
    await loadStorage();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function loadUpdateStatus() {
  try {
    renderUpdate(await api('/api/update'));
  } catch (error) {
    setText('#update-body', `读取失败：${error.message}`);
  }
}

function renderUpdate(data) {
  const version = S.overview?.version ? `当前版本 v${S.overview.version}` : '';
  if (version) setText('#update-current', version);

  const body = $('#update-body');
  const link = $('#update-link');
  const download = $('#update-download');
  if (!body) return;
  S.updateResult = data.result || null;

  if (data.checking) {
    body.textContent = '正在检查更新…';
    if (download) download.hidden = true;
    return;
  }

  const result = data.result;
  if (!result) {
    body.textContent = data.enabled
      ? '尚未检查过版本。'
      : '更新检查未启用（需在下方配置 Update.Enabled 与 Update.Repository）。';
    if (link) link.hidden = true;
    if (download) download.hidden = true;
    return;
  }

  if (result.error) {
    body.textContent = `检查失败：${result.error}`;
    if (link) link.hidden = true;
    if (download) download.hidden = true;
    return;
  }

  if (result.updateAvailable) {
    const asset = result.assetName
      ? ` 构建产物：${result.assetName}${result.assetSize ? `（${fmtBytes(result.assetSize)}）` : ''}。`
      : '';
    body.textContent = `发现新版本 ${result.latestVersion}（来源 ${result.source}）。${asset}`;
    if (link && result.url) {
      link.href = result.url;
      link.hidden = false;
    }
    if (download) download.hidden = !result.assetName;
  } else {
    body.textContent = `已是最新版本 ${result.currentVersion}。`;
    if (link) link.hidden = true;
    if (download) download.hidden = true;
  }
}

async function downloadUpdate(button) {
  setBusy(button, true);
  try {
    const result = await api('/api/update/download', {
      method: 'POST',
      body: { name: S.updateResult?.assetName || '' },
      timeout: 660000
    });
    toast(result.message || (result.ok ? '已下载' : '下载失败'), result.ok ? 'success' : 'error', 8000);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function checkUpdate(button) {
  setBusy(button, true);
  try {
    const start = await api('/api/update', { method: 'POST', body: {} });
    if (!start.ok) {
      toast(start.error || '无法检查更新', 'warn', 4500);
      return;
    }

    setText('#update-body', '正在检查更新…');
    for (let i = 0; i < 20; i++) {
      await sleep(1000);
      const data = await api('/api/update');
      if (!data.checking) {
        renderUpdate(data);
        toast('更新检查完成', 'success');
        return;
      }
    }
    toast('检查仍在进行，请稍后刷新', 'warn');
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

function viewSettings(root) {
  root.innerHTML = `
    <div class="page-head"><div><h2>设置</h2><p>樱花 FRP 与非游戏相关的系统设置</p></div></div>
    <div class="tabs" id="settings-tabs"></div>
    <div class="tab-panel" id="settings-panel"></div>`;

  $('#settings-tabs').addEventListener('click', (event) => {
    const tab = event.target.closest('button[data-tab]');
    if (!tab) return;
    S.settingsTab = tab.dataset.tab;
    renderSettingsPanel();
  });

  renderSettingsPanel();
}

function viewGameConfig(panel) {
  renderConfigStack(panel, ['世界与主机', '游戏模拟']);
}

async function ensureConfig() {
  if (S.config) return S.config;
  const data = await api('/api/config');
  S.config = data.groups || [];
  return S.config;
}

async function renderConfigStack(container, groupNames) {
  container.innerHTML = '<div class="loading-block"><div class="spinner"></div></div>';
  try {
    const groups = await ensureConfig();
    container.innerHTML = '';
    let rendered = 0;

    for (const name of groupNames) {
      const group = groups.find((item) => item.group === name);
      if (!group || !group.items.length) continue;

      const card = document.createElement('div');
      card.className = 'card';
      card.style.marginBottom = '14px';

      const head = document.createElement('div');
      head.className = 'card-head';
      head.innerHTML = `<span class="card-title">${esc(name)}</span>`;

      const body = document.createElement('div');
      renderSettingItems(body, group.items);

      card.append(head, body);
      container.appendChild(card);
      rendered++;
    }

    if (!rendered)
      container.innerHTML = '<div class="card"><div class="empty">没有可显示的设置项</div></div>';
  } catch (error) {
    container.innerHTML = '';
    toast(error.message, 'error');
  }
}

function renderSettingItems(container, items) {
  container.innerHTML = items.map((item) => `
    <div class="setting" data-key="${esc(item.key)}">
      <div class="setting-main">
        <div class="setting-key">${esc(item.key)}</div>
        <div class="setting-label">${esc(item.label)} ${item.needsRestart ? '<span class="badge warn">需重启</span>' : ''}</div>
        ${item.hint ? `<div class="setting-hint">${esc(item.hint)}</div>` : ''}
      </div>
      <div class="setting-control">${settingValueInput(item)}</div>
    </div>`).join('');

  container.querySelectorAll('.setting').forEach((row) => {
    const key = row.dataset.key;
    const item = items.find((candidate) => candidate.key === key);
    if (!item) return;

    const checkbox = row.querySelector('input[type="checkbox"]');
    if (checkbox && item.kind === 'toggle') {
      checkbox.addEventListener('change', () => saveSetting(key, checkbox.checked ? 'true' : 'false', row, () => { checkbox.checked = !checkbox.checked; }));
    }

    const seg = row.querySelector('.seg');
    if (seg && item.kind === 'choice') {
      seg.addEventListener('click', (event) => {
        const btn = event.target.closest('.seg-item');
        if (!btn) return;
        saveSetting(key, btn.dataset.value, row, () => renderSettingItems(container, items));
      });
    }

    const input = row.querySelector('input.input');
    if (input && item.kind !== 'toggle') {
      input.addEventListener('change', () => saveSetting(key, input.value, row, () => { input.value = item.value; }));
    }
  });
}

/* ------------------------------------------------------------------ polling */
function startPolling() {
  stopPolling();
  S.timer = setInterval(() => {
    if (!document.hidden) refreshOverview();
  }, 2000);
  refreshOverview();
}

function stopPolling() {
  if (S.timer) clearInterval(S.timer);
  S.timer = null;
}

async function refreshOverview() {
  try {
    const data = await api('/api/overview', { timeout: 8000 });
    S.overview = data;
    setConnection(true);
    updateTopbar(data);
    if (S.page === 'dashboard') updateDashboard(data);
    if (S.page === 'manage' && S.manageTab === 'players') updatePlayersTable(data.players);
    if (S.page === 'manage' && S.manageTab === 'world') updateWorldInfo(data);
  } catch (error) {
    setConnection(false);
    if (error.status === 401) showLogin();
  }
}

function updateTopbar(data) {
  setText('#tb-calendar', data.calendar);
  setText('#tb-players', `${data.playersOnline} / ${data.maxPlayers}`);
  setText('#side-version', `ValleyRain ${data.version}`);
}

/* ------------------------------------------------------------------ dashboard */
function statCard(label, numId, unitId, footId) {
  return `<div class="stat">
    <div class="stat-label">${esc(label)}</div>
    <div class="stat-value"><span class="num" id="${numId}">0</span><span class="unit" id="${unitId}"></span></div>
    <div class="stat-foot" id="${footId}"></div>
  </div>`;
}

function viewDashboard(root) {
  root.innerHTML = `
    <div class="page-head">
      <div>
        <h2>概览</h2>
        <p>实时服务器状态与快捷操作</p>
      </div>
      <div class="page-actions">
        <button class="btn" id="dash-refresh">刷新</button>
        <button class="btn" id="dash-save">保存世界</button>
        <button class="btn primary" id="dash-sleep">结束今天</button>
        <button class="btn" id="dash-restart">重启服务端</button>
        <button class="btn danger" id="dash-stop">停止服务端</button>
      </div>
    </div>

    <div class="card" id="offline-banner" hidden style="margin-bottom:14px">
      <div style="display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap">
        <div>
          <div class="card-title">服务端未启动（离线 WebUI）</div>
          <div class="card-sub">仍可管理配置、mod、插件、日志、存档与备份；启动服务端后自动恢复实时控制。</div>
        </div>
        <button class="btn primary" id="dash-start">启动服务端</button>
      </div>
    </div>

    <div class="grid stat-grid">
      ${statCard('在线玩家', 'st-online', 'st-online-u', 'st-online-f')}
      ${statCard('平均 Tick', 'st-tick', 'st-tick-u', 'st-tick-f')}
      ${statCard('内存占用', 'st-mem', 'st-mem-u', 'st-mem-f')}
      ${statCard('网络吞吐', 'st-net', 'st-net-u', 'st-net-f')}
      ${statCard('运行时长', 'st-uptime', 'st-uptime-u', 'st-uptime-f')}
      ${statCard('版本', 'st-version', 'st-version-u', 'st-version-f')}
    </div>

    <div class="card" style="margin-top:14px">
      <div class="card-head"><span class="card-title">趋势</span><span class="card-sub">最近 1 小时 · 每 10 秒采样</span></div>
      <div class="grid cols-2">
        <div><div class="stat-label">在线玩家</div><div class="spark" id="hist-players">—</div></div>
        <div><div class="stat-label">平均 Tick（ms）</div><div class="spark" id="hist-tick">—</div></div>
        <div><div class="stat-label">内存（MB）</div><div class="spark" id="hist-memory">—</div></div>
        <div><div class="stat-label">网络（KB/s）</div><div class="spark" id="hist-net">—</div></div>
      </div>
    </div>

    <div class="grid cols-2" style="margin-top:14px">
      <div class="card">
        <div class="card-head"><span class="card-title">世界</span><button class="btn sm ghost" id="dash-world">世界页</button></div>
        <dl class="kv">
          <dt>世界名</dt><dd id="w-world">—</dd>
          <dt>日期</dt><dd id="w-calendar">—</dd>
          <dt>季节 / 天数</dt><dd id="w-season">—</dd>
          <dt>时间</dt><dd id="w-time">—</dd>
          <dt>下次维护</dt><dd id="w-maintenance">—</dd>
          <dt>慢 tick</dt><dd id="w-slow">—</dd>
        </dl>
      </div>
      <div class="card">
        <div class="card-head"><span class="card-title">网络</span><span class="card-sub" id="net-speed">—</span></div>
        <dl class="kv">
          <dt>发送</dt><dd id="net-sent">—</dd>
          <dt>接收</dt><dd id="net-recv">—</dd>
          <dt>数据包（发/收）</dt><dd id="net-packets">—</dd>
          <dt>累计流量</dt><dd id="net-bytes">—</dd>
        </dl>
      </div>
    </div>

    <div class="grid cols-2" style="margin-top:14px">
      <div class="card">
        <div class="card-head"><span class="card-title">在线玩家</span><button class="btn sm ghost" id="dash-players-btn">管理</button></div>
        <div id="dash-players" class="mini-list"><div class="empty">载入中…</div></div>
      </div>
      <div class="card">
        <div class="card-head"><span class="card-title">樱花 FRP</span><button class="btn sm ghost" id="dash-frp-btn">打开</button></div>
        <div id="dash-frp"></div>
      </div>
    </div>

    <div class="card" style="margin-top:14px">
      <div class="card-head"><span class="card-title">服务器广播</span><span class="card-sub">以服务器身份发送到游戏内聊天</span></div>
      <form class="row-inline" id="dash-broadcast">
        <input class="input" id="dash-broadcast-input" placeholder="输入要广播的内容">
        <button class="btn primary" type="submit">发送</button>
      </form>
    </div>`;

  $('#dash-start')?.addEventListener('click', (event) => serverAction('start', event.currentTarget));

  $('#dash-refresh').addEventListener('click', async (event) => {
    const btn = event.currentTarget;
    setBusy(btn, true);
    await refreshOverview();
    setBusy(btn, false);
    toast('已刷新', 'success', 1400);
  });

  $('#dash-save').addEventListener('click', (event) => worldAction('save', event.currentTarget));
  $('#dash-sleep').addEventListener('click', async () => {
    const ok = await dialog({
      title: '结束今天',
      body: '将立即让所有在线玩家进入睡眠并推进到下一天，确定继续吗？',
      confirm: '结束今天',
      danger: true
    });
    if (ok) worldAction('sleep');
  });

  $('#dash-world').addEventListener('click', () => openManageTab('world'));
  $('#dash-players-btn').addEventListener('click', () => openManageTab('players'));
  $('#dash-frp-btn').addEventListener('click', () => openSettingsTab('frp'));

  $('#dash-restart').addEventListener('click', async (event) => {
    const ok = await dialog({
      title: '重启服务端',
      body: '将保存世界并重启服务端。无 Watchdog 时会自动拉起新进程。确定继续吗？',
      confirm: '重启',
      danger: true
    });
    if (ok) serverAction('restart', event.currentTarget);
  });

  $('#dash-stop').addEventListener('click', async (event) => {
    const ok = await dialog({
      title: '停止服务端',
      body: '将保存世界、断开玩家并关闭服务端。确定继续吗？',
      confirm: '停止',
      danger: true
    });
    if (ok) serverAction('stop', event.currentTarget);
  });

  $('#dash-broadcast').addEventListener('submit', async (event) => {
    event.preventDefault();
    const input = $('#dash-broadcast-input');
    const message = input.value.trim();
    if (!message) return;
    try {
      await commandAndToast(`say ${message.replace(/["\\]/g, '')}`);
      input.value = '';
    } catch (error) {
      toast(error.message, 'error');
    }
  });

  if (S.overview) updateDashboard(S.overview);
  else refreshOverview();

  loadHistory();
  stopHistoryPolling();
  S.historyTimer = setInterval(() => {
    if (!document.hidden && S.page === 'dashboard') loadHistory();
  }, 10000);
}

function stopHistoryPolling() {
  if (S.historyTimer) clearInterval(S.historyTimer);
  S.historyTimer = null;
}

async function loadHistory() {
  try {
    const data = await api('/api/metrics/history', { timeout: 15000 });
    const samples = data.samples || [];
    const players = samples.map((s) => s.players);
    const ticks = samples.map((s) => s.tickMs);
    const memory = samples.map((s) => s.memoryMB);
    const net = samples.map((s) => (s.sentKBps || 0) + (s.recvKBps || 0));

    const plot = (id, values, color) => {
      const node = $(`#${id}`);
      if (!node) return;
      node.innerHTML = values.length > 1
        ? sparkline(values, color)
        : '<span class="muted">采样中…</span>';
    };
    plot('hist-players', players, 'var(--ok)');
    plot('hist-tick', ticks, 'var(--warn)');
    plot('hist-memory', memory, 'var(--accent)');
    plot('hist-net', net, 'var(--danger)');
  } catch {
    // History is best-effort; live stats still update.
  }
}

function sparkline(values, color) {
  const width = 320;
  const height = 52;
  const nums = values.map((value) => Number(value) || 0);
  const max = Math.max(...nums);
  const min = Math.min(...nums);
  const span = max - min || 1;
  const points = nums.map((value, index) => {
    const x = (index / Math.max(1, nums.length - 1)) * width;
    const y = height - 4 - ((value - min) / span) * (height - 8);
    return `${x.toFixed(1)},${y.toFixed(1)}`;
  }).join(' ');
  return `<svg viewBox="0 0 ${width} ${height}" preserveAspectRatio="none" role="img" aria-label="趋势图">
    <polyline points="${points}" fill="none" stroke="${color}" stroke-width="2" stroke-linejoin="round" stroke-linecap="round" />
  </svg>`;
}

async function serverAction(action, button) {
  setBusy(button, true);
  try {
    const result = await api('/api/server/action', { method: 'POST', body: { action }, timeout: 15000 });
    toast(result.message || result.error || '操作已提交', result.ok ? 'success' : 'error', 5000);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

function updateDashboard(data) {
  const offlineBanner = $('#offline-banner');
  if (offlineBanner) offlineBanner.hidden = !data.offline;
  animateNumber('#st-online', data.playersOnline);
  setText('#st-online-u', ` / ${data.maxPlayers}`);
  setText('#st-online-f', `上限 ${data.maxPlayers}`);

  animateNumber('#st-tick', data.averageTickMs, 1);
  setText('#st-tick-u', ' ms');
  setText('#st-tick-f', `最近 ${fmtNum(data.lastTickMs, 1)} ms · 慢 tick ${data.slowTickCount}`);

  animateNumber('#st-mem', data.memory.workingSetMB, 1);
  setText('#st-mem-u', ' MB');
  setText('#st-mem-f', `GC ${fmtNum(data.memory.gcHeapMB, 1)} MB · ${data.memory.threads} 线程`);

  animateNumber('#st-net', (data.net.sentKBps || 0) + (data.net.recvKBps || 0), 1);
  setText('#st-net-u', ' KB/s');
  setText('#st-net-f', `↑ ${fmtNum(data.net.sentKBps, 1)} · ↓ ${fmtNum(data.net.recvKBps, 1)}`);

  setText('#st-uptime', fmtDuration(data.uptimeSeconds));
  setText('#st-uptime-u', '');
  setText('#st-uptime-f', '自服务端启动');

  setText('#st-version', data.version);
  setText('#st-version-u', '');
  setText('#st-version-f', '协议版本以服务端为准');

  setText('#w-world', data.world || '（尚未载入）');
  setText('#w-calendar', data.calendar);
  setText('#w-season', `${data.season} · 第 ${data.day} 天 · Y${data.year}`);
  setText('#w-time', String(data.timeOfDay).padStart(4, '0') + (data.timePaused ? '（已暂停）' : ''));
  setText('#w-maintenance', data.maintenance?.enabled ? (data.maintenance.nextRestart || '已启用') : '未启用');
  setText('#w-slow', `${data.slowTickCount} 次`);

  setText('#net-speed', `${fmtNum((data.net.sentKBps || 0) + (data.net.recvKBps || 0), 1)} KB/s`);
  setText('#net-sent', `${fmtNum(data.net.sentKBps, 1)} KB/s`);
  setText('#net-recv', `${fmtNum(data.net.recvKBps, 1)} KB/s`);
  setText('#net-packets', `${data.net.packetsSent} / ${data.net.packetsReceived}`);
  setText('#net-bytes', `${fmtBytes(data.net.bytesSent)} / ${fmtBytes(data.net.bytesReceived)}`);

  const players = data.players || [];
  const list = $('#dash-players');
  if (list) {
    if (players.length === 0) {
      list.innerHTML = '<div class="empty">当前没有在线玩家</div>';
    } else {
      list.innerHTML = players.map((p) => `
        <div class="mini-row">
          <span class="mini-name">${esc(p.name)}</span>
          <span class="mini-meta">${esc(p.location)} · ${p.pingMs}ms</span>
        </div>`).join('');
    }
  }

  const frp = $('#dash-frp');
  if (frp) {
    const state = data.frp.state;
    const cls = !data.frp.enabled ? 'badge muted' : state === 'Running' ? 'badge ok' : 'badge warn';
    frp.innerHTML = `
      <div class="frp-summary">
        <span class="${cls}">${data.frp.enabled ? esc(state) : '未启用'}</span>
        ${data.frp.pid ? `<span class="badge muted">PID ${data.frp.pid}</span>` : ''}
        ${data.frp.loopback ? '<span class="badge warn">FRP 后（回环连接）</span>' : ''}
      </div>
      <p class="frp-note">${data.frp.loopback
        ? '检测到所有连接来自 127.0.0.1：本服白名单按玩家 ID/名字判断，不受影响；基于真实 IP 的封禁/限流会失效。'
        : '在樱花面板创建 UDP 隧道后，可用 frpc 托管把公网流量转发到本机监听端口。'}</p>`;
  }
}

/* ------------------------------------------------------------------ players */
function viewPlayers(root, embedded = false) {
  const actions = `
    <button class="btn" id="players-refresh">刷新</button>
    <button class="btn" id="players-access">禁言名单</button>`;

  root.innerHTML = `
    ${sectionHeader('玩家', '在线玩家与实时管理操作', actions, embedded)}
    <div class="card" style="padding:0">
      <div class="table-wrap">
        <table class="tbl">
          <thead><tr><th>名字</th><th>ID</th><th>位置</th><th>坐标</th><th class="num">延迟</th><th>操作</th></tr></thead>
          <tbody id="players-body"><tr><td colspan="6"><div class="loading-block"><div class="spinner"></div></div></td></tr></tbody>
        </table>
      </div>
    </div>`;

  $('#players-refresh').addEventListener('click', async (event) => {
    const btn = event.currentTarget;
    setBusy(btn, true);
    await refreshOverview();
    setBusy(btn, false);
  });
  $('#players-access').addEventListener('click', () => openManageTab('access'));

  $('#players-body').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-action]');
    if (!btn) return;
    playerAction(btn.dataset.action, btn.dataset.name, btn);
  });

  if (S.overview) updatePlayersTable(S.overview.players);
  else refreshOverview();
}

function updatePlayersTable(players) {
  const body = $('#players-body');
  if (!body) return;

  if (!players || players.length === 0) {
    body.innerHTML = '<tr><td colspan="6"><div class="empty">当前没有在线玩家</div></td></tr>';
    return;
  }

  body.innerHTML = players.map((p) => `
    <tr>
      <td><strong>${esc(p.name)}</strong></td>
      <td class="num">${esc(p.id)}</td>
      <td>${esc(p.location)}</td>
      <td class="num">${p.tileX}, ${p.tileY}</td>
      <td class="num">${p.pingMs} ms</td>
      <td>
        <div class="actions">
          <button class="btn sm" data-action="heal" data-name="${esc(p.name)}">治疗</button>
          <button class="btn sm" data-action="op" data-name="${esc(p.name)}" data-isop="${p.isOp ? '1' : '0'}">${p.isOp ? '取消OP' : 'OP'}</button>
          <button class="btn sm" data-action="give" data-name="${esc(p.name)}">物品</button>
          <button class="btn sm" data-action="tp" data-name="${esc(p.name)}">传送</button>
          <button class="btn sm" data-action="pm" data-name="${esc(p.name)}">私聊</button>
          <button class="btn sm" data-action="mute" data-name="${esc(p.name)}">禁言</button>
          <button class="btn sm" data-action="kick" data-name="${esc(p.name)}">踢出</button>
          <button class="btn sm danger" data-action="ban" data-name="${esc(p.name)}">封禁</button>
        </div>
      </td>
    </tr>`).join('');
}

function safeName(name) {
  return String(name || '').replace(/["\\]/g, '');
}

async function playerAction(action, name, button) {
  if (!name) return;
  const safe = safeName(name);
  let giveItem = '';
  let giveCount = 1;
  let tpTarget = '';
  let pmText = '';

  if (action === 'op') {
    const isOp = button?.dataset.isop === '1';
    setBusy(button, true);
    try {
      await commandAndToast(`${isOp ? 'deop' : 'op'} "${safe}"`);
      await refreshOverview();
    } catch (error) {
      toast(error.message, 'error');
    } finally {
      setBusy(button, false);
    }
    return;
  }

  if (action === 'give') {
    const promise = dialog({
      title: `给予物品：${name}`,
      body: `<div class="stack">
        <input class="input" id="give-item" placeholder="物品 ID，例如 (O)388">
        <input class="input" id="give-count" type="number" min="1" value="1" placeholder="数量">
      </div>`,
      confirm: '给予'
    });
    const itemInput = $('#give-item');
    const countInput = $('#give-count');
    if (itemInput) {
      giveItem = itemInput.value.trim();
      itemInput.addEventListener('input', () => { giveItem = itemInput.value.trim(); });
      itemInput.focus();
    }
    if (countInput) {
      giveCount = Number(countInput.value || 1);
      countInput.addEventListener('input', () => { giveCount = Number(countInput.value || 1); });
    }
    if (!(await promise)) return;
    if (!giveItem) { toast('请填写物品 ID', 'warn'); return; }
  }

  if (action === 'tp') {
    const promise = dialog({
      title: `传送：${name}`,
      body: `<div class="stack">
        <input class="input" id="tp-target" placeholder="目标玩家名">
        <div class="hint">输入在线玩家名，把 ${esc(name)} 传送到对方身边。</div>
      </div>`,
      confirm: '传送'
    });
    const targetInput = $('#tp-target');
    if (targetInput) {
      tpTarget = targetInput.value.trim();
      targetInput.addEventListener('input', () => { tpTarget = targetInput.value.trim(); });
      targetInput.focus();
    }
    if (!(await promise)) return;
    if (!tpTarget) { toast('请填写目标玩家', 'warn'); return; }
  }

  if (action === 'pm') {
    const promise = dialog({
      title: `私聊：${name}`,
      body: `<div class="stack">
        <input class="input" id="pm-text" placeholder="要发送的内容">
      </div>`,
      confirm: '发送'
    });
    const textInput = $('#pm-text');
    if (textInput) {
      pmText = textInput.value.trim();
      textInput.addEventListener('input', () => { pmText = textInput.value.trim(); });
      textInput.focus();
    }
    if (!(await promise)) return;
    if (!pmText) { toast('请输入消息内容', 'warn'); return; }
  }

  if (action === 'kick' || action === 'ban') {
    const isBan = action === 'ban';
    const ok = await dialog({
      title: isBan ? '封禁玩家' : '踢出玩家',
      body: `确定要对 <b>${esc(name)}</b> 执行${isBan ? '封禁（按 IP）' : '踢出'}吗？`,
      confirm: isBan ? '封禁' : '踢出',
      danger: true
    });
    if (!ok) return;
  }

  setBusy(button, true);
  try {
    if (action === 'mute') {
      const result = await api('/api/access/mute', { method: 'POST', body: { action: 'mute', value: name } });
      toast(result.message || '已禁言', 'success');
      S.access = result.access;
    } else if (action === 'unmute') {
      const result = await api('/api/access/mute', { method: 'POST', body: { action: 'unmute', value: name } });
      toast(result.message || '已解除禁言', 'success');
      S.access = result.access;
    } else if (action === 'heal') {
      await commandAndToast(`heal "${safeName(name)}"`);
    } else if (action === 'give') {
      await commandAndToast(`give "${safeName(name)}" ${giveItem.replace(/\s/g, '')} ${Math.max(1, giveCount || 1)}`);
    } else if (action === 'tp') {
      await commandAndToast(`tp "${safeName(name)}" "${safeName(tpTarget)}"`);
    } else if (action === 'pm') {
      await commandAndToast(`msg "${safeName(name)}" ${pmText.replace(/["\\]/g, '')}`);
    } else if (action === 'kick') {
      await commandAndToast(`kick "${safeName(name)}"`);
    } else if (action === 'ban') {
      await commandAndToast(`ban "${safeName(name)}"`);
    }
    await refreshOverview();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/* ------------------------------------------------------------------ access */
function viewAccess(root, embedded = false) {
  const actions = '<button class="btn" id="access-refresh">刷新</button>';

  root.innerHTML = `
    ${sectionHeader('访问控制', '白名单、禁言与封禁管理', actions, embedded)}
    <div class="grid cols-2">
      <div class="card">
        <div class="card-head">
          <div><div class="card-title">白名单</div><div class="card-sub">开启后仅名单内的玩家可加入</div></div>
          <label class="switch"><input type="checkbox" id="wl-switch"><span class="track"><span class="knob"></span></span></label>
        </div>
        <div class="row-inline">
          <input class="input" id="wl-input" placeholder="玩家名字或 ID">
          <button class="btn primary" id="wl-add">添加</button>
        </div>
        <div class="list" id="wl-list"><div class="empty">载入中…</div></div>
      </div>
      <div class="card">
        <div class="card-head"><div><div class="card-title">禁言名单</div><div class="card-sub">被禁言的玩家聊天会被丢弃</div></div></div>
        <div class="row-inline">
          <input class="input" id="mute-input" placeholder="玩家名字或 ID">
          <button class="btn primary" id="mute-add">禁言</button>
        </div>
        <div class="list" id="mute-list"><div class="empty">载入中…</div></div>
      </div>
    </div>
    <div class="card" style="margin-top:14px">
      <div class="card-head"><div><div class="card-title">封禁名单</div><div class="card-sub">按 IP 封禁；解除需输入 IP</div></div></div>
      <div class="list" id="ban-list"><div class="empty">载入中…</div></div>
    </div>

    <div class="card" style="margin-top:14px">
      <div class="card-head"><div><div class="card-title">管理员（OP）</div><div class="card-sub">拥有游戏内管理命令权限</div></div></div>
      <div class="row-inline">
        <input class="input" id="op-input" placeholder="在线玩家名或已绑定 ID">
        <button class="btn primary" id="op-add">添加</button>
      </div>
      <div class="list" id="op-list"><div class="empty">载入中…</div></div>
    </div>`;

  $('#access-refresh').addEventListener('click', (event) => loadAccess(event.currentTarget));
  $('#wl-add').addEventListener('click', () => mutateAccess('add', $('#wl-input').value, $('#wl-input')));
  $('#wl-input').addEventListener('keydown', (e) => { if (e.key === 'Enter') mutateAccess('add', $('#wl-input').value, $('#wl-input')); });
  $('#mute-add').addEventListener('click', () => mutateMute('mute', $('#mute-input').value, $('#mute-input')));
  $('#mute-input').addEventListener('keydown', (e) => { if (e.key === 'Enter') mutateMute('mute', $('#mute-input').value, $('#mute-input')); });
  $('#wl-switch').addEventListener('change', (event) => mutateAccess(event.target.checked ? 'on' : 'off'));

  const addOp = async () => {
    const value = $('#op-input').value.trim();
    if (!value) return;
    try {
      await commandAndToast(`op "${safeName(value)}"`);
      $('#op-input').value = '';
      await loadAccess();
    } catch (error) {
      toast(error.message, 'error');
    }
  };
  $('#op-add').addEventListener('click', addOp);
  $('#op-input').addEventListener('keydown', (e) => { if (e.key === 'Enter') addOp(); });
  $('#op-list').addEventListener('click', async (event) => {
    const btn = event.target.closest('button[data-op-value]');
    if (!btn) return;
    try {
      await commandAndToast(`deop "${safeName(btn.dataset.opValue)}"`);
      await loadAccess();
    } catch (error) {
      toast(error.message, 'error');
    }
  });

  $('#wl-list').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-value]');
    if (btn) mutateAccess('remove', btn.dataset.value, null, btn);
  });
  $('#mute-list').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-value]');
    if (btn) mutateMute('unmute', btn.dataset.value, null, btn);
  });
  $('#ban-list').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-value]');
    if (btn) mutateAccess('unban', btn.dataset.value, null, btn);
  });

  if (S.access) renderAccess(S.access);
  else loadAccess();
}

async function loadAccess(sender) {
  setBusy(sender, true);
  try {
    const result = await api('/api/access');
    S.access = result.access;
    renderAccess(S.access);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(sender, false);
  }
}

function renderAccess(access) {
  const wlSwitch = $('#wl-switch');
  if (wlSwitch) wlSwitch.checked = !!access.whitelistEnabled;

  const wlList = $('#wl-list');
  if (wlList) {
    wlList.innerHTML = access.whitelist.length
      ? access.whitelist.map((v) => `<div class="list-row"><span>${esc(v)}</span><button class="btn sm ghost" data-value="${esc(v)}">移除</button></div>`).join('')
      : '<div class="empty">白名单为空</div>';
  }

  const muteList = $('#mute-list');
  if (muteList) {
    muteList.innerHTML = access.muted.length
      ? access.muted.map((v) => `<div class="list-row"><span>${esc(v)}</span><button class="btn sm ghost" data-value="${esc(v)}">解除</button></div>`).join('')
      : '<div class="empty">没有被禁言的玩家</div>';
  }

  const banList = $('#ban-list');
  if (banList) {
    const banned = access.banned || [];
    banList.innerHTML = banned.length
      ? banned.map((b) => `<div class="list-row"><span class="mono">${esc(b.ip)}</span><span class="muted">${esc(b.name || '')}</span><button class="btn sm ghost" data-value="${esc(b.ip)}">解除</button></div>`).join('')
      : '<div class="empty">没有封禁记录</div>';
  }

  const opList = $('#op-list');
  if (opList) {
    const ops = access.ops || [];
    opList.innerHTML = ops.length
      ? ops.map((op) => {
        const value = op.id ? String(op.id) : (op.name || '');
        const label = `${esc(op.name || '（未绑定）')}${op.id ? ` · ${op.id}` : ''}`;
        return `<div class="list-row"><span class="mono">${label}</span><button class="btn sm ghost" data-op-value="${esc(value)}">移除</button></div>`;
      }).join('')
      : '<div class="empty">没有管理员</div>';
  }
}

async function mutateAccess(action, value = '', input = null, button = null) {
  setBusy(button, true);
  try {
    const result = await api('/api/access', { method: 'POST', body: { action, value: value || '' } });
    if (!result.ok) {
      toast(result.error || result.message || '操作失败', 'error');
      if (action === 'on' || action === 'off') {
        const wl = $('#wl-switch');
        if (wl) wl.checked = !wl.checked;
      }
      return;
    }
    toast(result.message, 'success');
    if (input) input.value = '';
    S.access = result.access;
    renderAccess(S.access);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function mutateMute(action, value = '', input = null, button = null) {
  if (!value.trim()) { toast('请输入玩家名字或 ID', 'warn'); return; }
  setBusy(button, true);
  try {
    const result = await api('/api/access/mute', { method: 'POST', body: { action, value: value.trim() } });
    toast(result.message || '已更新', result.ok ? 'success' : 'warn');
    if (input) input.value = '';
    S.access = result.access;
    renderAccess(S.access);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/* ------------------------------------------------------------------ console */
const consoleHistory = [];
let consoleHistoryIndex = 0;

function viewConsole(root) {
  root.innerHTML = `
    <div class="page-head">
      <div><h2>控制台</h2><p>执行服务器命令，输出实时回显</p></div>
      <div class="page-actions"><button class="btn" id="console-clear">清空</button></div>
    </div>
    <div class="chips" id="console-chips">
      ${['status', 'list', 'time', 'version', 'save', 'resync'].map((c) => `<button class="btn sm" data-cmd="${c}">${c}</button>`).join('')}
    </div>
    <div class="card console-card">
      <div class="console" id="console-log"></div>
      <form class="console-form" id="console-form" autocomplete="off">
        <span class="prompt">vrs&gt;</span>
        <input class="input" id="console-input" list="console-commands" placeholder="输入命令，例如 status / save / say 你好" autocomplete="off">
        <datalist id="console-commands"></datalist>
        <button class="btn primary" type="submit" id="console-run">执行</button>
      </form>
    </div>`;

  const log = $('#console-log');
  appendConsole(log, '输入命令后回车执行。支持 ↑/↓ 浏览历史。', 'muted');

  $('#console-clear').addEventListener('click', () => { log.innerHTML = ''; });
  $('#console-chips').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-cmd]');
    if (!btn) return;
    $('#console-input').value = btn.dataset.cmd;
    $('#console-form').requestSubmit();
  });

  const input = $('#console-input');
  const form = $('#console-form');
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const command = input.value.trim();
    if (!command) return;
    input.value = '';
    consoleHistory.push(command);
    consoleHistoryIndex = consoleHistory.length;
    await runConsole(command);
    input.focus();
  });

  input.addEventListener('keydown', (event) => {
    if (event.key === 'ArrowUp') {
      event.preventDefault();
      if (consoleHistoryIndex > 0) {
        consoleHistoryIndex--;
        input.value = consoleHistory[consoleHistoryIndex] || '';
      }
    } else if (event.key === 'ArrowDown') {
      event.preventDefault();
      if (consoleHistoryIndex < consoleHistory.length - 1) {
        consoleHistoryIndex++;
        input.value = consoleHistory[consoleHistoryIndex] || '';
      } else {
        consoleHistoryIndex = consoleHistory.length;
        input.value = '';
      }
    }
  });

  input.focus();
  loadConsoleCommands();
}

/** Fills the console datalist with every command and alias (best effort). */
async function loadConsoleCommands() {
  const list = $('#console-commands');
  if (!list) return;
  try {
    const data = await api('/api/commands', { timeout: 15000 });
    const seen = new Set();
    const options = [];
    (data.commands || []).forEach((cmd) => {
      [cmd.name, ...(cmd.aliases || [])].forEach((name) => {
        if (!name || seen.has(name)) return;
        seen.add(name);
        const label = cmd.usage || cmd.description || name;
        options.push(`<option value="${esc(name)}" label="${esc(label)}"></option>`);
      });
    });
    list.innerHTML = options.join('');
  } catch (error) {
    // Completion is optional; leave the console usable when the endpoint is unavailable.
  }
}

function appendConsole(log, text, kind = '') {
  if (!log) return;
  const line = document.createElement('div');
  line.className = `console-line ${kind}`;
  line.textContent = text;
  log.append(line);
  while (log.childElementCount > 600) log.firstElementChild.remove();
  log.scrollTop = log.scrollHeight;
}

async function runConsole(command) {
  const log = $('#console-log');
  appendConsole(log, `> ${command}`, 'cmd');
  const runBtn = $('#console-run');
  setBusy(runBtn, true);
  try {
    const result = await api('/api/command', { method: 'POST', body: { command }, timeout: 35000 });
    (result.output || []).forEach((line) => appendConsole(log, line, line.startsWith('✗') ? 'err' : ''));
    if (!result.output || result.output.length === 0) appendConsole(log, '（无输出）', 'muted');
  } catch (error) {
    appendConsole(log, `✗ ${error.message}`, 'err');
  } finally {
    setBusy(runBtn, false);
  }
}

async function commandAndToast(command) {
  const result = await api('/api/command', { method: 'POST', body: { command }, timeout: 35000 });
  const lines = result.output || [];
  const errorLine = lines.find((line) => line.startsWith('✗'));
  if (errorLine) toast(errorLine.replace(/^✗\s*/, ''), 'error');
  else toast(`已执行：${command}`, 'success');
  return result;
}

/* ------------------------------------------------------------------ logs */
function viewLogs(root) {
  root.innerHTML = `
    <div class="page-head">
      <div><h2>日志</h2><p>服务端运行日志（内存缓冲 + 按天落盘）</p></div>
      <div class="page-actions">
        <button class="btn" id="logs-refresh">刷新</button>
        <button class="btn" id="logs-clear">清空显示</button>
        <button class="btn" id="logs-download">下载日志</button>
      </div>
    </div>
    <div class="card console-card">
      <div class="row-inline" style="margin-bottom:12px;flex-wrap:wrap">
        <select class="select" id="logs-source" style="max-width:250px">
          <option value="">当前缓冲</option>
        </select>
        <select class="select" id="logs-level" style="max-width:150px">
          <option value="trace">全部级别</option>
          <option value="debug">调试及以上</option>
          <option value="info" selected>信息及以上</option>
          <option value="warn">警告及以上</option>
          <option value="error">错误</option>
        </select>
        <input class="input" id="logs-category" placeholder="分类过滤，例如 Net / FRP / Save" style="max-width:220px">
        <label class="hint" style="display:flex;align-items:center;gap:6px"><input type="checkbox" id="logs-auto" checked> 自动刷新</label>
        <span class="hint" id="logs-path" style="margin-left:auto"></span>
      </div>
      <div class="console" id="logs-console"></div>
    </div>`;

  S.logLevel = $('#logs-level').value;
  S.logCategory = '';
  S.logSince = 0;
  S.logAuto = true;
  S.logSource = '';
  S.logFilePath = '';

  $('#logs-refresh').addEventListener('click', () => {
    loadLogSources();
    if (S.logSource) showLogFile(S.logSource);
    else reloadLogs();
  });
  $('#logs-clear').addEventListener('click', () => { $('#logs-console').innerHTML = ''; });
  $('#logs-level').addEventListener('change', () => {
    S.logLevel = $('#logs-level').value;
    if (!S.logSource) reloadLogs();
  });
  $('#logs-category').addEventListener('change', () => {
    S.logCategory = $('#logs-category').value.trim();
    if (!S.logSource) reloadLogs();
  });
  $('#logs-auto').addEventListener('change', (event) => {
    S.logAuto = event.currentTarget.checked;
    if (S.logAuto && !S.logSource) startLogPolling();
    else stopLogPolling();
  });
  $('#logs-source').addEventListener('change', () => onLogSourceChange());
  $('#logs-download').addEventListener('click', () => downloadLogFile());

  loadLogSources();
  reloadLogs();
  startLogPolling();
}

async function loadLogSources() {
  try {
    const data = await api('/api/logs/files');
    const select = $('#logs-source');
    if (!select) return;
    const current = select.value;
    select.innerHTML = '<option value="">当前缓冲</option>' + (data.files || [])
      .map((file) => `<option value="${esc(file.name)}">${esc(file.name)}（${fmtBytes(file.sizeBytes)}）</option>`)
      .join('');
    if (current) select.value = current;
  } catch {
    // The file list is optional; the live buffer still works.
  }
}

function onLogSourceChange() {
  S.logSource = $('#logs-source').value;
  const auto = $('#logs-auto');
  const level = $('#logs-level');
  const category = $('#logs-category');

  if (S.logSource) {
    stopLogPolling();
    if (auto) { auto.checked = false; auto.disabled = true; }
    if (level) level.disabled = true;
    if (category) category.disabled = true;
    showLogFile(S.logSource);
  } else {
    if (auto) { auto.checked = true; auto.disabled = false; }
    if (level) level.disabled = false;
    if (category) category.disabled = false;
    S.logAuto = true;
    reloadLogs();
    startLogPolling();
  }
}

async function showLogFile(name) {
  const box = $('#logs-console');
  if (!box) return;

  try {
    const data = await api(`/api/logs/file?name=${encodeURIComponent(name)}`, { timeout: 15000 });
    box.innerHTML = '';
    const block = document.createElement('div');
    block.className = 'console-line';
    block.textContent = data.content || '（空文件）';
    box.append(block);
    box.scrollTop = box.scrollHeight;
    setText('#logs-path', `${data.name}${data.truncated ? '（仅显示末尾 512KB）' : ''}`);
  } catch (error) {
    box.innerHTML = '';
    setText('#logs-path', `读取失败：${error.message}`);
  }
}

async function downloadLogFile() {
  const name = S.logSource || (S.logFilePath ? S.logFilePath.split(/[\\/]/).pop() : '');
  if (!name) {
    toast('没有可下载的日志文件', 'warn');
    return;
  }

  const button = $('#logs-download');
  setBusy(button, true);
  try {
    const response = await fetch(url(`/api/logs/download?name=${encodeURIComponent(name)}`), {
      headers: S.token ? { 'X-Auth-Token': S.token } : {}
    });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    saveBlob(await response.blob(), name);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

function startLogPolling() {
  stopLogPolling();
  if (!S.logAuto) return;
  S.logTimer = setInterval(() => {
    if (document.hidden || S.page !== 'logs' || S.logSource) return;
    fetchLogs(false);
  }, 1500);
}

function stopLogPolling() {
  if (S.logTimer) clearInterval(S.logTimer);
  S.logTimer = null;
}

async function reloadLogs() {
  const box = $('#logs-console');
  if (box) box.innerHTML = '';
  S.logSince = 0;
  await fetchLogs(true);
}

async function fetchLogs(initial) {
  const box = $('#logs-console');
  if (!box || S.logSource) return;

  const params = new URLSearchParams();
  params.set('since', String(initial ? 0 : S.logSince));
  params.set('limit', initial ? '400' : '300');
  if (S.logLevel) params.set('level', S.logLevel);
  if (S.logCategory) params.set('category', S.logCategory);

  try {
    const data = await api(`/api/logs?${params.toString()}`, { timeout: 10000 });
    S.logFilePath = data.file || '';
    setText('#logs-path', data.file ? `当前文件：${data.file}` : (data.fileEnabled ? '' : '文件日志已关闭'));

    const atBottom = box.scrollHeight - box.scrollTop - box.clientHeight < 48;
    for (const item of data.items || [])
      appendLogLine(box, item);
    S.logSince = Math.max(S.logSince, Number(data.nextId) || 0);
    if (atBottom) box.scrollTop = box.scrollHeight;
  } catch (error) {
    if (initial)
      setText('#logs-path', `读取失败：${error.message}`);
  }
}

function appendLogLine(box, item) {
  const level = String(item.level || '').toLowerCase();
  const kind = level === 'error' || level === 'fatal'
    ? 'err'
    : level === 'warn'
      ? 'warn'
      : level === 'debug' || level === 'trace'
        ? 'muted'
        : '';

  const line = document.createElement('div');
  line.className = `console-line ${kind}`;
  line.textContent = `${item.time}  ${String(item.level || '').padEnd(5)} ${String(item.category || '').padEnd(10)} ${item.message}`;
  box.append(line);

  while (box.childElementCount > 1200) box.firstElementChild.remove();
}

/* ------------------------------------------------------------------ plugins */
function viewPlugins(root) {
  root.innerHTML = `
    <div class="page-head">
      <div><h2>插件</h2><p>安装、重载、启停与诊断插件包，查看插件 WebUI 面板</p></div>
      <div class="page-actions">
        <button class="btn" id="plugins-refresh">刷新</button>
        <button class="btn" id="plugins-reload-all">全部重载</button>
        <button class="btn" id="plugins-check">检查更新</button>
      </div>
    </div>

    <div class="tabs" id="plugins-tabs">
      <button class="tab" data-ptab="list">插件列表</button>
      <button class="tab" data-ptab="panels">WebUI 面板</button>
      <button class="tab" data-ptab="market">插件市场</button>
    </div>

    <div class="tab-panel" id="plugins-list">
      <div class="card" style="margin-bottom:14px">
        <div class="card-head"><span class="card-title">安装插件</span><span class="card-sub">.vsp 本地路径、http(s) 地址或仓库名字</span></div>
        <div class="row-inline">
          <input class="input" id="plugin-install-input" placeholder="例如 C:\\plugins\\Foo.vsp 或 https://…/Foo.vsp">
          <button class="btn primary" id="plugin-install-btn">安装</button>
          <button class="btn" id="plugin-upload-btn">上传安装</button>
          <input type="file" id="plugin-file" accept=".vsp,.zip" hidden>
        </div>
        <div class="hint" id="plugins-root">插件目录：—</div>
      </div>

      <div class="grid stat-grid" style="margin-bottom:14px">
        <div class="stat"><div class="stat-label">总计</div><div class="stat-value"><span class="num" id="pl-total">0</span></div></div>
        <div class="stat"><div class="stat-label">已加载</div><div class="stat-value"><span class="num" id="pl-loaded">0</span></div></div>
        <div class="stat"><div class="stat-label">已禁用</div><div class="stat-value"><span class="num" id="pl-disabled">0</span></div></div>
        <div class="stat"><div class="stat-label">失败</div><div class="stat-value"><span class="num" id="pl-failed">0</span></div></div>
      </div>

      <div class="plugin-grid" id="plugins-grid">
        <div class="card"><div class="loading-block"><div class="spinner"></div></div></div>
      </div>
    </div>

    <div class="tab-panel" id="plugins-panels" hidden>
      <div class="tabs" id="ext-tabs"></div>
      <div id="ext-panel" class="card"><div class="empty">载入中…</div></div>
    </div>

    <div class="tab-panel" id="plugins-market" hidden>
      <div class="card" style="margin-bottom:14px">
        <div class="card-head"><span class="card-title">插件市场</span><span class="card-sub">来自 plugins/repositories.json 的索引</span></div>
        <div class="row-inline">
          <input class="input" id="market-q" placeholder="搜索插件名、作者或关键词">
          <button class="btn primary" id="market-search">搜索</button>
        </div>
        <div class="hint" id="market-hint">输入关键词后搜索；安装需要 Remote.Token。</div>
      </div>
      <div class="plugin-grid" id="market-grid"></div>
    </div>`;

  $('#plugins-refresh').addEventListener('click', (event) => {
    if (S.pluginsTab === 'panels') loadExtensions(true);
    else if (S.pluginsTab === 'market') loadPluginMarket($('#market-q')?.value.trim() || '');
    else loadPlugins(event.currentTarget);
  });
  $('#plugins-reload-all').addEventListener('click', () => pluginAction('reload', 'all'));
  $('#plugins-check').addEventListener('click', () => pluginOutputAction('check-updates', '', '检查插件更新'));
  $('#plugins-tabs').addEventListener('click', (event) => {
    const tab = event.target.closest('button[data-ptab]');
    if (!tab) return;
    S.pluginsTab = tab.dataset.ptab;
    S.pendingPanelPlugin = '';
    renderPluginsTab();
  });
  $('#plugin-install-btn').addEventListener('click', () => {
    const value = $('#plugin-install-input').value.trim();
    if (!value) { toast('请输入插件包路径或 URL', 'warn'); return; }
    pluginOutputAction('install', '', '安装插件', value).then(() => {
      $('#plugin-install-input').value = '';
      setTimeout(() => loadPlugins(), 2500);
    });
  });
  $('#plugins-grid').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-action]');
    if (!btn) return;
    pluginAction(btn.dataset.action, btn.dataset.name, btn);
  });
  $('#market-search').addEventListener('click', () => loadPluginMarket($('#market-q').value.trim()));
  $('#market-q').addEventListener('keydown', (event) => {
    if (event.key !== 'Enter') return;
    event.preventDefault();
    $('#market-search').click();
  });
  $('#market-grid').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-market-name]');
    if (btn) runMarketAction(btn.dataset.marketName, btn.dataset.marketAction || 'install', btn);
  });

  $('#plugin-upload-btn').addEventListener('click', () => $('#plugin-file').click());
  $('#plugin-file').addEventListener('change', async (event) => {
    const file = event.target.files?.[0];
    event.target.value = '';
    if (!file) return;

    const ok = await dialog({
      title: '上传安装插件',
      body: `将上传 <b>${esc(file.name)}</b>（${fmtBytes(file.size)}）并安装，确定继续吗？`,
      confirm: '安装'
    });
    if (!ok) return;

    try {
      const response = await fetch(url('/api/plugins/upload'), {
        method: 'POST',
        headers: {
          'Content-Type': 'application/octet-stream',
          'X-File-Name': encodeURIComponent(file.name),
          ...(S.token ? { 'X-Auth-Token': S.token } : {})
        },
        body: file
      });
      const result = await response.json();
      toast(result.message || result.error || (result.ok ? '安装完成' : '安装失败'), result.ok ? 'success' : 'error', 6000);
      if (result.ok) setTimeout(() => loadPlugins(), 1200);
    } catch (error) {
      toast(error.message, 'error');
    }
  });

  renderPluginsTab();
}

/** Switches the plugin page between the package list, WebUI panels and the market. */
function renderPluginsTab() {
  const list = $('#plugins-list');
  const panels = $('#plugins-panels');
  const market = $('#plugins-market');
  if (!list || !panels || !market) return;

  const showPanels = S.pluginsTab === 'panels';
  const showMarket = S.pluginsTab === 'market';
  list.hidden = showPanels || showMarket;
  panels.hidden = !showPanels;
  market.hidden = !showMarket;
  $$('#plugins-tabs .tab').forEach((btn) => {
    btn.classList.toggle('active', btn.dataset.ptab === S.pluginsTab);
  });

  if (showPanels) loadExtensions();
  else if (showMarket) loadPluginMarket($('#market-q')?.value.trim() || '');
  else loadPlugins();
}

/** Renders repository search results inside the market tab. */
async function loadPluginMarket(query) {
  const grid = $('#market-grid');
  const hint = $('#market-hint');
  if (!grid) return;

  grid.innerHTML = '<div class="card"><div class="loading-block"><div class="spinner"></div></div></div>';
  try {
    const data = await api('/api/plugins/repo?q=' + encodeURIComponent(query || ''), { timeout: 60000 });
    const errors = (data.errors || []).filter(Boolean);
    hint.textContent = (data.sources ? `已查询 ${data.sources} 个仓库` : '未配置仓库') +
      (errors.length ? ` · ${errors.join('；')}` : '');

    const items = data.plugins || [];
    if (!items.length) {
      grid.innerHTML = '<div class="card"><div class="empty">没有匹配的插件</div></div>';
      return;
    }

    const updates = items.filter((item) => item.state === 'update').length;
    if (updates > 0) hint.textContent += ` · 有 ${updates} 个可更新`;

    grid.innerHTML = items.map((item) => {
      const stateBadge = item.state === 'update'
        ? '<span class="badge warn">可更新</span>'
        : item.state === 'installed'
          ? `<span class="badge ok">已安装 v${esc(item.installedVersion || '')}</span>`
          : '<span class="badge muted">未安装</span>';
      const statusBadge = item.installedStatus === 'disabled'
        ? '<span class="badge danger">已禁用</span>'
        : item.installedStatus === 'failed'
          ? '<span class="badge danger">加载失败</span>'
          : '';
      const permissions = (item.permissions || [])
        .map((permission) => `<span class="badge muted">${esc(permission)}</span>`).join(' ');
      const tags = (item.tags || [])
        .map((tag) => `<span class="badge muted">#${esc(tag)}</span>`).join(' ');
      const dependencies = (item.dependencies || [])
        .map((dependency) => `<code>${esc(dependency)}</code>`).join(' · ');
      const details = [
        item.homepage
          ? `主页：<a href="${esc(item.homepage)}" target="_blank" rel="noreferrer">${esc(item.homepage)}</a>`
          : '',
        dependencies ? `依赖：${dependencies}` : '',
        item.sha256 ? `SHA-256：<code>${esc(item.sha256.slice(0, 16))}…</code>` : ''
      ].filter(Boolean).join('<br>');
      const action = item.state === 'update'
        ? `<button class="btn sm primary" data-market-name="${esc(item.name)}" data-market-action="upgrade">更新到 v${esc(item.version)}</button>`
        : item.state === 'installed'
          ? '<button class="btn sm" disabled>已安装</button>'
          : `<button class="btn sm primary" data-market-name="${esc(item.name)}" data-market-action="install">安装</button>`;

      return `
      <div class="plugin-card">
        <div class="plugin-head">
          <div>
            <div class="plugin-title">${esc(item.name)}
              <span class="badge muted">${esc(item.repository)}</span>${stateBadge}${statusBadge}</div>
            <div class="plugin-meta">${[item.version ? `v${esc(item.version)}` : '', esc(item.author || '')].filter(Boolean).join(' · ')}</div>
          </div>
        </div>
        ${item.description ? `<div class="plugin-meta">${esc(item.description)}</div>` : ''}
        ${permissions || tags ? `<div class="row-inline" style="flex-wrap:wrap;gap:4px">${permissions} ${tags}</div>` : ''}
        ${details ? `<details><summary class="hint">详情</summary><div class="plugin-meta">${details}</div></details>` : ''}
        <div class="plugin-path">${esc(item.url || '')}</div>
        <div class="plugin-actions">${action}</div>
      </div>`;
    }).join('');
  } catch (error) {
    hint.textContent = `读取失败：${error.message}`;
    grid.innerHTML = '';
  }
}

/** Installs or upgrades a repository entry through the command API. */
async function runMarketAction(name, action, button) {
  const upgrade = action === 'upgrade';
  const command = upgrade ? `plugins upgrade ${name}` : `plugins install ${name}`;
  setBusy(button, true);
  try {
    const result = await api('/api/command', {
      method: 'POST',
      body: { command },
      timeout: 180000
    });
    const output = (result.output || []).filter(Boolean).join(' ');
    if (result.ok) {
      toast(`${upgrade ? '更新' : '安装'}请求已提交：${name}`, 'success', 5000);
      setTimeout(() => {
        loadPlugins();
        loadPluginMarket($('#market-q')?.value.trim() || '');
      }, 3000);
    } else {
      toast(output || `${name} 操作失败`, 'error', 6000);
    }
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/** Opens the plugin page on the panel tab, optionally focusing one plugin's panel. */
function openPluginsPanels(pluginName) {
  S.pluginsTab = 'panels';
  S.pendingPanelPlugin = pluginName || '';
  if (S.page === 'plugins') renderPluginsTab();
  else go('plugins');
}

async function loadPlugins(sender) {
  setBusy(sender, true);
  try {
    const data = await api('/api/plugins');
    setText('#plugins-root', `插件目录：${data.root}`);
    animateNumber('#pl-total', data.totals.total);
    animateNumber('#pl-loaded', data.totals.loaded);
    animateNumber('#pl-disabled', data.totals.disabled);
    animateNumber('#pl-failed', data.totals.failed);

    const grid = $('#plugins-grid');
    if (!grid) return;
    if (!data.plugins.length) {
      grid.innerHTML = '<div class="card"><div class="empty">没有发现插件</div></div>';
      return;
    }

    grid.innerHTML = data.plugins.map((plugin) => {
      const statusClass = plugin.status === 'Loaded' ? 'ok' : plugin.status === 'Disabled' ? 'muted' : plugin.status === 'Stopped' ? 'muted' : 'danger';
      const statusText = plugin.status === 'Loaded' ? '已加载' : plugin.status === 'Disabled' ? '已禁用' : plugin.status === 'Stopped' ? '未启动' : '失败';
      const permissions = (plugin.permissions || []).map((item) => `<span class="badge muted">${esc(item)}</span>`).join(' ') || '<span class="muted">—</span>';
      const toggle = plugin.status === 'Disabled'
        ? `<button class="btn sm" data-action="enable" data-name="${esc(plugin.name)}">启用</button>`
        : `<button class="btn sm" data-action="disable" data-name="${esc(plugin.name)}">禁用</button>`;
      const error = plugin.error ? `<div class="plugin-error">${esc(plugin.error)}</div>` : '';
      const description = plugin.description ? `<div class="plugin-meta">${esc(plugin.description)}</div>` : '';
      const commands = (plugin.commands || []).length
        ? `<div class="plugin-meta">命令：${(plugin.commands || []).map((cmd) => `/${esc(cmd)}`).join(' ')}</div>`
        : '';
      const meta = [`v${esc(plugin.version)}`, esc(plugin.package), plugin.author ? esc(plugin.author) : ''].filter(Boolean).join(' · ');

      return `<div class="plugin-card">
        <div class="plugin-head">
          <div>
            <div class="plugin-title">${esc(plugin.name)}${plugin.isBundle ? '<span class="badge muted">包</span>' : ''}${plugin.webUi ? '<span class="badge ok">Web</span>' : ''}</div>
            <div class="plugin-meta">${meta}</div>
          </div>
          <span class="badge ${statusClass}">${statusText}</span>
        </div>
        ${error}
        ${description}
        ${commands}
        <div class="plugin-perms">${permissions}</div>
        <div class="plugin-path">${esc(plugin.sourcePath)}</div>
        <div class="plugin-actions">
          <button class="btn sm" data-action="reload" data-name="${esc(plugin.name)}">重载</button>
          ${toggle}
          <button class="btn sm ghost" data-action="config" data-name="${esc(plugin.name)}">配置</button>
          <button class="btn sm ghost" data-action="permissions" data-name="${esc(plugin.name)}">权限</button>
          <button class="btn sm ghost" data-action="logs" data-name="${esc(plugin.name)}">日志</button>
          ${plugin.webUi ? `<button class="btn sm ghost" data-action="panels" data-name="${esc(plugin.name)}">面板</button>` : ''}
          <button class="btn sm ghost" data-action="info" data-name="${esc(plugin.name)}">详情</button>
          <button class="btn sm ghost" data-action="update" data-name="${esc(plugin.name)}">更新</button>
          <button class="btn sm danger" data-action="delete" data-name="${esc(plugin.name)}">删除</button>
        </div>
      </div>`;
    }).join('');
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(sender, false);
  }
}

/* ------------------------------------------------------------------ SMAPI mods */
function viewMods(root) {
  root.innerHTML = `
    <div class="page-head">
      <div><h2>SMAPI mod</h2><p>服务端进程内运行的 SMAPI mod：已安装列表、mod 市场安装与依赖/运行状态（协议不变，原版客户端可直接加入）</p></div>
      <div class="page-actions">
        <button class="btn" id="mods-refresh">刷新</button>
      </div>
    </div>

    <div class="tabs" id="mods-tabs">
      <button class="tab" data-mtab="installed">已安装 mod</button>
      <button class="tab" data-mtab="market">mod 市场</button>
      <button class="tab" data-mtab="status">运行状态</button>
    </div>

    <div class="card" id="mods-restart-banner" hidden style="margin-bottom:12px">
      <div style="display:flex;align-items:center;justify-content:space-between;gap:10px;flex-wrap:wrap">
        <span class="hint" style="margin:0">安装 / 更新 / 禁用 / 删除已写入磁盘，重启服务端后生效。</span>
        <button class="btn sm primary" id="mods-restart-now">立即重启</button>
      </div>
    </div>

    <div class="tab-panel" id="mods-tab-installed">
      <div style="display:flex;gap:8px;flex-wrap:wrap;margin-bottom:12px">
        <input class="input" id="mods-filter" placeholder="筛选已安装 mod（名称 / 作者 / UniqueID）" style="flex:1;min-width:220px">
        <button class="btn ghost" id="mods-select-all">全选</button>
        <button class="btn ghost" id="mods-batch-disable">批量禁用</button>
        <button class="btn ghost" id="mods-batch-delete">批量删除</button>
        <button class="btn ghost" id="mods-trash-toggle">回收站</button>
      </div>

      <div class="grid stat-grid" style="margin-bottom:14px">
        <div class="stat"><div class="stat-label">总计</div><div class="stat-value"><span class="num" id="mo-total">0</span></div></div>
        <div class="stat"><div class="stat-label">已加载</div><div class="stat-value"><span class="num" id="mo-loaded">0</span></div></div>
        <div class="stat"><div class="stat-label">已禁用</div><div class="stat-value"><span class="num" id="mo-disabled">0</span></div></div>
        <div class="stat"><div class="stat-label">失败</div><div class="stat-value"><span class="num" id="mo-failed">0</span></div></div>
      </div>

      <div class="plugin-grid" id="mods-grid">
        <div class="card"><div class="loading-block"><div class="spinner"></div></div></div>
      </div>

      <div class="card" id="mods-trash-card" style="margin-top:14px">
        <div class="card-head">
          <span class="card-title">回收站 <span class="badge muted" id="mods-trash-count">0 项</span></span>
          <div style="display:flex;gap:6px;align-items:center">
            <span class="card-sub" id="mods-trash-size">—</span>
            <button class="btn sm" id="mods-trash-refresh">刷新</button>
            <button class="btn sm danger" id="mods-trash-clear">清空</button>
          </div>
        </div>
        <div class="hint" id="mods-trash-hint">禁用的 mod 与更新时被替换的旧版本会停在这里，重启服务端后生效。</div>
        <div class="list" id="mods-trash-list"></div>
      </div>
    </div>

    <div class="tab-panel" id="mods-tab-market" hidden>
      <div class="card" style="margin-bottom:14px">
        <div class="card-head">
          <span class="card-title">mod 市场</span>
          <span class="card-sub" id="mods-market-state">—</span>
        </div>
        <div class="hint" id="mods-market-hint">Forge 与 Nexus 目录都由 Actions 每 6 小时更新，浏览、搜索、翻页不需要 API Key；安装 Nexus mod 需要免费的 Nexus API Key（只用于读取 mod 与文件列表），实际下载会自动打开内置 Nexus 浏览器模拟点击 Manual / Slow download，无需 Premium。首次使用请先点 Nexus 页的「Nexus 登录」完成网页登录。安装/更新后需重启服务端生效。</div>

        <div class="market-link-card">
          <div class="card-head" style="margin-bottom:8px">
            <span class="card-title">链接安装</span>
            <span class="card-sub">按 ID、NXM 或签名直链安装目录里没有的 mod</span>
          </div>
          <div class="row-inline">
            <input class="input" id="mods-market-direct" placeholder="Nexus 尾号（如 19508）、Nexus 链接 / CurseForge:123" style="flex:1;min-width:220px">
            <button class="btn ghost" id="mods-market-install-direct">按 ID 安装</button>
          </div>
          <div class="row-inline">
            <input class="input" id="mods-market-nxm" placeholder="nxm://stardewvalley/mods/3753/files/73020?key=…&expires=…" style="flex:1;min-width:260px;font-family:var(--f-mono);font-size:12px">
            <button class="btn ghost" id="mods-market-install-nxm">安装 NXM</button>
          </div>
          <div class="row-inline" style="margin-bottom:0">
            <input class="input" id="mods-market-direct-url" placeholder="Nexus 签名直链（...zip / .7z / .rar?md5=…&expires=…&user_id=…）" style="flex:1;min-width:300px;font-family:var(--f-mono);font-size:12px">
            <button class="btn ghost" id="mods-market-install-url">安装直链</button>
          </div>
          <div class="hint" style="margin-top:8px">按 ID 安装：直接输入 N 网尾号（如 <code>19508</code>，对应 <code>nexusmods.com/stardewvalley/mods/19508</code>）或 Nexus 页面链接即可安装 Nexus mod；CurseForge 数字 ID 请写成 <code>CurseForge:123</code>。<br>NXM：在 N 网文件页点「Mod Manager Download」复制链接；NXM 只解决免费账号的下载授权，仍需在「市场设置」填写免费 Nexus API Key。<br>签名直链：在 N 网文件页右键「Download」→「复制链接地址」，免 API Key，支持 .zip / .7z / .rar，链接会过期。<br>自动模拟点击：配置免费 Nexus API Key 后直接点卡片上的「安装 / 更新」，会自动打开内置浏览器完成网页登录（首次）并点击下载，无需 Premium、也不用手动复制链接。</div>
        </div>

        <div class="hint" id="mods-market-server-hint" style="margin-top:10px">
          服务端 mod 提示：专用服只跑服务端逻辑，需要「主机侧配置」或「已购买物品」的 mod，要先把
          <code>mods/&lt;mod 目录&gt;/config.json</code> 改好再重启。例如 Tractor Mod 需要
          <code>"CanSummonWithoutGarage": true</code>（可直接复制客户端的同名配置文件），否则服务端不会创建拖拉机。
          市场安装/更新时会自动保留已有的 <code>config.json</code>。
        </div>

        <div class="tabs market-subtabs" id="mods-market-subtabs">
          <button class="tab active" data-msource="forge">Forge</button>
          <button class="tab" data-msource="nexus">Nexus</button>
          <button class="tab" data-msource="settings">市场设置</button>
        </div>

        <div class="market-progress" id="mods-market-progress">
          <div class="market-progress-head">
            <span id="mods-market-progress-text">空闲</span>
            <span id="mods-market-progress-percent">—</span>
          </div>
          <div class="market-progress-track"><div class="market-progress-fill idle" id="mods-market-progress-fill"></div></div>
        </div>

        <div class="market-page" id="mods-market-page-forge">
          <div class="market-toolbar">
            <input class="input" id="mods-market-forge-query" placeholder="搜索 Forge mod 名称、作者或关键词（留空浏览热门）" style="flex:1;min-width:220px">
            <select class="input" id="mods-market-forge-only" style="width:130px">
              <option value="all">全部 mod</option>
              <option value="uninstalled">仅未安装</option>
              <option value="installed">仅已安装</option>
            </select>
            <select class="input" id="mods-market-forge-sort" style="width:130px">
              <option value="popular">按热度</option>
              <option value="updated">最近更新</option>
              <option value="name">按名称</option>
            </select>
            <button class="btn" id="mods-market-forge-search">搜索</button>
            <button class="btn ghost" id="mods-market-forge-sync">同步目录</button>
            <button class="btn ghost" data-market-update-all>全部更新</button>
          </div>
          <div class="market-grid" id="mods-market-forge-results"></div>
          <div class="pager" id="mods-market-forge-pager" hidden>
            <button class="btn sm ghost" id="mods-market-forge-prev">上一页</button>
            <span class="pager-info" id="mods-market-forge-pageinfo">第 1 / 1 页</span>
            <button class="btn sm ghost" id="mods-market-forge-next">下一页</button>
          </div>
          <div class="hint" id="mods-market-forge-errors"></div>
        </div>

        <div class="market-page" id="mods-market-page-nexus" hidden>
          <div class="market-toolbar">
            <input class="input" id="mods-market-nexus-query" placeholder="搜索 Nexus mod 名称、作者或关键词（留空浏览全部）" style="flex:1;min-width:220px">
            <select class="input" id="mods-market-nexus-only" style="width:130px">
              <option value="all">全部 mod</option>
              <option value="uninstalled">仅未安装</option>
              <option value="installed">仅已安装</option>
            </select>
            <select class="input" id="mods-market-nexus-sort" style="width:130px">
              <option value="popular">按热度</option>
              <option value="updated">最近更新</option>
              <option value="name">按名称</option>
            </select>
            <button class="btn" id="mods-market-nexus-search">搜索</button>
            <button class="btn ghost" id="mods-market-nexus-sync">同步目录</button>
            <button class="btn ghost" id="mods-market-nexus-login" title="在服务器桌面打开内置 Nexus 浏览器窗口登录 N 网（登录状态会保留，下载会自动模拟点击）">Nexus 登录</button>
            <button class="btn ghost" data-market-update-all>全部更新</button>
          </div>
          <div class="market-grid" id="mods-market-nexus-results"></div>
          <div class="pager" id="mods-market-nexus-pager" hidden>
            <button class="btn sm ghost" id="mods-market-nexus-prev">上一页</button>
            <span class="pager-info" id="mods-market-nexus-pageinfo">第 1 / 1 页</span>
            <button class="btn sm ghost" id="mods-market-nexus-next">下一页</button>
          </div>
          <div class="hint" id="mods-market-nexus-errors"></div>
        </div>

        <div class="market-page" id="mods-market-page-settings" hidden>
          <div class="market-settings-grid">
            <div class="card">
              <div class="card-head"><span class="card-title">API Key</span><span class="card-sub">写入 config.json → ModMarket</span></div>
              <div class="row-inline"><input class="input" id="mods-market-nexus" type="password" placeholder="NexusMods API Key（留空保持不变）" style="flex:1" autocomplete="off"></div>
              <div class="row-inline"><input class="input" id="mods-market-curse" type="password" placeholder="CurseForge API Key（留空保持不变）" style="flex:1" autocomplete="off"></div>
              <div class="row-inline" style="margin-bottom:0">
                <input class="input" id="mods-market-hours" type="number" min="0" max="168" style="width:150px" placeholder="检查间隔（小时）">
                <button class="btn" id="mods-market-save">保存</button>
              </div>
              <div class="hint" id="mods-market-keyhint">—</div>
            </div>
            <div class="card">
              <div class="card-head"><span class="card-title">目录线路</span><span class="card-sub">Forge / Nexus 目录来源</span></div>
              <div class="row-inline" style="margin-bottom:8px">
                <select class="input" id="mods-market-catalog" style="flex:1" title="目录线路">
                  <option value="github">线路：GitHub</option>
                  <option value="gitee">线路：Gitee</option>
                  <option value="official">线路：官方 API</option>
                </select>
                <button class="btn ghost" id="mods-market-sync">立即同步</button>
              </div>
              <div class="hint" id="mods-market-catalog-info">—</div>
              <div class="hint">GitHub / Gitee 线路每 6 小时自动更新；官方 API 需要 CurseForge Key。</div>
            </div>
          </div>
        </div>
      </div>
    </div>

    <div class="tab-panel" id="mods-tab-status" hidden>
      <div class="card" style="margin-bottom:14px">
        <div class="card-head"><span class="card-title">依赖图与运行状态</span><span class="card-sub" id="mods-deps-summary">—</span></div>
        <div class="hint" id="mods-root">mod 目录：—</div>
        <div class="hint" id="mods-events">—</div>
        <div class="hint" id="mods-unmet">—</div>
      </div>
    </div>`;

  $('#mods-refresh').addEventListener('click', (event) => {
    if (S.modsTab === 'market') {
      refreshModMarketStatus();
      if (modMarketState.tab !== 'settings') modMarketSearch(modMarketState.tab, event.currentTarget);
    } else {
      loadMods(event.currentTarget);
    }
  });
  $('#mods-tabs').addEventListener('click', (event) => {
    const tab = event.target.closest('button[data-mtab]');
    if (!tab) return;
    S.modsTab = tab.dataset.mtab;
    renderModsTab();
  });
  $('#mods-grid').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-mod-action]');
    if (!btn) return;
    modAction(btn.dataset.modAction, btn.dataset.modId, btn);
  });

  $('#mods-market-subtabs').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-msource]');
    if (!btn) return;
    switchMarketPage(btn.dataset.msource);
  });

  ['forge', 'nexus'].forEach((key) => {
    const prefix = `#mods-market-${key}`;
    $(`${prefix}-search`).addEventListener('click', (event) => modMarketSearch(key, event.currentTarget));
    $(`${prefix}-query`).addEventListener('keydown', (event) => {
      if (event.key === 'Enter') modMarketSearch(key, $(`${prefix}-search`));
    });
    $(`${prefix}-only`).addEventListener('change', () => modMarketSearch(key, $(`${prefix}-search`)));
    $(`${prefix}-sort`).addEventListener('change', () => modMarketSearch(key, $(`${prefix}-search`)));
    $(`${prefix}-prev`).addEventListener('click', () => modMarketSearch(key, null, modMarketState.pages[key].page - 1));
    $(`${prefix}-next`).addEventListener('click', () => modMarketSearch(key, null, modMarketState.pages[key].page + 1));
    $(`${prefix}-sync`).addEventListener('click', (event) => modCatalogSync(event.currentTarget));
  });

  $$('[data-market-update-all]').forEach((btn) => {
    btn.addEventListener('click', (event) => modMarketUpdate('all', event.currentTarget));
  });
  $('#mods-market-nexus-login').addEventListener('click', (event) => modMarketNexusLogin(event.currentTarget));

  $('#mods-market-sync').addEventListener('click', (event) => modCatalogSync(event.currentTarget));
  $('#mods-market-catalog').addEventListener('change', (event) => modCatalogSync(event.currentTarget, event.currentTarget.value));
  $('#mods-market-save').addEventListener('click', (event) => modMarketSaveConfig(event.currentTarget));
  $('#mods-market-install-direct').addEventListener('click', (event) => modMarketInstallDirect(event.currentTarget));
  $('#mods-market-direct').addEventListener('keydown', (event) => {
    if (event.key === 'Enter') modMarketInstallDirect($('#mods-market-install-direct'));
  });
  $('#mods-market-install-nxm').addEventListener('click', (event) => modMarketInstallNxm(event.currentTarget));
  $('#mods-market-nxm').addEventListener('keydown', (event) => {
    if (event.key === 'Enter') {
      event.preventDefault();
      modMarketInstallNxm($('#mods-market-install-nxm'));
    }
  });
  $('#mods-market-install-url').addEventListener('click', (event) => modMarketInstallUrl(event.currentTarget));
  $('#mods-market-direct-url').addEventListener('keydown', (event) => {
    if (event.key === 'Enter') modMarketInstallUrl($('#mods-market-install-url'));
  });
  $('#mods-tab-market').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-market-action]');
    if (!btn) return;
    if (btn.dataset.marketAction === 'install') {
      modMarketInstall(btn.dataset.marketSource, btn.dataset.marketId, btn, btn.dataset.marketName);
    }
  });

  $('#mods-filter').addEventListener('input', () => renderModsList());
  $('#mods-select-all').addEventListener('click', toggleModsSelection);
  $('#mods-batch-disable').addEventListener('click', (event) => modsBatchAction('disable', event.currentTarget));
  $('#mods-batch-delete').addEventListener('click', (event) => modsBatchAction('delete', event.currentTarget));
  $('#mods-trash-toggle').addEventListener('click', () => {
    const card = $('#mods-trash-card');
    card?.scrollIntoView({ block: 'start', behavior: 'smooth' });
    loadTrash();
  });
  $('#mods-trash-refresh').addEventListener('click', () => loadTrash());
  $('#mods-trash-clear').addEventListener('click', (event) => clearTrash(event.currentTarget));
  $('#mods-trash-list').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-trash-action]');
    if (!btn) return;
    trashAction(btn.dataset.trashAction, btn.dataset.trashFolder, btn.dataset.trashName, btn);
  });
  $('#mods-grid').addEventListener('change', (event) => {
    const box = event.target.closest('input[data-mod-select]');
    if (!box) return;
    if (box.checked) modsSelection.add(box.dataset.modSelect);
    else modsSelection.delete(box.dataset.modSelect);
    updateModsSelectionUI();
  });
  $('#mods-restart-now').addEventListener('click', (event) => restartServerNow(event.currentTarget));

  renderModsTab();
}

/** Switches the mod page between installed mods, the market and runtime status. */
function renderModsTab() {
  const installed = $('#mods-tab-installed');
  const market = $('#mods-tab-market');
  const status = $('#mods-tab-status');
  if (!installed || !market || !status) return;

  installed.hidden = S.modsTab !== 'installed';
  market.hidden = S.modsTab !== 'market';
  status.hidden = S.modsTab !== 'status';
  $$('#mods-tabs .tab').forEach((btn) => btn.classList.toggle('active', btn.dataset.mtab === S.modsTab));

  if (S.modsTab === 'market') switchMarketPage(modMarketState.tab);
  else loadMods();
}

/** Loads the SMAPI mod list and dependency summary from /api/mods. */
async function loadMods(sender) {
  setBusy(sender, true);
  try {
    const data = await api('/api/mods');
    setText('#mods-root', `mod 目录：${data.root || '—'}${data.enabled === false ? ' · 兼容层未启用' : ''}`);
    animateNumber('#mo-total', data.totals.total);
    animateNumber('#mo-loaded', data.totals.loaded);
    animateNumber('#mo-disabled', data.totals.disabled);
    animateNumber('#mo-failed', data.totals.failed);

    const events = data.events || {};
    setText('#mods-events',
      `运行 ${fmtDuration(data.uptimeSeconds || 0)} · UpdateTicked ${events.ticks || 0} · 每秒 tick ${events.seconds || 0} · ` +
      `DayStarted ${events.dayStarted || 0} · DayEnding ${events.dayEnding || 0} · Saved ${events.saved || 0} · ` +
      `PeerConnected ${events.peerConnected || 0} · Warped ${events.warped || 0} · 命令 ${data.totals.commands || 0}`);

    const market = data.market || {};
    const keyState = (configured, builtIn) => configured ? (builtIn ? '内置' : '已配置') : '未配置';
    setText('#mods-market-state', market.enabled === false
      ? '市场未启用'
      : `待更新 ${data.totals.updates || 0} 个 · Nexus ${keyState(market.nexusConfigured, market.nexusBuiltIn)} · ` +
        `CurseForge ${keyState(market.curseForgeConfigured, market.curseForgeBuiltIn)}`);
    refreshModMarketStatus();

    const mods = data.mods || [];
    const edges = mods.flatMap((mod) => (mod.dependencies || [])
      .filter((dep) => dep.satisfied && dep.providerVersion)
      .map((dep) => ({ target: dep.id, version: dep.providerVersion, owner: mod.name })));

    const providers = [];
    edges.forEach((edge) => {
      let entry = providers.find((item) => item.target.toLowerCase() === edge.target.toLowerCase());
      if (!entry) { entry = { target: edge.target, version: edge.version, owners: [] }; providers.push(entry); }
      entry.owners.push(edge.owner);
    });
    setText('#mods-deps-summary', providers.length
      ? `提供方 ${providers.length} 个 · 依赖边 ${edges.length} 条`
      : '没有已满足的依赖关系');
    const providedText = providers.length
      ? '依赖提供方：' + providers.map((item) => `${item.target} v${item.version} ← ${item.owners.join('、')}`).join(' · ')
      : '依赖提供方：—';

    const unmet = mods.flatMap((mod) => (mod.dependencies || [])
      .filter((dep) => !dep.satisfied)
      .map((dep) => `${mod.name} 需要 ${dep.id}${dep.minimumVersion ? ' ≥ ' + dep.minimumVersion : ''}：${dep.problem || '未满足'}`));
    const unmetNode = $('#mods-unmet');
    if (unmetNode) {
      unmetNode.textContent = unmet.length ? '未满足：' + unmet.join(' · ') : providedText;
      unmetNode.style.color = unmet.length ? 'var(--danger, #e5484d)' : '';
    }

    installedModsCache = mods;
    renderModsList();
    loadTrash();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(sender, false);
  }
}

const modsSelection = new Set();
let installedModsCache = [];

/** Renders the installed mod cards, honouring the filter box and the current selection. */
function renderModsList() {
  const grid = $('#mods-grid');
  if (!grid) return;

  const filter = ($('#mods-filter')?.value || '').trim().toLowerCase();
  const mods = installedModsCache.filter((mod) => {
    if (!filter) return true;
    return `${mod.name || ''} ${mod.id || ''} ${mod.author || ''} ${mod.folder || ''}`.toLowerCase().includes(filter);
  });

  for (const id of Array.from(modsSelection)) {
    if (!installedModsCache.some((mod) => mod.id === id))
      modsSelection.delete(id);
  }

  if (!mods.length) {
    grid.innerHTML = installedModsCache.length
      ? '<div class="card"><div class="empty">没有匹配的 mod，换个关键词试试</div></div>'
      : '<div class="card"><div class="empty">没有发现 mod：把文件夹放到 mods/ 下（需含 manifest.json）</div></div>';
    updateModsSelectionUI();
    return;
  }

  grid.innerHTML = mods.map((mod) => {
    const statusClass = mod.status === 'Loaded' ? 'ok' : mod.status === 'Disabled' ? 'muted' : mod.status === 'Stopped' ? 'muted' : 'danger';
    const statusText = mod.status === 'Loaded' ? '已加载' : mod.status === 'Disabled' ? '已禁用' : mod.status === 'Stopped' ? '未启动' : '失败';
    const toggle = mod.status === 'Disabled'
      ? `<button class="btn sm" data-mod-action="enable" data-mod-id="${esc(mod.id)}">启用</button>`
      : `<button class="btn sm" data-mod-action="disable" data-mod-id="${esc(mod.id)}">禁用</button>`;
    const updateButton = mod.updateAvailable
      ? `<button class="btn sm primary" data-mod-action="market-update" data-mod-id="${esc(mod.folder)}">更新到 v${esc(mod.latestVersion)}</button>`
      : '';
    const removeButton = `<button class="btn sm danger" data-mod-action="remove" data-mod-id="${esc(mod.id)}">删除</button>`;
    const configButton = `<button class="btn sm ghost" data-mod-action="config" data-mod-id="${esc(mod.folder)}">配置</button>`;
    const checked = modsSelection.has(mod.id) ? ' checked' : '';
    const dependencies = (mod.dependencies || []).map((dep) => {
      const mark = dep.satisfied ? '✓' : '✗';
      const version = dep.providerVersion ? `v${esc(dep.providerVersion)}` : '未安装';
      const required = dep.required ? '' : ' · 可选';
      return `<span class="badge ${dep.satisfied ? 'muted' : 'danger'}">${mark} ${esc(dep.id)}${dep.minimumVersion ? ' ≥ ' + esc(dep.minimumVersion) : ''} · ${version}${required}</span>`;
    }).join(' ') || '<span class="muted">无依赖</span>';
    const commands = (mod.commands || []).length
      ? `<div class="plugin-meta">命令：${(mod.commands || []).map((cmd) => `/${esc(cmd)}`).join(' ')}</div>`
      : '';
    const error = mod.error ? `<div class="plugin-error">${esc(mod.error)}</div>` : '';
    const description = mod.description ? `<div class="plugin-meta">${esc(mod.description)}</div>` : '';
    const meta = [mod.version ? `v${esc(mod.version)}` : '', mod.author ? esc(mod.author) : '', esc(mod.id)].filter(Boolean).join(' · ');

    return `<div class="plugin-card">
      <div class="plugin-head">
        <div style="display:flex;gap:10px;align-items:flex-start;min-width:0">
          <input type="checkbox" data-mod-select="${esc(mod.id)}"${checked} style="margin-top:3px" aria-label="选择 ${esc(mod.name)}">
          <div>
            <div class="plugin-title">${esc(mod.name)}</div>
            <div class="plugin-meta">${meta}</div>
          </div>
        </div>
        <span class="badge ${statusClass}">${statusText}</span>
      </div>
      ${error}
      ${description}
      ${commands}
      <div class="plugin-perms" style="flex-wrap:wrap;gap:4px">${dependencies}</div>
      <div class="plugin-path">${esc(mod.directoryPath)}</div>
      <div class="plugin-actions">${updateButton}${configButton}${toggle}${removeButton}</div>
    </div>`;
  }).join('');

  updateModsSelectionUI();
}

/** Keeps the batch buttons in sync with the selection. */
function updateModsSelectionUI() {
  const count = modsSelection.size;
  const all = $('#mods-select-all');
  const disable = $('#mods-batch-disable');
  const remove = $('#mods-batch-delete');
  if (all) all.textContent = count > 0 ? `取消全选（${count}）` : '全选';
  if (disable) disable.disabled = count === 0;
  if (remove) remove.disabled = count === 0;
}

function toggleModsSelection() {
  const filter = ($('#mods-filter')?.value || '').trim().toLowerCase();
  const visible = installedModsCache.filter((mod) => {
    if (!filter) return true;
    return `${mod.name || ''} ${mod.id || ''} ${mod.author || ''} ${mod.folder || ''}`.toLowerCase().includes(filter);
  });

  if (modsSelection.size > 0) {
    modsSelection.clear();
  } else {
    visible.forEach((mod) => modsSelection.add(mod.id));
  }
  renderModsList();
}

/** Bulk disable (moves to trash) or permanent delete for the selected mods. */
async function modsBatchAction(action, button) {
  const ids = Array.from(modsSelection);
  if (!ids.length) return;

  const disable = action === 'disable';
  const ok = await dialog({
    title: disable ? '批量禁用 mod' : '批量删除 mod',
    body: disable
      ? `将把选中的 ${ids.length} 个 mod 移入 <code>mods/.trash</code>，<b>重启服务端后</b>不再加载，可在「回收站」还原。确定吗？`
      : `将<b>永久删除</b>选中的 ${ids.length} 个 mod 目录（不可恢复），<b>重启服务端后</b>从内存移除。确定吗？`,
    confirm: disable ? '禁用' : '永久删除',
    danger: !disable
  });
  if (!ok) return;

  setBusy(button, true);
  let okCount = 0;
  const failures = [];
  try {
    for (const id of ids) {
      try {
        if (disable) {
          const result = await api('/api/mods/market/disable', { method: 'POST', body: { id }, timeout: 30000 });
          if (!result.ok) failures.push(`${id}：${result.message || '禁用失败'}`);
          else okCount++;
        } else {
          const result = await api('/api/mods/market/remove', { method: 'POST', body: { id } });
          if (!result.ok) failures.push(`${id}：${result.message || '删除失败'}`);
          else okCount++;
        }
      } catch (error) {
        failures.push(`${id}：${error.message}`);
      }
    }
  } finally {
    setBusy(button, false);
  }

  modsSelection.clear();
  toast(failures.length
    ? `完成 ${okCount} 个，失败 ${failures.length} 个：${failures.slice(0, 2).join('；')}`
    : `已${disable ? '禁用' : '删除'} ${okCount} 个 mod`, failures.length ? 'warn' : 'success', 6000);
  await loadMods();
}

/** Loads the trash list into the installed tab. */
async function loadTrash() {
  const list = $('#mods-trash-list');
  if (!list) return;

  try {
    const data = await api('/api/mods/trash');
    const entries = data.entries || [];
    setText('#mods-trash-count', `${data.count || 0} 项`);
    setText('#mods-trash-size', data.totalText || '0 B');

    if (!entries.length) {
      list.innerHTML = '<div class="hint" style="margin:0">回收站是空的。</div>';
      return;
    }

    list.innerHTML = entries.map((entry) => {
      const reason = entry.reason === 'disabled' ? '已禁用' : entry.reason === 'update' ? '被更新替换' : '已移除';
      const meta = [reason, entry.modId ? `#${esc(entry.modId)}` : '', entry.sizeText].filter(Boolean).join(' · ');
      return `<div class="list-row">
        <div style="min-width:0">
          <div>${esc(entry.name)}</div>
          <div class="hint" style="margin:0">${meta} · ${esc(entry.folder)}</div>
        </div>
        <div style="display:flex;gap:6px;flex-shrink:0">
          <button class="btn sm" data-trash-action="restore" data-trash-folder="${esc(entry.folder)}" data-trash-name="${esc(entry.name)}">还原</button>
          <button class="btn sm danger" data-trash-action="delete" data-trash-folder="${esc(entry.folder)}" data-trash-name="${esc(entry.name)}">删除</button>
        </div>
      </div>`;
    }).join('');
  } catch (error) {
    list.innerHTML = `<div class="hint" style="margin:0">读取回收站失败：${esc(error.message)}</div>`;
  }
}

/** Restore or permanently delete one trash entry. */
async function trashAction(action, folder, name, button) {
  if (!folder) return;

  if (action === 'delete') {
    const ok = await dialog({
      title: '删除回收站条目',
      body: `将<b>永久删除</b>回收站里的 <b>${esc(name || folder)}</b>（不可恢复）。确定吗？`,
      confirm: '永久删除',
      danger: true
    });
    if (!ok) return;
  }

  setBusy(button, true);
  try {
    const result = await api('/api/mods/trash', { method: 'POST', body: { action, folder } });
    toast(result.message || (result.ok ? '完成' : '操作失败'), result.ok ? 'success' : 'error', 5000);
    await loadTrash();
    if (action === 'restore') await loadMods();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/** Permanently delete every trash entry. */
async function clearTrash(button) {
  const ok = await dialog({
    title: '清空回收站',
    body: '将<b>永久删除</b><code>mods/.trash</code> 里的全部内容（不可恢复）。确定吗？',
    confirm: '清空',
    danger: true
  });
  if (!ok) return;

  setBusy(button, true);
  try {
    const result = await api('/api/mods/trash', { method: 'POST', body: { action: 'clear' } });
    toast(result.message || (result.ok ? '已清空' : '清空失败'), result.ok ? 'success' : 'error', 5000);
    await loadTrash();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/** Restart the server so installs/updates/removals take effect. */
async function restartServerNow(button) {
  const ok = await dialog({
    title: '重启服务端',
    body: '将保存世界并重启服务端进程（约 10 秒），玩家会短暂断线。确定吗？',
    confirm: '重启'
  });
  if (!ok) return;

  setBusy(button, true);
  try {
    const result = await api('/api/server/action', { method: 'POST', body: { action: 'restart' }, timeout: 15000 });
    toast(result.message || '正在重启服务端', 'success', 6000);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/** Enables or disables one mod through the console command bridge (restart required). */
/** Edits one SMAPI mod's config.json on the server; changes take effect after a restart. */
async function editModConfig(folder, button) {
  let data;
  try {
    data = await api(`/api/mods/config?folder=${encodeURIComponent(folder)}`);
  } catch (error) {
    toast(error.message, 'error');
    return;
  }
  if (!data.ok) {
    toast(data.error || '读取配置失败', 'error');
    return;
  }

  const body = `<div class="stack">
    <div class="hint">编辑 <code>${esc(data.path || '')}</code>${data.exists ? '' : '（文件不存在，保存后会创建）'}</div>
    <textarea class="input" id="mod-config-text" spellcheck="false" style="height:320px;font-family:var(--f-mono);font-size:12.5px">${esc(data.json || '')}</textarea>
    <div class="hint">需填写合法 JSON；保存后需重启服务端才会生效。</div>
  </div>`;

  const promise = dialog({ title: `mod 配置：${data.name}`, body, confirm: '保存' });
  const area = $('#mod-config-text');
  if (!(await promise)) return;

  const json = area ? area.value : '';
  setBusy(button, true);
  try {
    const result = await api('/api/mods/config', { method: 'POST', body: { folder, json }, timeout: 30000 });
    toast(result.message || (result.ok ? '配置已保存' : '保存失败'), result.ok ? 'success' : 'error', 6000);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function modAction(action, id, button) {
  if (!id) return;

  if (action === 'config') {
    await editModConfig(id, button);
    return;
  }

  if (action === 'market-update') {
    await modMarketUpdate(id, button);
    return;
  }

  if (action === 'remove') {
    const ok = await dialog({
      title: '永久删除 mod',
      body: `将<b>永久删除</b> <b>${esc(id)}</b> 的 mod 目录（不可恢复），<b>重启服务端后</b>从内存移除。确定吗？`,
      confirm: '永久删除',
      danger: true
    });
    if (!ok) return;

    setBusy(button, true);
    try {
      const result = await api('/api/mods/market/remove', { method: 'POST', body: { id } });
      toast(result.message || (result.ok ? '已删除' : '删除失败'), result.ok ? 'success' : 'error', 5000);
      await loadMods();
    } catch (error) {
      toast(error.message, 'error');
    } finally {
      setBusy(button, false);
    }
    return;
  }

  const verb = action === 'enable' ? '启用' : '禁用';
  const ok = await dialog({
    title: `${verb} mod`,
    body: action === 'disable'
      ? `将把 <b>${esc(id)}</b> 移入 <code>mods/.trash</code>（可在「回收站」还原），<b>重启服务端后</b>不再加载。确定吗？`
      : `将把 <b>${esc(id)}</b> 从回收站还原到 mods/，<b>重启服务端后</b>生效。确定吗？`,
    confirm: verb
  });
  if (!ok) return;

  setBusy(button, true);
  try {
    const result = await api(`/api/mods/market/${action}`, { method: 'POST', body: { id }, timeout: 30000 });
    toast(result.message || `已${verb} ${id}`, result.ok ? 'success' : 'error', 6000);
    await loadMods();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/* ------------------------------------------------------------------ mod market */
const modMarketState = {
  tab: 'forge',
  pageSize: 12,
  nexusConfigured: false,
  pages: {
    forge: { query: '', page: 1, total: 0, sort: 'popular', only: 'all' },
    nexus: { query: '', page: 1, total: 0, sort: 'popular', only: 'all' }
  }
};

/** Switches the market between the Forge page, the Nexus page and the settings page. */
function switchMarketPage(key, silent) {
  if (!['forge', 'nexus', 'settings'].includes(key)) key = 'forge';
  modMarketState.tab = key;
  $$('#mods-market-subtabs .tab').forEach((tab) => tab.classList.toggle('active', tab.dataset.msource === key));
  ['forge', 'nexus', 'settings'].forEach((item) => {
    const panel = $(`#mods-market-page-${item}`);
    if (panel) panel.hidden = item !== key;
  });
  if (key !== 'settings' && !silent) modMarketSearch(key);
}
let modMarketWasBusy = false;
let modCatalogWasSyncing = false;
let modMarketPollStarted = false;
let modMarketPollTimer = null;
let globalProgressState = 'hidden';
let globalProgressTimer = null;

/** Poll the market task: fast (0.7s) while busy/syncing so progress stays smooth, 2s when idle. */
function startModMarketPolling() {
  if (modMarketPollStarted) return;
  modMarketPollStarted = true;
  const tick = async () => {
    const status = await refreshModMarketStatus();
    const active = !!(status && (status.busy || status.catalog?.syncing || status.catalog?.nexus?.syncing));
    modMarketPollTimer = setTimeout(tick, active ? 700 : 2000);
  };
  tick();
}

/** Floating progress panel, visible on every page while a mod task runs. */
function updateGlobalProgress(status) {
  const box = $('#global-progress');
  if (!box) return;
  const percent = Math.max(0, Math.min(100, Number(status.percent) || 0));

  if (status.busy) {
    clearTimeout(globalProgressTimer);
    globalProgressState = 'busy';
    box.hidden = false;
    setText('#gp-title', 'mod 下载中');
    setText('#gp-percent', `${percent}%`);
    setText('#gp-stage', status.stage || '准备中…');
    const fill = $('#gp-fill');
    if (fill) fill.style.width = `${percent}%`;
    return;
  }

  if (globalProgressState !== 'busy') return;
  globalProgressState = 'done';
  setText('#gp-title', 'mod 任务完成');
  setText('#gp-percent', `${percent || 100}%`);
  setText('#gp-stage', status.message || '已完成');
  const fill = $('#gp-fill');
  if (fill) fill.style.width = `${percent || 100}%`;
  clearTimeout(globalProgressTimer);
  globalProgressTimer = setTimeout(() => {
    box.hidden = true;
    globalProgressState = 'hidden';
  }, 6000);
}

/** Always-visible progress strip inside the market card (downloads and catalogue sync). */
function updateMarketProgress(status) {
  const fill = $('#mods-market-progress-fill');
  const syncingForge = !!status.catalog?.syncing;
  const syncingNexus = !!status.catalog?.nexus?.syncing;

  if (status.busy) {
    const percent = Math.max(0, Math.min(100, Number(status.percent) || 0));
    setText('#mods-market-progress-text', `进行中：${status.stage || '下载'}`);
    setText('#mods-market-progress-percent', `${percent}%`);
    if (fill) {
      fill.classList.remove('idle');
      fill.style.width = `${percent}%`;
    }
    return;
  }

  if (syncingForge || syncingNexus) {
    const percent = Math.max(0, Math.min(100,
      Number(syncingForge ? status.catalog?.percent : status.catalog?.nexus?.percent) || 0));
    setText('#mods-market-progress-text', `正在同步 ${syncingForge ? 'Forge' : 'Nexus'} 目录`);
    setText('#mods-market-progress-percent', `${percent}%`);
    if (fill) {
      fill.classList.remove('idle');
      fill.style.width = `${percent}%`;
    }
    return;
  }

  setText('#mods-market-progress-text', status.message || '空闲（没有正在进行的任务）');
  setText('#mods-market-progress-percent', '—');
  if (fill) {
    fill.classList.add('idle');
    fill.style.width = '0%';
  }
}

/** Ask the server to mirror the Forge catalogue now, optionally switching the line. */
async function modCatalogSync(button, source) {
  setBusy(button, true);
  try {
    const body = source ? { source } : {};
    const result = await api('/api/mods/market/sync', { method: 'POST', body, timeout: 20000 });
    toast(result.message || (result.ok ? '已开始同步 Forge / Nexus 目录' : '同步失败'), result.ok ? 'success' : 'error', 6000);
    refreshModMarketStatus();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/** Refresh the market summary plus both progress indicators. */
async function refreshModMarketStatus() {
  let status;
  try {
    status = await api('/api/mods/market/status');
  } catch {
    return null;
  }

  const updates = status.updates || [];
  const nexusCatalog = status.catalog?.nexus;
  modMarketState.nexusConfigured = !!status.sources?.nexus;
  const keyState = (configured, builtIn) => configured ? (builtIn ? '内置' : '已配置') : '未配置';
  const catalogParts = [];
  if (status.catalog?.count) catalogParts.push(`Forge ${status.catalog.count} 条`);
  else if (status.catalog?.syncing) catalogParts.push('Forge 同步中');
  if (nexusCatalog?.count) catalogParts.push(`Nexus ${nexusCatalog.count} 条`);
  else if (nexusCatalog?.syncing) catalogParts.push('Nexus 同步中');
  const parts = [
    status.enabled ? '市场已启用' : '市场未启用',
    ...(catalogParts.length ? catalogParts : ['目录未同步']),
    `待更新 ${updates.length}`
  ];
  setText('#mods-market-state', parts.join(' · '));
  setText('#mods-market-catalog-info',
    `Forge：${status.catalog?.summary || '未同步'}；Nexus：${nexusCatalog?.summary || '未同步'}`);
  setText('#mods-market-keyhint',
    `Forge ${keyState(status.sources?.curseForge, status.sources?.curseForgeBuiltIn)} · ` +
    `Nexus ${keyState(status.sources?.nexus, status.sources?.nexusBuiltIn)}${status.sources?.nexus ? '' : '（仅浏览）'} · ` +
    `${status.lastCheckSummary || '尚未检查更新'} · 检查间隔 ${status.updateCheckHours || 0} 小时 · ` +
    `Nexus 内置浏览器：${status.offline ? '服务端离线' : (status.nexusBrowser?.available ? '可用' : '不可用（需 WebView2）')}`);
  updateGlobalProgress(status);
  updateMarketProgress(status);
  setRestartBanner(status.restartPending);

  const lineSelect = $('#mods-market-catalog');
  if (lineSelect && status.catalog?.line) {
    lineSelect.value = status.catalog.line;
    const gitee = lineSelect.querySelector('option[value="gitee"]');
    if (gitee) {
      gitee.disabled = !status.catalog.giteeConfigured;
      gitee.textContent = status.catalog.giteeConfigured ? '线路：Gitee' : '线路：Gitee（未配置）';
    }
  }

  const catalogSyncing = !!status.catalog?.syncing || !!status.catalog?.nexus?.syncing;
  if (modCatalogWasSyncing && !catalogSyncing &&
      ((status.catalog?.count || 0) > 0 || (nexusCatalog?.count || 0) > 0)) {
    setTimeout(() => {
      const active = modMarketState.tab;
      if (active !== 'settings' && $(`#mods-market-${active}-results`)) {
        modMarketSearch(active, null, modMarketState.pages[active].page, true);
      }
    }, 400);
  }
  modCatalogWasSyncing = catalogSyncing;

  if (modMarketWasBusy && !status.busy) {
    setTimeout(() => {
      if ($('#mods-grid')) loadMods();
      const active = modMarketState.tab;
      if (active !== 'settings' && $(`#mods-market-${active}-results`)) {
        modMarketSearch(active, null, modMarketState.pages[active].page, true);
      }
    }, 600);
  }
  modMarketWasBusy = status.busy;
  return status;
}

/** Shows or hides the "restart to apply" banner on the mod page. */
function setRestartBanner(pending) {
  const banner = $('#mods-restart-banner');
  if (banner) banner.hidden = !pending;
}

/** Search one market page (forge/nexus) and render its compact cards. */
async function modMarketSearch(key, button, page, silent) {
  if (!['forge', 'nexus'].includes(key)) key = modMarketState.tab === 'nexus' ? 'nexus' : 'forge';
  const state = modMarketState.pages[key];
  const prefix = `#mods-market-${key}`;
  const query = ($(`${prefix}-query`)?.value || '').trim();
  const sort = $(`${prefix}-sort`)?.value || 'popular';
  const only = $(`${prefix}-only`)?.value || 'all';
  const grid = $(`${prefix}-results`);
  const nextPage = Math.max(1, Number(page) || 1);

  state.query = query;
  state.sort = sort;
  state.only = only;

  if (!silent && grid) {
    grid.innerHTML = '<div class="card"><div class="loading-block"><div class="spinner"></div></div></div>';
  }

  setBusy(button, true);
  try {
    const source = key === 'nexus' ? 'Nexus' : 'CurseForge';
    const url = `/api/mods/market/search?q=${encodeURIComponent(query)}&source=${encodeURIComponent(source)}` +
      `&page=${nextPage}&pageSize=${modMarketState.pageSize}` +
      `&sort=${encodeURIComponent(sort)}&only=${encodeURIComponent(only)}`;
    const data = await api(url);
    state.page = Number(data.page) || nextPage;
    state.total = Number(data.total) || 0;
    setText(`${prefix}-errors`, (data.errors || []).join(' · '));
    setRestartBanner(data.restartPending);
    renderMarketResults(key, data.results || []);
    renderMarketPager(key);
    if (page && grid) grid.scrollIntoView({ block: 'start', behavior: 'smooth' });
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/** Renders one market page's compact rows (thumbnail + info + actions). */
function renderMarketResults(key, results) {
  const grid = $(`#mods-market-${key}-results`);
  if (!grid) return;

  if (!results.length) {
    grid.innerHTML = '<div class="card"><div class="empty">没有找到 mod</div></div>';
    return;
  }

  grid.innerHTML = results.map((item) => {
    const meta = [
      `<span>${esc(item.source)}</span>`,
      item.version ? `<span>v${esc(item.version)}</span>` : '',
      item.author ? `<span>${esc(item.author)}</span>` : '',
      `<span>#${esc(item.modId)}</span>`,
      Number(item.downloads) > 0 ? `<span>⬇ ${fmtCompact(item.downloads)}</span>` : ''
    ].filter(Boolean).join('');
    const badge = item.updateAvailable
      ? '<span class="badge ok">可更新</span>'
      : item.installed ? '<span class="badge muted">已安装</span>' : '';
    const page = item.pageUrl
      ? `<a class="btn sm ghost" href="${esc(item.pageUrl)}" target="_blank" rel="noreferrer">页面</a>`
      : '';
    let action = '';
    if (item.requiresKey) {
      action = '<button class="btn sm ghost" disabled title="Nexus 安装需要免费的 API Key 读取文件列表；下载会自动用内置浏览器模拟点击完成，无需 Premium">需 Nexus Key</button>';
    } else if (!(item.installed && !item.updateAvailable)) {
      action = `<button class="btn sm primary" data-market-action="install" data-market-source="${esc(item.source)}" data-market-id="${esc(item.modId)}" data-market-name="${esc(item.name)}">${item.installed ? '更新' : '安装'}</button>`;
    }
    const thumb = item.imageUrl
      ? `<img class="market-thumb" src="${esc(item.imageUrl)}" alt="" loading="lazy">`
      : `<div class="market-thumb fallback">${esc((item.name || '?').slice(0, 1).toUpperCase())}</div>`;

    return `<div class="market-card">
      ${thumb}
      <div class="market-body">
        <div class="market-title">${esc(item.name)}${badge}</div>
        <div class="market-meta">${meta}</div>
        ${item.summary ? `<div class="market-summary">${esc(item.summary)}</div>` : ''}
      </div>
      <div class="market-actions">${action}${page}</div>
    </div>`;
  }).join('');
}

/** Updates one market page's pager. */
function renderMarketPager(key) {
  const state = modMarketState.pages[key];
  const prefix = `#mods-market-${key}`;
  const pager = $(`${prefix}-pager`);
  const info = $(`${prefix}-pageinfo`);
  const prev = $(`${prefix}-prev`);
  const next = $(`${prefix}-next`);
  if (!pager) return;

  const totalPages = Math.max(1, Math.ceil(state.total / modMarketState.pageSize));
  pager.hidden = state.total === 0;
  if (info) info.textContent = `第 ${state.page} / ${totalPages} 页 · 共 ${state.total} 个 mod`;
  if (prev) prev.disabled = state.page <= 1;
  if (next) next.disabled = state.page >= totalPages;
}

/** Download and install one market mod; a restart is required afterwards. */
async function modMarketInstall(source, modId, button, name) {
  if (source === 'Nexus' && !modMarketState.nexusConfigured) {
    toast('Nexus 安装需要免费的 Nexus API Key：先在「市场设置」里填写（Key 只用于读取文件列表；下载会自动用内置浏览器模拟点击，无需 Premium）。', 'error', 8000);
    return;
  }

  const label = name ? `<b>${esc(name)}</b>（${esc(modId)}）` : `<code>${esc(modId)}</code>`;
  const ok = await dialog({
    title: '安装 mod',
    body: `将从 <b>${esc(source)}</b> 下载 ${label} 并解压到 mods/，<b>重启服务端后生效</b>。确定吗？`,
    confirm: '安装'
  });
  if (!ok) return;

  setBusy(button, true);
  try {
    const result = await api('/api/mods/market/install', { method: 'POST', body: { source, modId }, timeout: 30000 });
    toast(result.message || (result.ok ? '已开始安装' : '安装失败'), result.ok ? 'success' : 'error', 6000);
    refreshModMarketStatus();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/** Install a mod by id / page URL; supports CurseForge, `Nexus:12345` and `nxm://` input. */
async function modMarketInstallDirect(button) {
  const value = ($('#mods-market-direct')?.value || '').trim();
  if (!value) {
    toast('请输入 mod ID、Nexus:12345 或页面链接', 'error');
    return;
  }

  if (/^nxm:\/\//i.test(value)) {
    await modMarketInstallNxm(button, value);
    const directInput = $('#mods-market-direct');
    if (directInput) directInput.value = '';
    return;
  }

  const cfPrefixed = value.match(/^(?:curseforge|cf)\s*:\s*(.+)$/i);
  const nexusId = parseNexusInput(value);
  await modMarketInstall(cfPrefixed ? 'CurseForge' : (nexusId ? 'Nexus' : 'CurseForge'),
    cfPrefixed ? cfPrefixed[1].trim() : (nexusId || value), button);
  const input = $('#mods-market-direct');
  if (input) input.value = '';
}

/** Install one Nexus file from a pasted nxm:// link (free Nexus accounts work via key/expires). */
async function modMarketInstallNxm(button, value) {
  const input = $('#mods-market-nxm');
  const link = String(value ?? input?.value ?? '').trim();
  if (!link) {
    toast('请粘贴 nxm:// 链接', 'error');
    return;
  }

  setBusy(button, true);
  try {
    const result = await api('/api/mods/market/install-nxm', {
      method: 'POST',
      body: { nxm: link },
      timeout: 30000
    });
    toast(result.message || '已开始通过 NXM 安装', 'success', 7000);
    if (input) input.value = '';
    refreshModMarketStatus();
  } catch (error) {
    toast(error.message, 'error', 8000);
  } finally {
    setBusy(button, false);
  }
}

/** Install a Nexus archive from a browser-generated signed CDN URL (no API key). */
async function modMarketInstallUrl(button) {
  const input = $('#mods-market-direct-url');
  const url = (input?.value || '').trim();
  if (!url) {
    toast('请粘贴 Nexus 签名直链', 'error');
    return;
  }

  setBusy(button, true);
  try {
    const result = await api('/api/mods/market/install-url', {
      method: 'POST',
      body: { url },
      timeout: 30000
    });
    toast(result.message || '已开始通过签名直链安装', 'success', 7000);
    if (input) input.value = '';
    refreshModMarketStatus();
  } catch (error) {
    toast(error.message, 'error', 8000);
  } finally {
    setBusy(button, false);
  }
}

/** Opens the server-side WebView2 window so the operator can log in to Nexus once. */
async function modMarketNexusLogin(button) {
  setBusy(button, true);
  try {
    const result = await api('/api/mods/market/nexus/browser', {
      method: 'POST',
      body: { action: 'open' },
      timeout: 60000
    });
    toast(result.message || (result.ok ? '已打开 Nexus 登录窗口' : '无法打开 Nexus 登录窗口'), result.ok ? 'success' : 'error', 8000);
    refreshModMarketStatus();
  } catch (error) {
    toast(error.message, 'error', 8000);
  } finally {
    setBusy(button, false);
  }
}

/** Accepts a bare Nexus tail id (19508), `Nexus:12345` and nexusmods.com/stardewvalley/mods/12345 URLs. */
function parseNexusInput(value) {
  const text = String(value || '').trim();
  if (/^\d+$/.test(text)) return text;
  const prefixed = text.match(/^nexus\s*:\s*(\d+)$/i);
  if (prefixed) return prefixed[1];
  const url = text.match(/nexusmods\.com\/stardewvalley\/mods\/(\d+)/i);
  return url ? url[1] : '';
}

/** Update one mod (folder id) or every market-installed mod. */
async function modMarketUpdate(id, button) {
  const scope = !id || id === 'all' ? '全部通过市场安装的 mod' : `mod ${id}`;
  const ok = await dialog({
    title: '更新 mod',
    body: `将检查并更新${esc(scope)}，旧版本保留在 <code>mods/.trash</code>，<b>重启服务端后生效</b>。确定吗？`,
    confirm: '更新'
  });
  if (!ok) return;

  setBusy(button, true);
  try {
    const result = await api('/api/mods/market/update', {
      method: 'POST',
      body: { id: id === 'all' ? '' : (id || '') },
      timeout: 30000
    });
    toast(result.message || (result.ok ? '已开始更新' : '更新失败'), result.ok ? 'success' : 'error', 6000);
    refreshModMarketStatus();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/** Persist API keys / update cadence to config.json. */
async function modMarketSaveConfig(button) {
  const body = {};
  const nexus = ($('#mods-market-nexus')?.value || '').trim();
  const curse = ($('#mods-market-curse')?.value || '').trim();
  const hours = $('#mods-market-hours')?.value;

  if (nexus) body.nexusApiKey = nexus;
  if (curse) body.curseForgeApiKey = curse;
  if (hours !== '' && hours !== undefined && hours !== null) body.updateCheckHours = Number(hours);

  setBusy(button, true);
  try {
    const result = await api('/api/mods/market/config', { method: 'POST', body });
    toast(result.message || (result.ok ? '已保存' : '保存失败'), result.ok ? 'success' : 'error', 5000);
    if (result.ok) {
      const nexusInput = $('#mods-market-nexus');
      const curseInput = $('#mods-market-curse');
      if (nexusInput) nexusInput.value = '';
      if (curseInput) curseInput.value = '';
      refreshModMarketStatus();
    }
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function pluginAction(action, name, button) {
  if (!name) return;

  if (action === 'info') { await pluginOutputAction('info', name, `插件详情：${name}`); return; }
  if (action === 'config') { await pluginConfigDialog(name); return; }
  if (action === 'permissions') { await pluginPermissionsDialog(name); return; }
  if (action === 'logs') { await pluginLogsDialog(name); return; }
  if (action === 'panels') { openPluginsPanels(name); return; }

  if (action === 'delete') {
    const ok = await dialog({
      title: '删除插件',
      body: `将删除插件包 <b>${esc(name)}</b>（数据目录保留），确定吗？`,
      confirm: '删除',
      danger: true
    });
    if (!ok) return;
  }

  setBusy(button, true);
  try {
    const result = await api('/api/plugins/action', { method: 'POST', body: { action, name }, timeout: 120000 });
    if (result.output) {
      await showOutput(`插件 ${action}：${name}`, result.output);
    } else {
      toast(result.message || (result.ok ? '操作完成' : '操作失败'), result.ok ? 'success' : 'error', 4000);
    }
    await loadPlugins();
    if (action === 'update') setTimeout(() => loadPlugins(), 2500);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function pluginConfigDialog(name) {
  let text = '{}';
  let schema = [];
  let permissions = [];
  try {
    const data = await api(`/api/plugins/config?name=${encodeURIComponent(name)}`);
    if (!data.ok) {
      toast(data.error || '读取插件配置失败', 'error');
      return;
    }
    text = data.json || '{}';
    schema = data.schema || [];
    permissions = data.permissions || [];
  } catch (error) {
    toast(error.message, 'error');
    return;
  }

  let values = {};
  let parsed = true;
  try {
    values = JSON.parse(text) || {};
  } catch {
    parsed = false;
    values = {};
  }

  const useForm = schema.length > 0 && parsed && typeof values === 'object' && !Array.isArray(values);
  const permissionLine = permissions.length
    ? `<div class="hint">权限：${permissions.map((item) => `<span class="badge muted">${esc(item)}</span>`).join(' ')}</div>`
    : '';

  let body;
  if (useForm) {
    const groups = [];
    const groupMap = new Map();
    schema.forEach((field, index) => {
      const group = field.group || '';
      if (!groupMap.has(group)) {
        groupMap.set(group, []);
        groups.push(group);
      }
      groupMap.get(group).push({ field, index });
    });
    const controls = groups.map((group) => {
      const inner = groupMap.get(group).map(({ field, index }) => {
        const value = values[field.key] !== undefined ? values[field.key] : field.default;
        return pluginConfigFieldHtml(field, value, index);
      }).join('');
      return `${group ? `<div class="config-group-name">${esc(group)}</div>` : ''}${inner}`;
    }).join('');
    body = `<div class="stack" id="plugin-config-form">
      ${permissionLine}
      ${controls}
      <div class="hint">保存后会尝试重载插件以应用配置。</div>
      <details><summary class="hint">原始 JSON</summary><pre class="pre" id="plugin-config-preview">${esc(JSON.stringify(values, null, 2))}</pre></details>
    </div>`;
  } else {
    body = `<div class="stack">
      ${permissionLine}
      <textarea class="input" id="plugin-config-text" spellcheck="false" style="height:320px;font-family:var(--f-mono);font-size:12.5px">${esc(text)}</textarea>
      <div class="hint">保存后会尝试重载插件以应用配置。</div>
    </div>`;
  }

  const promise = dialog({ title: `插件配置：${name}`, body, confirm: '保存' });

  const updatePreview = () => {
    const preview = $('#plugin-config-preview');
    if (preview) preview.textContent = JSON.stringify(values, null, 2);
  };

  if (useForm) {
    schema.forEach((field, index) => {
      const node = document.querySelector(`[data-config-index="${index}"]`);
      if (!node) return;

      if (field.type === 'boolean') {
        values[field.key] = node.checked;
        node.addEventListener('change', () => {
          values[field.key] = node.checked;
          updatePreview();
        });
      } else if (field.type === 'number' || field.type === 'integer') {
        node.addEventListener('input', () => {
          values[field.key] = node.value === '' ? null : Number(node.value);
          updatePreview();
        });
        if (node.value !== '') values[field.key] = Number(node.value);
      } else {
        node.addEventListener('input', () => {
          values[field.key] = node.value;
          updatePreview();
        });
        node.addEventListener('change', () => {
          values[field.key] = node.value;
          updatePreview();
        });
        values[field.key] = node.value;
      }
    });
  } else {
    const area = $('#plugin-config-text');
    if (area) {
      text = area.value;
      area.addEventListener('input', () => { text = area.value; });
    }
  }

  if (!(await promise)) return;

  if (useForm) text = JSON.stringify(values, null, 2);

  try {
    const result = await api('/api/plugins/config', {
      method: 'POST',
      body: { name, json: text },
      timeout: 90000
    });
    toast(result.message || result.error || (result.ok ? '已保存' : '保存失败'), result.ok ? 'success' : 'error', 6000);
    if (result.ok) await loadPlugins();
  } catch (error) {
    toast(error.message, 'error');
  }
}

function permissionBadge(player) {
  return `<span class="badge muted" data-perm-badge="${esc(player)}">${esc(player)} <button class="btn sm ghost" data-perm-revoke="${esc(player)}" title="撤销">×</button></span>`;
}

async function pluginPermissionsDialog(name) {
  let data;
  try {
    data = await api(`/api/plugins/permissions?name=${encodeURIComponent(name)}`);
  } catch (error) {
    toast(error.message, 'error');
    return;
  }
  if (!data.ok) {
    toast(data.error || '读取权限失败', 'error');
    return;
  }

  const nodes = data.nodes || [];
  if (!nodes.length) {
    await dialog({
      title: `插件权限：${name}`,
      body: '<div class="empty">该插件没有注册权限节点。</div>',
      confirm: '关闭',
      hideCancel: true
    });
    return;
  }

  const grantMap = {};
  (data.grants || []).forEach((entry) => { grantMap[entry.node] = entry.players || []; });

  const rows = nodes.map((node) => {
    const players = grantMap[node.node] || [];
    const badges = players.map(permissionBadge).join('') || '<span class="hint" data-perm-empty>无单独授权</span>';
    return `<div class="setting" data-perm-node="${esc(node.node)}">
      <div class="setting-main">
        <div class="setting-key">${esc(node.node)}</div>
        <div class="setting-label">${esc(node.description || node.node)} <span class="badge ${node.defaultValue ? 'muted' : 'warn'}">${node.defaultValue ? '默认允许' : '默认拒绝'}</span></div>
      </div>
      <div class="setting-control">
        <div class="plugin-perms" data-perm-grants>${badges}</div>
        <div class="row" style="gap:6px;margin-top:6px">
          <input class="input" placeholder="玩家名" data-perm-player style="max-width:160px">
          <button class="btn sm" data-perm-grant>授权</button>
        </div>
      </div>
    </div>`;
  }).join('');

  const promise = dialog({
    title: `插件权限：${name}`,
    body: `<div class="stack">${rows}</div>`,
    confirm: '关闭',
    hideCancel: true
  });

  document.querySelectorAll('[data-perm-node]').forEach((row) => {
    const node = row.dataset.permNode;
    const container = row.querySelector('[data-perm-grants]');
    const input = row.querySelector('[data-perm-player]');
    const grantButton = row.querySelector('[data-perm-grant]');

    const hasBadge = (player) => Array.from(container.querySelectorAll('[data-perm-badge]'))
      .some((badge) => badge.dataset.permBadge.toLowerCase() === player.toLowerCase());

    grantButton?.addEventListener('click', async () => {
      const player = (input?.value || '').trim();
      if (!player) {
        toast('请输入玩家名', 'error');
        return;
      }
      setBusy(grantButton, true);
      try {
        const result = await api('/api/plugins/permissions', {
          method: 'POST',
          body: { name, action: 'grant', player, node }
        });
        toast(result.message || result.error || '操作完成', result.ok ? 'success' : 'error');
        if (result.ok) {
          container.querySelector('[data-perm-empty]')?.remove();
          if (!hasBadge(player))
            container.insertAdjacentHTML('beforeend', permissionBadge(player));
          if (input) input.value = '';
        }
      } catch (error) {
        toast(error.message, 'error');
      } finally {
        setBusy(grantButton, false);
      }
    });

    container?.addEventListener('click', async (event) => {
      const button = event.target.closest('[data-perm-revoke]');
      if (!button) return;
      const player = button.dataset.permRevoke;
      setBusy(button, true);
      try {
        const result = await api('/api/plugins/permissions', {
          method: 'POST',
          body: { name, action: 'revoke', player, node }
        });
        toast(result.message || result.error || '操作完成', result.ok ? 'success' : 'error');
        if (result.ok) {
          button.closest('[data-perm-badge]')?.remove();
          if (!container.querySelector('[data-perm-badge]'))
            container.innerHTML = '<span class="hint" data-perm-empty>无单独授权</span>';
        }
      } catch (error) {
        toast(error.message, 'error');
      } finally {
        setBusy(button, false);
      }
    });
  });

  await promise;
}

function pluginConfigFieldHtml(field, value, index) {
  const key = field.key || '';
  const type = (field.type || 'text').toLowerCase();
  const placeholder = field.placeholder ? ` placeholder="${esc(field.placeholder)}"` : '';
  let control;

  if (type === 'boolean') {
    const checked = value === true || value === 'true' ? 'checked' : '';
    control = `<label class="hint"><input type="checkbox" data-config-index="${index}" ${checked}> 启用</label>`;
  } else if (type === 'choice' && (field.choices || []).length) {
    const options = (field.choices || []).map((choice) =>
      `<option value="${esc(choice)}" ${String(choice) === String(value ?? '') ? 'selected' : ''}>${esc(choice)}</option>`).join('');
    control = `<select class="select" data-config-index="${index}">${options}</select>`;
  } else if (type === 'number' || type === 'integer') {
    const min = field.min !== null && field.min !== undefined ? `min="${field.min}"` : '';
    const max = field.max !== null && field.max !== undefined ? `max="${field.max}"` : '';
    const step = type === 'integer' ? 'step="1"' : 'step="any"';
    control = `<input class="input" type="number" ${min} ${max} ${step}${placeholder} data-config-index="${index}" value="${esc(value ?? '')}">`;
  } else if (type === 'json') {
    control = `<textarea class="input" spellcheck="false" style="height:100px;font-family:var(--f-mono)"${placeholder} data-config-index="${index}">${esc(typeof value === 'string' ? value : JSON.stringify(value ?? null, null, 2))}</textarea>`;
  } else if (field.multiline) {
    control = `<textarea class="input" spellcheck="false" style="height:88px"${placeholder} data-config-index="${index}">${esc(value ?? '')}</textarea>`;
  } else {
    const inputType = field.secret ? 'password' : 'text';
    control = `<input class="input" type="${inputType}"${placeholder} data-config-index="${index}" value="${esc(value ?? '')}">`;
  }

  return `<div class="setting">
    <div class="setting-main">
      <div class="setting-key">${esc(key)}</div>
      <div class="setting-label">${esc(field.label || key)} ${field.required ? '<span class="badge warn">必填</span>' : ''} ${field.secret ? '<span class="badge muted">密文</span>' : ''}</div>
      ${field.description ? `<div class="setting-hint">${esc(field.description)}</div>` : ''}
    </div>
    <div class="setting-control">${control}</div>
  </div>`;
}

async function pluginLogsDialog(name) {
  try {
    const data = await api(`/api/plugins/logs?name=${encodeURIComponent(name)}`, { timeout: 20000 });
    const lines = data.lines || [];
    await dialog({
      title: `插件日志：${name}`,
      body: `<pre class="pre">${esc(lines.length ? lines.join('\n') : '（暂无日志）')}</pre>`,
      confirm: '关闭',
      hideCancel: true
    });
  } catch (error) {
    toast(error.message, 'error');
  }
}

async function pluginOutputAction(action, name, title, value = '') {
  try {
    const result = await api('/api/plugins/action', {
      method: 'POST',
      body: { action, name, value },
      timeout: 180000
    });
    await showOutput(title, result.output || [result.message || result.error || '（无输出）']);
    if (action === 'install') toast(result.ok ? '安装请求已提交' : '安装失败', result.ok ? 'success' : 'error');
  } catch (error) {
    toast(error.message, 'error');
  }
}

async function showOutput(title, lines) {
  await dialog({
    title,
    body: `<pre class="pre">${esc((lines || []).join('\n'))}</pre>`,
    confirm: '关闭',
    hideCancel: true
  });
}

/* ------------------------------------------------------------------ backups */
function viewBackups(root, embedded = false) {
  const actions = `
    <button class="btn" id="backup-refresh">刷新</button>
    <button class="btn primary" id="backup-create">立即备份</button>
    <button class="btn" id="backup-upload">上传备份</button>
    <input type="file" id="backup-file" accept=".zip" hidden>`;

  root.innerHTML = `
    ${sectionHeader('备份', '世界快照的创建、校验与恢复', actions, embedded)}
    <div class="card" style="padding:0">
      <div class="table-wrap">
        <table class="tbl">
          <thead><tr><th>文件</th><th class="num">大小</th><th>时间</th><th>操作</th></tr></thead>
          <tbody id="backups-body"><tr><td colspan="4"><div class="loading-block"><div class="spinner"></div></div></td></tr></tbody>
        </table>
      </div>
      <div class="card-foot"><span class="hint" id="backup-root">备份目录：—</span></div>
    </div>`;

  $('#backup-refresh').addEventListener('click', (event) => loadBackups(event.currentTarget));
  $('#backup-create').addEventListener('click', async (event) => {
    const btn = event.currentTarget;
    setBusy(btn, true);
    try {
      const result = await api('/api/backups/create', { method: 'POST', body: {}, timeout: 70000 });
      toast(result.message || '已备份', result.ok ? 'success' : 'error');
      await loadBackups();
    } catch (error) {
      toast(error.message, 'error');
    } finally {
      setBusy(btn, false);
    }
  });

  $('#backups-body').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-action]');
    if (!btn) return;
    backupAction(btn.dataset.action, btn.dataset.name, btn);
  });

  $('#backup-upload').addEventListener('click', () => $('#backup-file').click());
  $('#backup-file').addEventListener('change', async (event) => {
    const file = event.target.files?.[0];
    event.target.value = '';
    if (!file) return;

    const ok = await dialog({
      title: '上传备份',
      body: `将上传 <b>${esc(file.name)}</b>（${fmtBytes(file.size)}）到备份目录，确定继续吗？`,
      confirm: '上传'
    });
    if (!ok) return;

    try {
      const response = await fetch(url('/api/backups/upload'), {
        method: 'POST',
        headers: {
          'Content-Type': 'application/octet-stream',
          'X-File-Name': encodeURIComponent(file.name),
          ...(S.token ? { 'X-Auth-Token': S.token } : {})
        },
        body: file
      });
      const result = await response.json();
      toast(result.message || result.error || (result.ok ? '上传完成' : '上传失败'), result.ok ? 'success' : 'error', 6000);
      if (result.ok) await loadBackups();
    } catch (error) {
      toast(error.message, 'error');
    }
  });

  loadBackups();
}

async function loadBackups(sender) {
  setBusy(sender, true);
  try {
    const result = await api('/api/backups');
    S.backups = result;
    setText('#backup-root', `备份目录：${result.root}`);
    const body = $('#backups-body');
    if (!body) return;
    if (!result.items.length) {
      body.innerHTML = '<tr><td colspan="4"><div class="empty">没有备份文件</div></td></tr>';
      return;
    }
    body.innerHTML = result.items.map((item) => `
      <tr>
        <td class="mono">${esc(item.fileName)}</td>
        <td class="num">${fmtBytes(item.sizeBytes)}</td>
        <td>${esc(item.modifiedLocal)}</td>
        <td><div class="actions">
          <button class="btn sm" data-action="download" data-name="${esc(item.fileName)}">下载</button>
          <button class="btn sm" data-action="verify" data-name="${esc(item.fileName)}">校验</button>
          <button class="btn sm danger" data-action="restore" data-name="${esc(item.fileName)}">恢复</button>
        </div></td>
      </tr>`).join('');
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(sender, false);
  }
}

async function backupAction(action, name, button) {
  if (action === 'download') {
    setBusy(button, true);
    try {
      const response = await fetch(url(`/api/backups/download?name=${encodeURIComponent(name)}`), {
        headers: S.token ? { 'X-Auth-Token': S.token } : {}
      });
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      saveBlob(await response.blob(), name);
    } catch (error) {
      toast(error.message, 'error');
    } finally {
      setBusy(button, false);
    }
    return;
  }

  if (action === 'verify') {
    setBusy(button, true);
    try {
      const result = await api('/api/backups/verify', { method: 'POST', body: { name }, timeout: 70000 });
      toast(result.message || '校验完成', result.ok ? 'success' : 'error', 5000);
    } catch (error) {
      toast(error.message, 'error');
    } finally {
      setBusy(button, false);
    }
    return;
  }

  if (action === 'restore') {
    const ok = await dialog({
      title: '恢复备份',
      body: `将把 <b>${esc(name)}</b> 解压到一个<b>新的世界目录</b>（不会覆盖当前世界）。<br>恢复后会自动排队为下次启动世界，重启服务器后载入。请确保当前无玩家在线。`,
      confirm: '长按 0.9 秒确认恢复',
      danger: true,
      hold: 900
    });
    if (!ok) return;

    setBusy(button, true);
    try {
      const result = await api('/api/backups/restore', { method: 'POST', body: { name }, timeout: 130000 });
      if (result.ok) toast(result.message || `已恢复到：${result.folder}`, 'success', 6000);
      else toast(result.error || result.message || '恢复失败', 'error', 6000);
      await loadBackups();
    } catch (error) {
      toast(error.message, 'error');
    } finally {
      setBusy(button, false);
    }
  }
}

/* ------------------------------------------------------------------ frp */
function viewFrp(root, embedded = false) {
  const actions = `
    <button class="btn" id="frp-refresh">刷新</button>
    <button class="btn" data-frp="download">下载 frpc</button>
    <button class="btn primary" data-frp="start">启动</button>
    <button class="btn" data-frp="restart">重启</button>
    <button class="btn danger" data-frp="stop">停止</button>`;

  root.innerHTML = `
    ${sectionHeader('樱花 FRP', '隧道状态、frpc 托管与配置模板', actions, embedded)}

    <div class="card" style="margin-bottom:14px">
      <div class="card-head"><span class="card-title">状态</span><span id="frp-badge" class="badge muted">—</span></div>
      <dl class="kv">
        <dt>模式</dt><dd id="frp-mode">—</dd>
        <dt>连接地址</dt><dd id="frp-address">—</dd>
        <dt>可执行文件</dt><dd id="frp-exe">—</dd>
        <dt>配置文件</dt><dd id="frp-config">—</dd>
        <dt>隧道</dt><dd id="frp-tunnel">—</dd>
        <dt>PID</dt><dd id="frp-pid">—</dd>
        <dt>回环检测</dt><dd id="frp-loopback">—</dd>
      </dl>
      <p class="frp-note" style="margin:12px 0 0">
        推荐使用「樱花直连」：填入樱花面板的访问密钥与隧道 ID，启动后 frpc 会从樱花服务器拉取隧道配置。
        访问密钥默认保存在 config.json；如需避免落盘，可改用 <code>VALLEY_SAKURA_ACCESS_KEY</code> 环境变量。
        队友使用上面的「连接地址」加入。
      </p>
    </div>

    <div class="card" style="margin-bottom:14px">
      <div class="card-head"><span class="card-title">樱花直连</span><span class="card-sub">访问密钥 + 隧道 ID（无需本地配置）</span></div>
      <div class="row-inline">
        <input class="input" type="password" id="sakura-key" placeholder="访问密钥（留空保持不变）" autocomplete="off">
        <input class="input" type="number" id="sakura-tunnel" placeholder="隧道 ID" style="max-width:170px">
        <button class="btn primary" id="sakura-save">保存</button>
        <button class="btn" id="sakura-clear">清除密钥</button>
      </div>
      <div class="hint" id="sakura-state">—</div>
    </div>

    <div class="card" style="margin-bottom:14px">
      <div class="card-head"><span class="card-title">樱花面板</span><div class="actions"><button class="btn sm" id="sakura-panel-refresh">刷新面板</button></div></div>
      <div class="setting-hint" id="sakura-panel-user">填写并保存访问密钥后，点击「刷新面板」读取账号、节点与隧道。</div>
      <div class="row-inline" style="margin-top:12px;flex-wrap:wrap">
        <select class="select" id="sakura-node" style="flex:1;min-width:180px"><option value="">节点</option></select>
        <select class="select" id="sakura-type" style="max-width:110px"><option value="udp">UDP</option><option value="tcp">TCP</option></select>
        <input class="input" id="sakura-local-port" type="number" min="1" max="65535" placeholder="本地端口" style="max-width:140px">
        <input class="input" id="sakura-name" placeholder="隧道名称（可选）" style="max-width:220px">
        <button class="btn primary" id="sakura-create">创建隧道</button>
      </div>
      <div class="setting-hint" id="sakura-panel-hint" style="margin-top:8px"></div>
      <div id="sakura-tunnels" class="mini-list" style="margin-top:10px"><div class="empty">—</div></div>
    </div>

    <div class="tabs" id="frp-tabs">
      <button class="tab active" data-tab="status">状态与自检</button>
      <button class="tab" data-tab="config">配置模板</button>
    </div>

    <div class="card">
      <div id="frp-status-panel">
        <div class="card-head"><span class="card-title">自检</span><button class="btn sm" data-frp="doctor">重新自检</button></div>
        <pre class="pre" id="frp-doctor">载入中…</pre>
      </div>
      <div id="frp-config-panel" hidden>
        <div class="card-head">
          <span class="card-title">frpc 配置模板</span>
          <div class="actions">
            <button class="btn sm" id="frp-copy">复制</button>
            <button class="btn sm primary" data-frp="configsave">生成配置文件</button>
          </div>
        </div>
        <pre class="pre" id="frp-template">载入中…</pre>
      </div>
    </div>

    <div class="card" style="margin-top:14px">
      <div class="card-head"><span class="card-title">frpc 输出</span><span class="card-sub">最近日志</span></div>
      <pre class="pre" id="frp-output">—</pre>
    </div>`;

  $('#frp-refresh').addEventListener('click', (event) => loadFrp(event.currentTarget));
  $('#frp-tabs').addEventListener('click', (event) => {
    const tab = event.target.closest('button[data-tab]');
    if (!tab) return;
    $$('#frp-tabs .tab').forEach((t) => t.classList.toggle('active', t === tab));
    const config = tab.dataset.tab === 'config';
    $('#frp-status-panel').hidden = config;
    $('#frp-config-panel').hidden = !config;
  });

  root.onclick = (event) => {
    const btn = event.target.closest('button[data-frp]');
    if (!btn) return;
    frpAction(btn.dataset.frp, btn);
  };

  $('#frp-copy').addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText($('#frp-template').textContent || '');
      toast('模板已复制', 'success');
    } catch {
      toast('复制失败，请手动选择文本', 'warn');
    }
  });

  $('#sakura-save').addEventListener('click', () => saveSakura(false, $('#sakura-save')));
  $('#sakura-clear').addEventListener('click', () => saveSakura(true, $('#sakura-clear')));
  $('#sakura-panel-refresh').addEventListener('click', () => loadSakuraPanel(true));
  $('#sakura-create').addEventListener('click', (event) => createSakuraTunnel(event.currentTarget));
  $('#sakura-tunnels').addEventListener('click', (event) => onSakuraTunnelAction(event));

  loadFrp().then(() => {
    if (S.frp?.sakuraAccessKeySet)
      loadSakuraPanel(false);
  });
}

async function loadFrp(sender) {
  setBusy(sender, true);
  try {
    const [info, template] = await Promise.all([api('/api/frp'), api('/api/frp/config')]);
    S.frp = info;
    S.frpText = template.text || '';
    renderFrp();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(sender, false);
  }
}

function renderFrp() {
  const info = S.frp;
  if (!info) return;

  const badge = $('#frp-badge');
  if (badge) {
    badge.textContent = info.enabled ? info.state : '未启用';
    badge.className = 'badge ' + (!info.enabled ? 'muted' : info.state === 'Running' ? 'ok' : info.state === 'Error' ? 'danger' : 'warn');
  }

  setText('#frp-mode', info.sakuraMode ? `樱花直连（隧道 ${info.sakuraTunnelId}）` : '自定义 frpc 配置');
  setText('#frp-address', info.sakuraAddress || info.domainAddress || '等待分配');
  setText('#frp-exe', `${info.executablePath || '（未找到内置 frpc）'}${info.executablePath ? (info.executableExists ? '（存在）' : '（不存在）') : ''}`);
  setText('#frp-config', `${info.configPath}${info.configExists ? '（存在）' : '（不存在）'}`);
  setText('#frp-tunnel', `${info.tunnelType} ${info.localAddress}:${info.localPort} → ${info.nodeHost || '<节点地址>'}:${info.nodePort} 远程 ${info.remotePort}`);
  setText('#frp-pid', info.pid ? String(info.pid) : '—');
  setText('#frp-loopback', info.loopback ? '检测到所有连接来自 127.0.0.1（处于 FRP 后）' : '未检测到回环连接');
  setText('#sakura-state', `访问密钥：${info.sakuraAccessKeySet ? '已设置' : '未设置'}｜隧道 ID：${info.sakuraTunnelId || '未设置'}`);

  const tunnelInput = $('#sakura-tunnel');
  if (tunnelInput && document.activeElement !== tunnelInput) {
    tunnelInput.value = info.sakuraTunnelId ? String(info.sakuraTunnelId) : '';
  }

  const doctor = $('#frp-doctor');
  if (doctor) doctor.textContent = info.doctorText || '（无输出）';
  const template = $('#frp-template');
  if (template) template.textContent = S.frpText || '（无模板）';
  const output = $('#frp-output');
  if (output) output.textContent = (info.recentOutput || []).join('\n') || '—';
}

async function saveSakura(clear, button) {
  setBusy(button, true);
  try {
    const key = $('#sakura-key').value.trim();
    const tunnel = Number($('#sakura-tunnel').value || 0);
    const body = { tunnelId: tunnel, clearKey: clear };
    if (!clear && key) body.accessKey = key;

    const result = await api('/api/frp/sakura', { method: 'POST', body });
    toast(result.message || '已保存', 'success');
    $('#sakura-key').value = '';
    await loadFrp();
    if (!clear) await loadSakuraPanel(false);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function loadSakuraPanel(showToast) {
  const hint = $('#sakura-panel-hint');
  try {
    const data = await api('/api/frp/sakura/panel', { timeout: 45000 });
    if (!data.ok) {
      if (hint) hint.textContent = data.error || '面板读取失败';
      return;
    }

    S.sakuraPanel = data;
    const user = data.user || {};
    const traffic = data.traffic || {};
    setText('#sakura-panel-user',
      `${user.name || '账号'} · 速度 ${user.speed || '—'} · 隧道上限 ${user.tunnelLimit ?? '—'}`
      + ` · 已用 ${traffic.usedText || '—'} / 剩余 ${traffic.remainingText || '—'}`
      + (user.banReason ? ` · ${user.banReason}` : ''));

    const nodeSelect = $('#sakura-node');
    if (nodeSelect) {
      const current = nodeSelect.value;
      nodeSelect.innerHTML = '<option value="">选择节点</option>' + (data.nodes || []).map((node) => {
        const state = node.offline ? '（离线）' : node.allowsCreate ? '' : '（满员）';
        const protocol = node.allowsUdp ? ' · TCP/UDP' : ' · TCP';
        return `<option value="${node.id}" ${node.usable ? '' : 'disabled'}>${esc(node.name || node.host)}${state}${protocol}</option>`;
      }).join('');
      if (current) nodeSelect.value = current;
    }

    const portInput = $('#sakura-local-port');
    if (portInput && !portInput.value) portInput.value = data.localPortDefault || '';

    if (hint) {
      hint.textContent = data.nodesError
        ? `节点读取失败：${data.nodesError}`
        : (data.tunnelsError ? `隧道读取失败：${data.tunnelsError}` : '');
    }

    renderSakuraTunnels(data.tunnels || []);
    if (showToast) toast('面板已刷新', 'success');
  } catch (error) {
    if (hint) hint.textContent = `读取失败：${error.message}`;
  }
}

function renderSakuraTunnels(tunnels) {
  const list = $('#sakura-tunnels');
  if (!list) return;

  if (!tunnels.length) {
    list.innerHTML = '<div class="empty">还没有隧道，可用上方表单创建。</div>';
    return;
  }

  const current = Number(S.sakuraPanel?.sakuraTunnelId || 0);
  list.innerHTML = tunnels.map((tunnel) => `<div class="setting">
    <div class="setting-main">
      <div class="setting-label">#${tunnel.id} ${esc(tunnel.name)}
        ${tunnel.online ? '<span class="badge ok">在线</span>' : '<span class="badge muted">离线</span>'}
        ${tunnel.id === current ? '<span class="badge warn">当前</span>' : ''}</div>
      <div class="setting-hint">${esc((tunnel.type || '').toUpperCase())} · 节点 ${tunnel.nodeId} · 本地 ${esc(tunnel.localIp)}:${tunnel.localPort} · 远程 ${esc(tunnel.remote || '—')} · ${esc(tunnel.address || '地址待分配')}</div>
    </div>
    <div class="setting-control">
      <button class="btn sm" data-tunnel-use="${tunnel.id}">使用</button>
    </div>
  </div>`).join('');
}

async function createSakuraTunnel(button) {
  const node = Number($('#sakura-node').value || 0);
  if (!node) {
    toast('请先刷新面板并选择节点', 'warn');
    return;
  }

  const type = $('#sakura-type').value;
  const nodeInfo = (S.sakuraPanel?.nodes || []).find((item) => item.id === node);
  if (type === 'udp' && nodeInfo && !nodeInfo.allowsUdp) {
    toast('该节点不提供 UDP，请换节点或改用 TCP', 'warn', 4500);
    return;
  }

  setBusy(button, true);
  try {
    const result = await api('/api/frp/sakura/create', {
      method: 'POST',
      body: {
        name: $('#sakura-name').value.trim(),
        type,
        node,
        localPort: Number($('#sakura-local-port').value || 0)
      },
      timeout: 45000
    });

    if (!result.ok) {
      toast(result.error || '创建失败', 'error', 5000);
      return;
    }

    toast(result.message || '隧道已创建', 'success', 5000);
    $('#sakura-name').value = '';
    await loadSakuraPanel(false);
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function onSakuraTunnelAction(event) {
  const button = event.target.closest('button[data-tunnel-use]');
  if (!button) return;

  const tunnelId = Number(button.dataset.tunnelUse);
  setBusy(button, true);
  try {
    const result = await api('/api/frp/sakura', {
      method: 'POST',
      body: { tunnelId },
      timeout: 20000
    });

    if (result.ok) {
      if (S.sakuraPanel) S.sakuraPanel.sakuraTunnelId = tunnelId;
      $('#sakura-tunnel').value = String(tunnelId);
      toast(`已选择隧道 ${tunnelId}，启动 frpc 后即可使用`, 'success', 5000);
      await loadFrp();
      renderSakuraTunnels(S.sakuraPanel?.tunnels || []);
    } else {
      toast(result.error || result.message || '保存失败', 'error');
    }
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function frpAction(action, button) {
  setBusy(button, true);
  try {
    const timeout = action === 'download' ? 180000 : 30000;
    const result = await api('/api/frp/action', { method: 'POST', body: { action }, timeout });
    if (result.ok) toast(result.message || '操作完成', 'success', 5000);
    else toast(result.error || result.message || '操作失败', 'error', 6000);
    await loadFrp();
    if (action === 'start' || action === 'restart') {
      setTimeout(() => loadFrp(), 2500);
      setTimeout(() => loadFrp(), 7000);
    }
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/* ------------------------------------------------------------------ config */
function viewConfig(root) {
  root.innerHTML = `
    <div class="page-head">
      <div><h2>配置</h2><p>运行时设置，修改后立即生效或标记需重启</p></div>
      <div class="page-actions"><button class="btn" id="config-refresh">刷新</button></div>
    </div>
    <div class="card" style="margin-bottom:14px">
      <input class="input" id="config-search" placeholder="搜索设置项（键、名称或说明）">
    </div>
    <div class="tabs" id="config-tabs"></div>
    <div class="card" style="padding:6px 20px"><div id="config-list"><div class="loading-block"><div class="spinner"></div></div></div></div>`;

  $('#config-refresh').addEventListener('click', (event) => loadConfig(event.currentTarget));
  $('#config-search').addEventListener('input', (event) => {
    S.configQuery = event.target.value.trim();
    renderConfigList();
  });
  $('#config-tabs').addEventListener('click', (event) => {
    const tab = event.target.closest('button[data-group]');
    if (!tab) return;
    S.configGroup = tab.dataset.group;
    S.configQuery = '';
    $('#config-search').value = '';
    renderConfigTabs();
    renderConfigList();
  });

  loadConfig();
}

async function loadConfig(sender) {
  setBusy(sender, true);
  try {
    const result = await api('/api/config');
    S.config = result.groups || [];
    S.configGroup = S.configGroup && S.config.some((g) => g.group === S.configGroup) ? S.configGroup : (S.config[0]?.group || '');
    renderConfigTabs();
    renderConfigList();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(sender, false);
  }
}

function renderConfigTabs() {
  const tabs = $('#config-tabs');
  if (!tabs || !S.config) return;
  tabs.innerHTML = S.config.map((g) =>
    `<button class="tab ${g.group === S.configGroup ? 'active' : ''}" data-group="${esc(g.group)}">${esc(g.group)}</button>`).join('');
}

function configMatches(item, query) {
  if (!query) return true;
  const q = query.toLowerCase();
  return item.key.toLowerCase().includes(q) || item.label.toLowerCase().includes(q) || (item.hint || '').toLowerCase().includes(q);
}

function settingValueInput(item) {
  if (item.kind === 'toggle') {
    return `<label class="switch"><input type="checkbox" data-key="${esc(item.key)}" ${item.value === 'true' ? 'checked' : ''}><span class="track"><span class="knob"></span></span></label>`;
  }
  if (item.kind === 'choice') {
    return `<div class="seg" data-key="${esc(item.key)}">${(item.choices || []).map((choice) =>
      `<button class="seg-item ${choice === item.value ? 'active' : ''}" data-value="${esc(choice)}">${esc(choice)}</button>`).join('')}</div>`;
  }
  if (item.kind === 'readonly') {
    return `<span class="mono">${esc(item.value || '（无）')}</span>`;
  }
  const type = ['integer', 'unsigned', 'decimal'].includes(item.kind) ? 'number' : 'text';
  const step = item.kind === 'decimal' ? '0.001' : '1';
  return `<input class="input" type="${type}" ${type === 'number' ? `step="${step}"` : ''} data-key="${esc(item.key)}" value="${esc(item.value)}">`;
}

function renderConfigList() {
  const list = $('#config-list');
  if (!list || !S.config) return;

  const query = S.configQuery;
  let groups = S.config;
  if (query) groups = groups.map((g) => ({ ...g, items: g.items.filter((item) => configMatches(item, query)) }));
  else groups = groups.filter((g) => g.group === S.configGroup);

  const visible = groups.flatMap((g) => g.items.map((item) => ({ item, group: g.group })));
  if (visible.length === 0) {
    list.innerHTML = '<div class="empty">没有匹配的设置项</div>';
    return;
  }

  list.innerHTML = groups.map((group) => {
    if (!group.items.length) return '';
    return `<div class="config-group">
      ${query ? `<div class="config-group-name">${esc(group.group)}</div>` : ''}
      ${group.items.map((item) => `
        <div class="setting" data-key="${esc(item.key)}">
          <div class="setting-main">
            <div class="setting-key">${esc(item.key)}</div>
            <div class="setting-label">${esc(item.label)} ${item.needsRestart ? '<span class="badge warn">需重启</span>' : ''}</div>
            ${item.hint ? `<div class="setting-hint">${esc(item.hint)}</div>` : ''}
          </div>
          <div class="setting-control">${settingValueInput(item)}</div>
        </div>`).join('')}
    </div>`;
  }).join('');

  list.querySelectorAll('.setting').forEach((row) => {
    const key = row.dataset.key;
    const item = visible.find((v) => v.item.key === key)?.item;
    if (!item) return;

    const checkbox = row.querySelector('input[type="checkbox"]');
    if (checkbox && item.kind === 'toggle') {
      checkbox.addEventListener('change', () => saveSetting(key, checkbox.checked ? 'true' : 'false', row, () => { checkbox.checked = !checkbox.checked; }));
    }

    const seg = row.querySelector('.seg');
    if (seg && item.kind === 'choice') {
      seg.addEventListener('click', (event) => {
        const btn = event.target.closest('.seg-item');
        if (!btn) return;
        saveSetting(key, btn.dataset.value, row, () => renderConfigList());
      });
    }

    const input = row.querySelector('input.input');
    if (input && item.kind !== 'toggle') {
      input.addEventListener('change', () => saveSetting(key, input.value, row, () => { input.value = item.value; }));
    }
  });
}

async function saveSetting(key, value, row, revert) {
  try {
    const result = await api('/api/config', { method: 'POST', body: { key, value } });
    if (!result.ok) {
      toast(result.error || '保存失败', 'error');
      revert?.();
      return;
    }
    const item = S.config.flatMap((g) => g.items).find((i) => i.key === key);
    if (item) item.value = value;
    toast(result.needsRestart ? '已保存，重启后生效' : '已生效', 'success', 2600);
    if (row) {
      row.classList.add('saved');
      setTimeout(() => row.classList.remove('saved'), 700);
      row.querySelectorAll('.seg-item').forEach((btn) => btn.classList.toggle('active', btn.dataset.value === value));
    }
  } catch (error) {
    toast(error.message, 'error');
    revert?.();
  }
}

/* ------------------------------------------------------------------ world */
function viewWorld(root, embedded = false) {
  const actions = `
    <button class="btn" id="world-save">保存世界</button>
    <button class="btn" id="world-pause">暂停时间</button>
    <button class="btn" id="world-resync">重新同步地图</button>
    <button class="btn primary" id="world-sleep">结束今天</button>`;

  root.innerHTML = `
    ${sectionHeader('世界', '保存、推进日期与时间设置', actions, embedded)}

    <div class="grid cols-2">
      <div class="card">
        <div class="card-head"><span class="card-title">世界信息</span></div>
        <dl class="kv">
          <dt>世界名</dt><dd id="world-name">—</dd>
          <dt>日期</dt><dd id="world-calendar">—</dd>
          <dt>季节 / 天数</dt><dd id="world-season">—</dd>
          <dt>时间</dt><dd id="world-time">—</dd>
          <dt>下次维护</dt><dd id="world-maintenance">—</dd>
          <dt>在线玩家</dt><dd id="world-players">—</dd>
        </dl>
      </div>
      <div class="card">
        <div class="card-head"><span class="card-title">修改日期与时间</span></div>
        <form class="stack" id="date-form">
          <div class="row-inline">
            <select class="select" id="date-season">
              <option value="spring">春 spring</option>
              <option value="summer">夏 summer</option>
              <option value="fall">秋 fall</option>
              <option value="winter">冬 winter</option>
            </select>
            <input class="input" id="date-day" type="number" min="1" max="28" value="1" placeholder="1-28">
            <input class="input" id="date-time" type="number" min="600" max="2500" step="10" value="600" placeholder="600-2500">
          </div>
          <button class="btn primary" type="submit">应用日期</button>
        </form>
        <form class="stack" id="time-form" style="margin-top:14px">
          <div class="row-inline">
            <input class="input" id="time-value" type="number" min="600" max="2500" step="10" value="600" placeholder="600-2500">
          </div>
          <button class="btn" type="submit">仅修改时间</button>
        </form>
        <form class="stack" id="money-form" style="margin-top:14px">
          <div class="row-inline">
            <input class="input" id="money-value" type="number" min="0" placeholder="团队金币数量">
          </div>
          <button class="btn" type="submit">设置团队金币</button>
        </form>
      </div>
    </div>

    <div class="card" style="margin-top:14px">
      <div class="card-head">
        <span class="card-title">存档</span>
        <div class="actions">
          <button class="btn sm primary" id="saves-new-world">新建世界</button>
          <button class="btn sm ghost" id="saves-cancel-next" hidden>取消下次启动</button>
          <span class="card-sub" id="saves-root">—</span>
        </div>
      </div>
      <div id="saves-list" class="mini-list"><div class="empty">载入中…</div></div>
    </div>`;

  $('#world-save').addEventListener('click', (event) => worldAction('save', event.currentTarget));
  $('#world-pause').addEventListener('click', (event) => {
    const action = S.overview?.timePaused ? 'resume' : 'pause';
    worldAction(action, event.currentTarget);
  });
  $('#world-resync').addEventListener('click', (event) => worldAction('resync', event.currentTarget));
  $('#world-sleep').addEventListener('click', async () => {
    const ok = await dialog({
      title: '结束今天',
      body: '将立即推进到下一天，确定继续吗？',
      confirm: '结束今天',
      danger: true
    });
    if (ok) worldAction('sleep');
  });

  $('#date-form').addEventListener('submit', async (event) => {
    event.preventDefault();
    const season = $('#date-season').value;
    const day = $('#date-day').value;
    const time = $('#date-time').value;
    await commandAndToast(`setdate ${season} ${day} ${time}`);
    await refreshOverview();
  });

  $('#time-form').addEventListener('submit', async (event) => {
    event.preventDefault();
    await commandAndToast(`settime ${$('#time-value').value}`);
    await refreshOverview();
  });

  $('#money-form').addEventListener('submit', async (event) => {
    event.preventDefault();
    await commandAndToast(`money ${Number($('#money-value').value || 0)}`);
    await refreshOverview();
  });

  $('#saves-list').addEventListener('click', (event) => onSaveAction(event));
  $('#saves-cancel-next').addEventListener('click', (event) => cancelNextWorld(event.currentTarget));
  $('#saves-new-world').addEventListener('click', () => createNewWorld());

  if (S.overview) updateWorldInfo(S.overview);
  else refreshOverview();
  loadSaves();
}

async function loadSaves() {
  const list = $('#saves-list');
  if (!list) return;

  try {
    const data = await api('/api/saves');
    setText('#saves-root', data.root ? `目录：${data.root}` : '');
    const cancel = $('#saves-cancel-next');
    if (cancel) cancel.hidden = !data.next;

    if (!data.saves.length) {
      list.innerHTML = '<div class="empty">存档目录中没有世界</div>';
      return;
    }

    list.innerHTML = data.saves.map((save) => {
      const badges = [
        save.active ? '<span class="badge ok">运行中</span>' : '',
        save.next ? '<span class="badge warn">下次启动</span>' : '',
        (!save.active && !save.next && save.selected) ? '<span class="badge muted">已选</span>' : ''
      ].filter(Boolean).join(' ');

      return `<div class="setting">
        <div class="setting-main">
          <div class="setting-label">${esc(save.folder)} ${badges}</div>
          <div class="setting-hint">${esc(save.farm || '—')} · ${esc(save.host || '—')} · ${esc(save.calendar || '')} · ${fmtBytes(save.sizeBytes)} · ${esc(save.savedLocal || '')}</div>
        </div>
        <div class="setting-control">
          <button class="btn sm" data-save-action="use" data-name="${esc(save.folder)}" ${save.active || save.next ? 'disabled' : ''}>设为下次启动</button>
          <button class="btn sm ghost" data-save-action="rename" data-name="${esc(save.folder)}" ${save.active ? 'disabled' : ''}>重命名</button>
          <button class="btn sm ghost" data-save-action="copy" data-name="${esc(save.folder)}" ${save.active ? 'disabled' : ''}>复制</button>
          <button class="btn sm danger" data-save-action="delete" data-name="${esc(save.folder)}" ${save.active ? 'disabled' : ''}>删除</button>
        </div>
      </div>`;
    }).join('');
  } catch (error) {
    list.innerHTML = `<div class="empty">读取失败：${esc(error.message)}</div>`;
  }
}

async function cancelNextWorld(button) {
  setBusy(button, true);
  try {
    const result = await api('/api/saves', { method: 'POST', body: { action: 'clear' }, timeout: 20000 });
    toast(result.message || result.error || (result.ok ? '已取消' : '取消失败'), result.ok ? 'success' : 'error');
    if (result.ok) await loadSaves();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

async function createNewWorld() {
  let farmName = '';
  let farmType = 0;
  let seed = '';

  const promise = dialog({
    title: '新建世界',
    body: `<div class="stack">
      <input class="input" id="new-farm-name" placeholder="农场名（留空使用当前配置）">
      <select class="select" id="new-farm-type">
        <option value="0">标准农场</option>
        <option value="1">河畔农场</option>
        <option value="2">森林农场</option>
        <option value="3">山顶农场</option>
        <option value="4">荒野农场</option>
        <option value="5">四角农场</option>
        <option value="6">海滩农场</option>
        <option value="7">草甸农场</option>
      </select>
      <input class="input" id="new-farm-seed" placeholder="随机种子（可选）">
      <div class="hint">新世界会在下次重启时创建并载入，现有存档不会被覆盖。</div>
    </div>`,
    confirm: '排队新建',
    danger: true
  });

  const nameInput = $('#new-farm-name');
  const typeInput = $('#new-farm-type');
  const seedInput = $('#new-farm-seed');
  if (nameInput) {
    farmName = nameInput.value.trim();
    nameInput.addEventListener('input', () => { farmName = nameInput.value.trim(); });
  }
  if (typeInput) {
    farmType = Number(typeInput.value || 0);
    typeInput.addEventListener('change', () => { farmType = Number(typeInput.value || 0); });
  }
  if (seedInput) {
    seed = seedInput.value.trim();
    seedInput.addEventListener('input', () => { seed = seedInput.value.trim(); });
  }

  const ok = await promise;
  if (!ok) return;

  try {
    const result = await api('/api/saves', {
      method: 'POST',
      body: { action: 'new', farmName, farmType, seed },
      timeout: 20000
    });
    toast(result.message || result.error || (result.ok ? '已排队' : '操作失败'), result.ok ? 'success' : 'error', 6000);
  } catch (error) {
    toast(error.message, 'error');
  }
}

async function onSaveAction(event) {
  const button = event.target.closest('button[data-save-action]');
  if (!button || button.disabled) return;

  const name = button.dataset.name;
  const action = button.dataset.saveAction;
  let newName = "";

  if (action === 'rename') {
    const promise = dialog({
      title: '重命名世界',
      body: `<div class="stack">
        <div class="hint">当前世界：${esc(name)}</div>
        <input class="input" id="rename-world-input" value="${esc(name)}" placeholder="新的世界文件夹名">
      </div>`,
      confirm: '重命名'
    });
    const input = $('#rename-world-input');
    if (input) {
      newName = input.value.trim();
      input.addEventListener('input', () => { newName = input.value.trim(); });
      input.focus();
    }
    const ok = await promise;
    if (!ok) return;
    if (!newName || newName === name) {
      toast('请输入新的世界名', 'warn');
      return;
    }
  }

  if (action === 'copy') {
    const ok = await dialog({
      title: '复制存档',
      body: `将复制 <b>${esc(name)}</b> 为一个新的世界目录，确定继续吗？`,
      confirm: '复制'
    });
    if (!ok) return;
  }

  if (action === 'delete') {
    const ok = await dialog({
      title: '删除存档',
      body: `将永久删除 <b>${esc(name)}</b>，确定继续吗？`,
      confirm: '删除',
      danger: true
    });
    if (!ok) return;
  }

  setBusy(button, true);
  try {
    const result = await api('/api/saves', {
      method: 'POST',
      body: { action, name, newName, confirm: action === 'delete' },
      timeout: 60000
    });
    toast(result.message || result.error || (result.ok ? '操作完成' : '操作失败'), result.ok ? 'success' : 'error', 5000);
    if (result.ok) await loadSaves();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

function updateWorldInfo(data) {
  setText('#world-name', data.world || '（尚未载入）');
  setText('#world-calendar', data.calendar);
  setText('#world-season', `${data.season} · 第 ${data.day} 天 · Y${data.year}`);
  setText('#world-time', String(data.timeOfDay).padStart(4, '0') + (data.timePaused ? '（已暂停）' : ''));
  setText('#world-maintenance', data.maintenance?.enabled ? (data.maintenance.nextRestart || '已启用') : '未启用');
  setText('#world-players', `${data.playersOnline} / ${data.maxPlayers}`);
  const pause = $('#world-pause');
  if (pause) pause.textContent = data.timePaused ? '恢复时间' : '暂停时间';
}

async function worldAction(action, button) {
  setBusy(button, true);
  try {
    const result = await api('/api/world/action', { method: 'POST', body: { action }, timeout: 70000 });
    toast(result.message || '操作完成', result.ok ? 'success' : 'error');
    await refreshOverview();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    setBusy(button, false);
  }
}

/* ------------------------------------------------------------------ plugin web panels */
function stopExtensionTimer() {
  if (S.extensionTimer) {
    clearTimeout(S.extensionTimer);
    S.extensionTimer = 0;
  }
}

function scheduleExtensionRefresh(panel) {
  stopExtensionTimer();
  if (!panel || !panel.refreshSeconds) return;
  const seconds = Math.max(5, Number(panel.refreshSeconds) || 0);
  S.extensionTimer = setTimeout(() => loadExtensions(true), seconds * 1000);
}

async function loadExtensions(manual = false) {
  stopExtensionTimer();
  if (!manual) {
    const active = document.activeElement;
    if (active && active.closest && active.closest('#ext-panel')) {
      // Do not replace panel HTML while the operator is typing in it.
      scheduleExtensionRefresh(S.extensionPanels[S.extensionIndex]);
      return;
    }
  }
  const panel = $('#ext-panel');
  if (!panel) return;
  if (!manual) panel.innerHTML = '<div class="empty">载入中…</div>';
  try {
    const data = await api('/api/plugins/web/panels', { timeout: 30000 });
    S.extensionPanels = data.panels || [];
    if (S.pendingPanelPlugin) {
      const wanted = S.pendingPanelPlugin;
      const index = S.extensionPanels.findIndex((item) => item.plugin === wanted);
      if (index >= 0) S.extensionIndex = index;
      S.pendingPanelPlugin = '';
    }
    if (!S.extensionPanels.length) {
      const tabs = $('#ext-tabs');
      if (tabs) tabs.innerHTML = '';
      if (panel) panel.innerHTML = '<div class="empty">当前没有插件提供 WebUI 面板。插件需声明 web 权限并实现 IPluginWebUi。</div>';
      return;
    }
    if (S.extensionIndex >= S.extensionPanels.length) S.extensionIndex = 0;
    renderExtensionTabs();
    const current = S.extensionPanels[S.extensionIndex];
    renderExtensionPanel(current);
    scheduleExtensionRefresh(current);
  } catch (error) {
    if (panel) panel.innerHTML = `<div class="empty">读取失败：${esc(error.message)}</div>`;
  }
}

function renderExtensionTabs() {
  const tabs = $('#ext-tabs');
  if (!tabs) return;
  tabs.innerHTML = S.extensionPanels.map((panel, index) => {
    const active = index === S.extensionIndex ? 'active' : '';
    const icon = panel.icon ? `<span class="ext-icon">${esc(panel.icon)}</span>` : '';
    return `<button class="tab ${active}" data-ext-index="${index}">${icon}${esc(panel.title || panel.id)}</button>`;
  }).join('');

  tabs.onclick = (event) => {
    const button = event.target.closest('button[data-ext-index]');
    if (!button) return;
    S.extensionIndex = Number(button.dataset.extIndex) || 0;
    renderExtensionTabs();
    const panel = S.extensionPanels[S.extensionIndex];
    renderExtensionPanel(panel);
    scheduleExtensionRefresh(panel);
  };
}

function renderExtensionPanel(panel) {
  const host = $('#ext-panel');
  if (!host || !panel) return;

  host.innerHTML = `
    <div class="card-head">
      <div>
        <div class="card-title">${esc(panel.title || panel.id)}</div>
        <div class="card-sub">${esc(panel.plugin)}${panel.description ? ` · ${esc(panel.description)}` : ''}</div>
      </div>
    </div>
    <div class="plugin-panel">${panel.html || '<div class="empty">插件没有返回面板内容</div>'}</div>
    ${panel.allowActions === false ? '' : '<div id="ext-result" class="hint" style="margin-top:10px"></div>'}`;

  bindExtensionActions(panel);
}

function bindExtensionActions(panel) {
  const host = $('#ext-panel');
  if (!host) return;
  host.querySelectorAll('[data-plugin-action]').forEach((node) => {
    if (node.tagName === 'FORM') {
      node.addEventListener('submit', (event) => {
        event.preventDefault();
        const payload = {};
        new FormData(node).forEach((value, key) => { payload[key] = value; });
        runExtensionAction(panel, node.dataset.pluginAction, payload);
      });
    } else {
      if (node.tagName === 'BUTTON' && !node.getAttribute('type'))
        node.setAttribute('type', 'button');
      node.addEventListener('click', () => {
        let payload = node.dataset.pluginPayload || '';
        runExtensionAction(panel, node.dataset.pluginAction, payload);
      });
    }
  });
}

function parseExtensionResult(raw) {
  const text = String(raw ?? '').trim();
  if (!text) return {};
  if (text.startsWith('{') || text.startsWith('[')) {
    try {
      const parsed = JSON.parse(text);
      if (parsed && typeof parsed === 'object') return parsed;
    } catch { }
  }
  return { text };
}

async function runExtensionAction(panel, action, payload) {
  const resultNode = $('#ext-result');
  if (resultNode) resultNode.textContent = '正在执行…';
  try {
    const result = await api('/api/plugins/web/action', {
      method: 'POST',
      body: {
        plugin: panel.plugin,
        action,
        payload: typeof payload === 'string' ? payload : JSON.stringify(payload)
      },
      timeout: 90000
    });

    const data = parseExtensionResult(result.ok ? result.result : result.error);
    const text = result.ok
      ? (data.text || data.message || '完成')
      : (result.error || data.text || data.message || '执行失败');

    if (resultNode) resultNode.textContent = text;
    toast(text, result.ok ? 'success' : 'error', 5000);

    if (result.ok) {
      if (typeof data.html === 'string') {
        const panelBody = $('#ext-panel .plugin-panel');
        if (panelBody) {
          panelBody.innerHTML = data.html;
          bindExtensionActions(panel);
        }
      }
      if (data.reload) await loadExtensions(true);
    }
  } catch (error) {
    if (resultNode) resultNode.textContent = error.message;
    toast(error.message, 'error');
  }
}

/* ------------------------------------------------------------------ wiki */
const WIKI_PAGES = [
  { key: 'index', label: '概览', desc: '快速上手、权限层级与常用命令' },
  { key: 'commands', label: '命令参考', desc: '32 条命令的用法、别名与权限' },
  { key: 'permissions', label: '权限模型', desc: 'Player / Operator / Console 三层权限' },
  { key: 'plugins', label: '插件 API', desc: '生命周期、事件、命令与示例' }
];
let wikiPage = 'index';

function wikiFrameUrl(page) {
  const theme = document.documentElement.dataset.theme === 'light' ? 'light' : 'dark';
  return url(`/wiki/${page}.html?embed=1&theme=${theme}`);
}

function wikiPageInfo(page) {
  return WIKI_PAGES.find((item) => item.key === page) || WIKI_PAGES[0];
}

function setWikiPage(page) {
  const info = wikiPageInfo(page);
  wikiPage = info.key;
  $$('#wiki-nav [data-wiki]').forEach((btn) => btn.classList.toggle('active', btn.dataset.wiki === info.key));
  setText('#wiki-page-title', info.label);
  setText('#wiki-page-desc', info.desc);
  const standalone = $('#wiki-open-standalone');
  if (standalone) standalone.href = url(`/wiki/${info.key}.html`);
  const frame = $('#wiki-frame');
  if (frame) frame.src = wikiFrameUrl(info.key);
}

function buildWikiToc() {
  const frame = $('#wiki-frame');
  const list = $('#wiki-toc');
  if (!frame || !list) return;
  list.innerHTML = '';
  let doc;
  try { doc = frame.contentDocument; } catch { doc = null; }
  if (!doc) {
    list.innerHTML = '<div class="hint">无法读取目录</div>';
    return;
  }
  const headings = [...doc.querySelectorAll('main h2, main h3')];
  if (!headings.length) {
    list.innerHTML = '<div class="hint">本页没有分节标题</div>';
    return;
  }
  headings.forEach((heading, index) => {
    if (!heading.id) heading.id = `wiki-section-${index}`;
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = `wiki-toc-item${heading.tagName === 'H3' ? ' level-3' : ''}`;
    btn.textContent = heading.textContent.trim();
    btn.addEventListener('click', () => heading.scrollIntoView({ behavior: 'smooth', block: 'start' }));
    list.appendChild(btn);
  });
}

/** Built-in offline wiki rendered in the WebUI's own shell. */
function viewWiki(root) {
  const info = wikiPageInfo(wikiPage);
  root.innerHTML = `
    <div class="wiki-layout">
      <aside class="card wiki-nav">
        <div class="wiki-nav-head">
          <span class="card-title">ValleyRain Wiki</span>
          <span class="card-sub">命令、权限与插件 API</span>
        </div>
        <nav class="wiki-nav-list" id="wiki-nav">
          ${WIKI_PAGES.map((page) => `<button class="wiki-nav-item${page.key === info.key ? ' active' : ''}" data-wiki="${page.key}"><b>${page.label}</b><span>${page.desc}</span></button>`).join('')}
        </nav>
        <div class="wiki-nav-foot">
          <a class="btn sm ghost" id="wiki-open-standalone" href="/wiki/${info.key}.html" target="_blank" rel="noreferrer">独立页面</a>
        </div>
      </aside>

      <section class="card wiki-main">
        <div class="wiki-main-head">
          <div>
            <h3 id="wiki-page-title">${info.label}</h3>
            <p id="wiki-page-desc">${info.desc}</p>
          </div>
          <button class="btn sm ghost" id="wiki-reload">刷新</button>
        </div>
        <iframe id="wiki-frame" class="wiki-frame" title="ValleyRain Wiki" src="${wikiFrameUrl(info.key)}"></iframe>
      </section>

      <aside class="card wiki-toc">
        <div class="wiki-toc-head">本页目录</div>
        <nav class="wiki-toc-list" id="wiki-toc"></nav>
      </aside>
    </div>`;

  $('#wiki-nav').addEventListener('click', (event) => {
    const btn = event.target.closest('button[data-wiki]');
    if (!btn) return;
    setWikiPage(btn.dataset.wiki);
  });
  $('#wiki-frame').addEventListener('load', buildWikiToc);
  $('#wiki-reload').addEventListener('click', () => {
    const frame = $('#wiki-frame');
    if (frame) frame.src = wikiFrameUrl(wikiPage);
  });
  buildWikiToc();
}

/* ------------------------------------------------------------------ built-in text editor */
function viewEditor(root) {
  const saved = localStorage.getItem('vr.editor.path') || 'config.json';
  root.innerHTML = `
    <div class="page-head">
      <div>
        <h2>文本编辑器</h2>
        <p>内置 Textm 精简版 · 打开服务端实例目录中的文本文件</p>
      </div>
    </div>
    <section class="card editor-card">
      <div class="editor-row">
        <input class="input" id="editor-path" list="editor-file-list" placeholder="相对实例目录的文件路径，例如 config.json" value="${esc(saved)}" autocomplete="off">
        <datalist id="editor-file-list"></datalist>
        <button class="btn primary" id="editor-open">打开文本编辑器</button>
        <button class="btn" id="editor-refresh-files">刷新文件</button>
      </div>
      <div class="hint" id="editor-result">正在读取实例文件列表…</div>
      <div class="hint">编辑器会在运行 ValleyRain 的 Windows 机器上弹出图形窗口（<code>textm.exe --gui</code>）；若服务端没有图形环境，可在服务端 TUI 输入 <code>edit 文件路径</code> 或按 <code>F9</code> 使用终端版编辑器。进入编辑器后可按 <code>Ctrl+O</code> / <code>Alt+M</code> 浏览实例目录的其他文件。</div>
    </section>`;

  const loadFiles = async () => {
    const result = $('#editor-result');
    try {
      const data = await api('/api/editor/files');
      const files = Array.isArray(data.files) ? data.files : [];
      const list = $('#editor-file-list');
      if (list) {
        list.innerHTML = files.map((file) => `<option value="${esc(file)}"></option>`).join('');
      }
      const input = $('#editor-path');
      if (input && (!input.value.trim() || input.value.trim() === 'config.json') && files.length && !files.includes(input.value.trim())) {
        input.value = files.includes('config.json') ? 'config.json' : files[0];
      }
      if (result) {
        result.textContent = files.length
          ? `实例内可编辑文本文件 ${files.length} 个（可直接输入路径或从输入框下拉列表选择）`
          : '实例目录内暂未找到常见文本文件，可手动输入路径。';
      }
    } catch (error) {
      if (result) result.textContent = '读取文件列表失败：' + error.message;
    }
  };

  const openEditor = async (button) => {
    const input = $('#editor-path');
    const path = (input?.value || '').trim() || 'config.json';
    localStorage.setItem('vr.editor.path', path);
    setBusy(button, true);
    try {
      const data = await api('/api/editor/open', { method: 'POST', body: { path } });
      const message = data.message || (data.ok ? '已打开文本编辑器' : '打开失败');
      const result = $('#editor-result');
      if (result) result.textContent = message;
      toast(message, data.ok ? 'success' : 'error', 5000);
    } catch (error) {
      toast(error.message || '打开文本编辑器失败', 'error', 5000);
    } finally {
      setBusy(button, false);
    }
  };

  $('#editor-refresh-files')?.addEventListener('click', loadFiles);
  $('#editor-open')?.addEventListener('click', (event) => openEditor(event.currentTarget));
  $('#editor-path')?.addEventListener('keydown', (event) => {
    if (event.key === 'Enter') openEditor($('#editor-open'));
  });
  loadFiles();
}

/* ------------------------------------------------------------------ about */
function viewAbout(root) {
  const version = S.overview?.version ? `v${esc(S.overview.version)}` : '';
  root.innerHTML = `
    <div class="page-head">
      <div>
        <h2>关于</h2>
        <p>ValleyRain 谷雨端服务端${version ? ` · ${version}` : ''}</p>
      </div>
    </div>
    <section class="card about-card">
      <div class="about-brand">
        <div>
          <div class="about-title">ValleyRain</div>
          <div class="about-sub">谷雨端服务端 · 无头多人服务器</div>
        </div>
      </div>
      <div class="about-lines">
        <p>作者：mmm</p>
        <p>QQ群：1137018602</p>
        <p>鸣谢：@安然的岛不叫安然 @尤希娅 (ᐡ⦁⩊⦁⸝⸝ᐡ ) @氵</p>
      </div>
    </section>`;
}

/* ------------------------------------------------------------------ views + boot */
const VIEWS = {
  dashboard: viewDashboard,
  console: viewConsole,
  logs: viewLogs,
  plugins: viewPlugins,
  mods: viewMods,
  editor: viewEditor,
  wiki: viewWiki,
  manage: viewManage,
  settings: viewSettings,
  about: viewAbout
};

function showLogin() {
  stopPolling();
  stopHistoryPolling();
  $('#app').hidden = true;
  $('#login').hidden = false;
  setConnection(false);
}

async function startApp() {
  $('#login').hidden = true;
  $('#app').hidden = false;
  startPolling();
  startModMarketPolling();
  go('dashboard');
}

async function bootstrap() {
  initTheme();
  initRail();

  if (APP_BASE) {
    const back = document.getElementById('back-to-panel');
    if (back) back.hidden = false;
  }

  $('#menu-btn')?.addEventListener('click', openSidebar);
  $('#scrim')?.addEventListener('click', closeSidebar);
  $('#lock-btn')?.addEventListener('click', () => {
    localStorage.removeItem('vr.token');
    S.token = '';
    showLogin();
    $('#login-hint').textContent = '已锁定，请重新输入令牌。';
  });

  $$('.nav-item').forEach((btn) => {
    btn.addEventListener('click', () => go(btn.dataset.page));
  });

  window.addEventListener('message', (event) => {
    if (event.data?.type !== 'vr-wiki-navigate') return;
    const page = String(event.data.page || '');
    if (!WIKI_PAGES.some((item) => item.key === page)) return;
    if ($('#wiki-nav')) setWikiPage(page);
  });

  $('#login-form')?.addEventListener('submit', async (event) => {
    event.preventDefault();
    const input = $('#token-input');
    const button = $('#login-btn');
    const hint = $('#login-hint');

    S.token = input.value.trim();
    localStorage.setItem('vr.token', S.token);
    setBusy(button, true);
    hint.textContent = '';

    try {
      await api('/api/ping', { timeout: 8000 });
      await startApp();
    } catch (error) {
      S.token = '';
      localStorage.removeItem('vr.token');
      hint.textContent = error.status === 401 ? '令牌不正确，请重试。' : `无法连接：${error.message}`;
    } finally {
      setBusy(button, false);
    }
  });

  $('#token-input')?.addEventListener('keydown', (event) => {
    if (event.key === 'Enter') {
      event.preventDefault();
      $('#login-form').requestSubmit();
    }
  });

  try {
    const ping = await api('/api/ping', { timeout: 8000 });
    if (ping.authRequired === false) {
      $('#login-hint').textContent = '';
    }
    await startApp();
  } catch (error) {
    showLogin();
    if (error.status === 401) {
      $('#login-hint').textContent = '需要访问令牌。';
    } else {
      $('#login-hint').textContent = `无法连接服务端：${error.message}`;
    }
    $('#token-input')?.focus();
  }
}

bootstrap();
