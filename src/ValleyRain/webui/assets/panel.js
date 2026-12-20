// ValleyRain multi-instance panel (--panel): instance list, lifecycle actions and logs.

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));

const esc = (value) => String(value ?? '').replace(/[&<>"']/g, (ch) => ({
  '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
}[ch]));

const S = {
  token: localStorage.getItem('vr.panel.token') || '',
  instances: [],
  timer: null,
  loading: false,
  logId: '',
  logTimer: null,
  authRequired: false,
  version: '',
  lastSignature: '',
  editId: ''
};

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

async function api(path, { method = 'GET', body = null } = {}) {
  const headers = {};
  if (body !== null) headers['Content-Type'] = 'application/json';
  if (S.token) headers['X-Auth-Token'] = S.token;

  let response;
  try {
    response = await fetch(path, {
      method,
      headers,
      body: body !== null ? JSON.stringify(body) : undefined
    });
  } catch {
    throw Object.assign(new Error('无法连接面板'), { status: 0 });
  }

  const text = await response.text();
  let data = {};
  if (text) {
    try { data = JSON.parse(text); } catch { data = { raw: text }; }
  }
  if (response.status === 401) {
    throw Object.assign(new Error(data.error || 'unauthorized'), { status: 401, data });
  }
  if (!response.ok) {
    throw Object.assign(new Error(data.error || data.message || `HTTP ${response.status}`), { status: response.status, data });
  }
  return data;
}

function fmtUptime(seconds) {
  const total = Math.max(0, Math.floor(Number(seconds) || 0));
  if (!total) return '';
  const d = Math.floor(total / 86400);
  const h = Math.floor((total % 86400) / 3600);
  const m = Math.floor((total % 3600) / 60);
  const s = total % 60;
  if (d > 0) return `${d}天 ${h}时`;
  if (h > 0) return `${h}时 ${m}分`;
  if (m > 0) return `${m}分 ${s}秒`;
  return `${s}秒`;
}

function statusInfo(status) {
  switch (status) {
    case 'running': return { text: '运行中', dot: 'ok' };
    case 'starting': return { text: '启动中', dot: 'warn' };
    default: return { text: '已停止', dot: '' };
  }
}

function setConn(ok, text) {
  $('#conn-dot').className = `status-dot ${ok ? 'ok' : 'bad'}`;
  $('#conn-text').textContent = text;
}

function showLogin(hint = '') {
  $('#login').hidden = false;
  $('#app').hidden = true;
  $('#login-hint').textContent = hint;
  if (S.token) $('#token-input').value = S.token;
}

function showApp() {
  $('#login').hidden = true;
  $('#app').hidden = false;
}

/* ------------------------------------------------------------------ render */

function renderInstances() {
  const grid = $('#instances');
  const empty = $('#empty-state');

  if (!S.instances.length) {
    grid.innerHTML = '';
    empty.hidden = false;
    return;
  }
  empty.hidden = true;

  grid.innerHTML = S.instances.map((inst) => {
    const info = statusInfo(inst.status);
    const alive = inst.status !== 'stopped';
    const remoteLabel = `${esc(location.origin)}/i/${esc(inst.id)}/ （直连端口 ${inst.remotePort}）`;
    const webUrl = `/i/${encodeURIComponent(inst.id)}/`;
    const online = inst.status === 'running'
      ? `${inst.playersOnline ?? 0} 人${inst.uptimeSeconds ? ` · ${fmtUptime(inst.uptimeSeconds)}` : ''}`
      : '—';

    return `
      <article class="inst-card" data-id="${esc(inst.id)}">
        <div class="inst-head">
          <div class="inst-title-wrap">
            <span class="status-dot ${info.dot}"></span>
            <div>
              <div class="inst-name">${esc(inst.name)}</div>
              <div class="inst-id mono">${esc(inst.id)} · ${info.text}</div>
            </div>
          </div>
          <span class="pill">${info.text}</span>
        </div>
        <div class="inst-meta">
          <div class="inst-meta-row"><span>游戏端口</span><code>UDP ${inst.gamePort}</code></div>
          <div class="inst-meta-row"><span>WebUI</span><code>${remoteLabel}</code></div>
          <div class="inst-meta-row"><span>在线</span><span>${esc(online)}</span></div>
          <div class="inst-meta-row"><span>目录</span><span class="mono inst-path">${esc(inst.path)}</span></div>
        </div>
        <div class="inst-actions">
          ${alive
            ? `<button class="btn sm" data-action="stop">停止</button>
               <button class="btn sm" data-action="restart">重启</button>`
            : `<button class="btn sm primary" data-action="start">启动</button>`}
          <a class="btn sm" href="${webUrl}" target="_blank" rel="noopener">打开 WebUI</a>
          <button class="btn sm ghost" data-action="edit" title="用内置 Textm 精简版编辑实例文件">编辑文件</button>
          <button class="btn sm ghost" data-action="logs">日志</button>
          <button class="btn sm ghost danger-text" data-action="delete" ${alive ? 'disabled title="请先停止实例"' : ''}>删除</button>
        </div>
      </article>
    `;
  }).join('');
}

function updateCloneOptions() {
  const select = $('#create-clone');
  const current = select.value;
  select.innerHTML = '<option value="">不复制，创建全新实例</option>' + S.instances.map((inst) =>
    `<option value="${esc(inst.id)}">${esc(inst.name)}（${esc(inst.id)}）${inst.status !== 'stopped' ? ' · 运行中' : ''}</option>`
  ).join('');
  if (current && S.instances.some((inst) => inst.id === current)) select.value = current;
}

async function load({ silent = false } = {}) {
  if (S.loading) return;
  S.loading = true;
  try {
    const data = await api('/api/panel/instances');
    const list = Array.isArray(data.instances) ? data.instances : [];
    S.instances = list;
    if (data.panel?.version && data.panel.version !== S.version) {
      S.version = data.panel.version;
      $('#version-pill').textContent = `v${S.version}`;
    }
    const sub = `管理本机所有服务端实例 · 共 ${S.instances.length} 个实例 · 运行中 ${S.instances.filter((item) => item.running).length}`;
    const subNode = $('#panel-sub');
    if (subNode.textContent !== sub) subNode.textContent = sub;

    if ($('#app').hidden || !$('#login').hidden) showApp();

    // Only touch the DOM when something visible actually changed; polling every 2.5s
    // used to rebuild every card and flicker button hover/focus state.
    const signature = JSON.stringify(list.map((item) => [
      item.id, item.name, item.status, item.running, item.pid,
      item.gamePort, item.remotePort, item.remoteEnabled,
      item.playersOnline, item.uptimeSeconds, item.path
    ]));
    if (signature !== S.lastSignature) {
      S.lastSignature = signature;
      renderInstances();
      const createDialog = $('#create-dialog');
      if (!createDialog || !createDialog.open) updateCloneOptions();
    }
    setConn(true, '已连接');
  } catch (error) {
    if (error.status === 401) {
      S.authRequired = Boolean(error.data?.authRequired);
      showLogin(S.token ? '令牌无效，请重新输入。' : '');
      setConn(false, '未认证');
    } else if (!silent) {
      setConn(false, '连接失败');
      toast(error.message || '加载失败', 'error');
    }
  } finally {
    S.loading = false;
  }
}

function startPolling() {
  if (S.timer) clearInterval(S.timer);
  S.timer = setInterval(() => {
    if (!document.hidden && $('#login').hidden) load({ silent: true });
  }, 2500);
}

/* ------------------------------------------------------------------ dialogs */

function confirmDialog(title, body, confirmLabel = '确认', danger = true) {
  return new Promise((resolve) => {
    const dialog = $('#confirm-dialog');
    const ok = $('#confirm-ok');
    $('#confirm-title').textContent = title;
    $('#confirm-body').innerHTML = body;
    ok.textContent = confirmLabel;
    ok.className = danger ? 'btn danger' : 'btn primary';

    const cleanup = (value) => {
      ok.onclick = null;
      $('#confirm-cancel').onclick = null;
      dialog.oncancel = null;
      if (dialog.open) dialog.close();
      resolve(value);
    };

    ok.onclick = () => cleanup(true);
    $('#confirm-cancel').onclick = () => cleanup(false);
    dialog.oncancel = (event) => { event.preventDefault(); cleanup(false); };
    dialog.showModal();
  });
}

function openEditDialog(inst) {
  S.editId = inst.id;
  $('#edit-instance-label').textContent = `实例：${inst.name}（${inst.id}）`;
  $('#edit-path').value = 'config.json';
  $('#edit-error').textContent = '';
  const dialog = $('#edit-dialog');
  if (dialog && !dialog.open) dialog.showModal();
  setTimeout(() => { $('#edit-path')?.focus(); $('#edit-path')?.select(); }, 30);
}

async function submitEdit(event) {
  event.preventDefault();
  const button = $('#edit-submit');
  const errorNode = $('#edit-error');
  errorNode.textContent = '';
  const path = $('#edit-path').value.trim() || 'config.json';
  if (!S.editId) return;

  button.disabled = true;
  try {
    const result = await api('/api/panel/instances/edit', {
      method: 'POST',
      body: { id: S.editId, path }
    });
    if (!result.ok) {
      errorNode.textContent = result.message || result.error || '打开失败';
      return;
    }
    $('#edit-dialog').close();
    toast(result.message || '已打开文本编辑器', 'success', 5000);
  } catch (error) {
    if (error.status === 401) {
      $('#edit-dialog').close();
      showLogin('令牌无效，请重新输入。');
      return;
    }
    errorNode.textContent = error.message || '打开失败';
  } finally {
    button.disabled = false;
  }
}

function openCreateDialog() {
  const dialog = $('#create-dialog');
  $('#create-name').value = '';
  $('#create-id').value = '';
  $('#create-clone').value = '';
  $('#create-error').textContent = '';
  updateCloneOptions();
  dialog.showModal();
  setTimeout(() => $('#create-name').focus(), 30);
}

async function submitCreate(event) {
  event.preventDefault();
  const button = $('#create-submit');
  const errorNode = $('#create-error');
  errorNode.textContent = '';

  const name = $('#create-name').value.trim();
  const id = $('#create-id').value.trim();
  const cloneFrom = $('#create-clone').value;
  if (!name) {
    errorNode.textContent = '请输入实例名称。';
    return;
  }

  button.disabled = true;
  try {
    const result = await api('/api/panel/instances/create', {
      method: 'POST',
      body: { name, id, cloneFrom }
    });
    if (!result.ok) {
      errorNode.textContent = result.error || '创建失败';
      return;
    }
    $('#create-dialog').close();
    toast(result.message || '实例已创建', 'success');
    await load();
  } catch (error) {
    if (error.status === 401) {
      $('#create-dialog').close();
      showLogin('令牌无效，请重新输入。');
      return;
    }
    errorNode.textContent = error.message || '创建失败';
  } finally {
    button.disabled = false;
  }
}

async function refreshLogs() {
  const id = S.logId;
  if (!id) return;
  try {
    const data = await api(`/api/panel/instances/logs?id=${encodeURIComponent(id)}&lines=400`);
    if (S.logId !== id) return;
    if (!data.ok) {
      $('#logs-content').textContent = data.error || '读取日志失败';
      return;
    }
    $('#logs-file').textContent = data.file ? `logs/${data.file}` : '';
    const lines = Array.isArray(data.lines) ? data.lines : [];
    $('#logs-content').textContent = lines.length ? lines.join('\n') : (data.message || '暂无日志。');
    const pre = $('#logs-content');
    pre.scrollTop = pre.scrollHeight;
  } catch (error) {
    if (error.status === 401) {
      $('#logs-dialog').close();
      showLogin('令牌无效，请重新输入。');
      return;
    }
    $('#logs-content').textContent = error.message || '读取日志失败';
  }
}

function openLogs(inst) {
  S.logId = inst.id;
  $('#logs-title').textContent = `${inst.name} · 日志`;
  $('#logs-file').textContent = '';
  $('#logs-content').textContent = '加载中…';
  const dialog = $('#logs-dialog');
  if (!dialog.open) dialog.showModal();
  refreshLogs();
  if (S.logTimer) clearInterval(S.logTimer);
  S.logTimer = setInterval(refreshLogs, 2500);
}

function closeLogs() {
  S.logId = '';
  if (S.logTimer) {
    clearInterval(S.logTimer);
    S.logTimer = null;
  }
  const dialog = $('#logs-dialog');
  if (dialog.open) dialog.close();
}

/* ------------------------------------------------------------------ actions */

async function runAction(id, action, button) {
  const inst = S.instances.find((item) => item.id === id);
  if (!inst) return;
  if (action === 'delete') {
    const confirmed = await confirmDialog(
      '删除实例',
      `确定删除实例 <b>${esc(inst.name)}</b>（<code>${esc(inst.id)}</code>）吗？<br><br>实例目录会移入 <code>instances/.trash</code>，不会立即物理删除。`,
      '删除实例'
    );
    if (!confirmed) return;
  }

  if (button) button.disabled = true;
  if (button) button.classList.add('is-busy');
  try {
    const result = await api('/api/panel/instances/action', {
      method: 'POST',
      body: { id, action }
    });
    if (!result.ok) {
      toast(result.error || '操作失败', 'error');
    } else {
      toast(result.message || '操作成功', 'success');
      // Optimistically apply the returned snapshot so buttons react immediately.
      if (action === 'delete') {
        S.instances = S.instances.filter((item) => item.id !== id);
      } else if (result.instance) {
        const index = S.instances.findIndex((item) => item.id === id);
        if (index >= 0) S.instances[index] = result.instance;
        else S.instances.push(result.instance);
      }
      S.lastSignature = '';
      renderInstances();
    }
    await load({ silent: true });
  } catch (error) {
    if (error.status === 401) {
      showLogin('令牌无效，请重新输入。');
      return;
    }
    toast(error.message || '操作失败', 'error');
  } finally {
    if (button && document.body.contains(button)) {
      button.disabled = false;
      button.classList.remove('is-busy');
    }
  }
}

/* ------------------------------------------------------------------ bootstrap */

function bindEvents() {
  $('#login-form').addEventListener('submit', async (event) => {
    event.preventDefault();
    S.token = $('#token-input').value.trim();
    localStorage.setItem('vr.panel.token', S.token);
    if (S.token) localStorage.setItem('vr.token', S.token);
    $('#login-hint').textContent = '';
    await load();
    if (!$('#app').hidden) startPolling();
  });

  $('#refresh-btn').addEventListener('click', async () => {
    await load();
    toast('已刷新', 'info', 1400);
  });

  $('#about-btn')?.addEventListener('click', () => {
    const versionNode = $('#about-version');
    if (versionNode) {
      versionNode.textContent = S.version
        ? `ValleyRain v${S.version} · 谷雨端服务端`
        : '谷雨端服务端';
    }
    const dialog = $('#about-dialog');
    if (dialog && !dialog.open) dialog.showModal();
  });
  $('#about-close')?.addEventListener('click', () => $('#about-dialog')?.close());
  $('#about-dialog')?.addEventListener('click', (event) => {
    if (event.target === $('#about-dialog')) $('#about-dialog')?.close();
  });

  $('#create-btn').addEventListener('click', openCreateDialog);
  $('#edit-cancel')?.addEventListener('click', () => $('#edit-dialog')?.close());
  $('#edit-form')?.addEventListener('submit', submitEdit);
  $('#edit-dialog')?.addEventListener('click', (event) => {
    if (event.target === $('#edit-dialog')) $('#edit-dialog')?.close();
  });
  $('#create-cancel').addEventListener('click', () => $('#create-dialog').close());
  $('#create-form').addEventListener('submit', submitCreate);

  $('#logs-close').addEventListener('click', closeLogs);
  $('#logs-refresh').addEventListener('click', refreshLogs);
  $('#logs-dialog').addEventListener('close', () => {
    S.logId = '';
    if (S.logTimer) {
      clearInterval(S.logTimer);
      S.logTimer = null;
    }
  });
  $('#logs-dialog').addEventListener('click', (event) => {
    if (event.target === $('#logs-dialog')) closeLogs();
  });
  $('#create-dialog').addEventListener('click', (event) => {
    if (event.target === $('#create-dialog')) $('#create-dialog').close();
  });

  $('#instances').addEventListener('click', (event) => {
    const button = event.target.closest('button[data-action]');
    if (!button) return;
    const card = button.closest('.inst-card');
    if (!card) return;
    const id = card.dataset.id;
    const action = button.dataset.action;
    if (action === 'logs') {
      const inst = S.instances.find((item) => item.id === id);
      if (inst) openLogs(inst);
      return;
    }
    if (action === 'edit') {
      const inst = S.instances.find((item) => item.id === id);
      if (inst) openEditDialog(inst);
      return;
    }
    runAction(id, action, button);
  });
}

async function bootstrap() {
  bindEvents();
  try {
    const ping = await api('/api/panel/ping');
    S.authRequired = Boolean(ping.authRequired);
    if (ping.version) {
      S.version = ping.version;
      $('#version-pill').textContent = `v${ping.version}`;
    }
  } catch {
    // The ping endpoint is anonymous; failing means the panel is unreachable.
    setConn(false, '连接失败');
  }

  await load();
  if (!$('#app').hidden) startPolling();
}

bootstrap();
