(function () {
  'use strict';

  const DIR_META = [
    { id: 'Left',  label: '4 左', color: '#7dd3fc' },
    { id: 'Down',  label: '2 下', color: '#7dd3fc' },
    { id: 'Right', label: '6 右', color: '#7dd3fc' },
    { id: 'Up',    label: '8 上', color: '#7dd3fc' },
  ];

  const BTN_META = [
    { id: 'P',     label: 'P 拳',    color: '#A55EEA' },
    { id: 'K',     label: 'K 脚',    color: '#2E9BFF' },
    { id: 'S',     label: 'S 斩',    color: '#19B573' },
    { id: 'HS',    label: 'HS 重斩', color: '#EF4444' },
    { id: 'D',     label: 'D 尘击',  color: '#F59E0B' },
    { id: 'Dash',  label: 'Dash 跑', color: '#CBD5E1' },
    { id: 'RC',    label: 'RC 浪漫', color: '#EC4899' },
    { id: 'Taunt', label: '挑衅',    color: '#D4C355' },
    { id: 'FD',    label: 'FD 绿防', color: '#22C55E' },
  ];

  const ACTION_LABELS = new Map(
    [...DIR_META, ...BTN_META].map(item => [item.id, item.label])
  );

  const wsStatusEl = document.getElementById('ws-status');
  const dirReadoutEl = document.getElementById('dir-readout');
  const obsUrlText = document.getElementById('obs-url-text');
  const btnCopyObs = document.getElementById('btn-copy-obs');
  const btnResetBinds = document.getElementById('btn-reset-binds');
  const btnResetPos = document.getElementById('btn-reset-pos');
  const btnResetKeys = document.getElementById('btn-reset-keys');
  const btnCancelRebind = document.getElementById('btn-cancel-rebind');
  const rebindToast = document.getElementById('rebind-toast');
  const rebindTargetName = document.getElementById('rebind-target-name');
  const conflictBanner = document.getElementById('conflict-banner');
  const dirBindGrid = document.getElementById('dir-bind-grid');
  const btnBindGrid = document.getElementById('btn-bind-grid');
  const socdButtons = Array.from(document.querySelectorAll('#socd-selector button'));

  const rngOpacity = document.getElementById('rng-opacity');
  const rngScale = document.getElementById('rng-scale');
  const rngTrail = document.getElementById('rng-trail');
  const valOpacity = document.getElementById('val-opacity');
  const valScale = document.getElementById('val-scale');
  const valTrail = document.getElementById('val-trail');

  const chkTrail = document.getElementById('chk-trail');
  const chkDashBall = document.getElementById('chk-dash-ball');
  const chkDesktopOverlay = document.getElementById('chk-desktop-overlay');
  const chkClickThrough = document.getElementById('chk-click-through');

  const previewRenderer = new window.GgstControllerRenderer(
    document.getElementById('live-preview-mount'),
    { scale: 1.0 }
  );

  let currentConfig = null;
  let capturingAction = null;
  let lastSequence = -1;
  let saveTimer = null;
  const chipMap = new Map();

  function formatTrail60Fps(ms) {
    const frames = Math.max(1, Math.round(ms / (1000 / 60)));
    return `${ms}ms · ${frames}F`;
  }

  async function postApi(url, payload) {
    const headers = {
      'Content-Type': 'application/json',
      'X-WDidUDo-Client': '1'
    };
    return fetch(url, {
      method: 'POST',
      headers,
      body: JSON.stringify(payload ?? {})
    });
  }

  function buildBindGrid(container, list) {
    container.textContent = '';
    for (const item of list) {
      const chip = document.createElement('button');
      chip.type = 'button';
      chip.className = 'bind-chip';
      chip.dataset.action = item.id;

      const actionSpan = document.createElement('span');
      actionSpan.className = 'bind-action';
      actionSpan.style.color = item.color;
      actionSpan.textContent = item.label;

      const keySpan = document.createElement('span');
      keySpan.className = 'bind-key';
      keySpan.textContent = '...';

      chip.appendChild(actionSpan);
      chip.appendChild(keySpan);
      chip.addEventListener('click', () => startRebind(item.id));
      container.appendChild(chip);
      chipMap.set(item.id, chip);
    }
  }

  buildBindGrid(dirBindGrid, DIR_META);
  buildBindGrid(btnBindGrid, BTN_META);

  function syncUiFromConfig(cfg) {
    currentConfig = cfg;
    if (cfg.overlayUrl) {
      obsUrlText.textContent = cfg.overlayUrl;
    }

    socdButtons.forEach(btn => {
      btn.classList.toggle('active', btn.dataset.socd === cfg.socdMode);
    });

    const labels = cfg.bindingLabels || {};
    const conflictSet = new Set(cfg.conflictingActions || []);
    for (const [id, chip] of chipMap.entries()) {
      const keyEl = chip.querySelector('.bind-key');
      if (keyEl) keyEl.textContent = labels[id] || '?';
      const hasConflict = conflictSet.has(id);
      chip.classList.toggle('conflict', hasConflict);
      chip.title = hasConflict ? '该动作与其他动作共用了同一物理按键' : '';
    }

    if (conflictSet.size > 0) {
      const names = Array.from(conflictSet).map(id => ACTION_LABELS.get(id) || id);
      conflictBanner.textContent = `提示：检测到共用同一物理按键的动作（${names.join('、')}）。如非故意设置一键宏，建议分开绑定。`;
      conflictBanner.classList.remove('hidden');
    } else {
      conflictBanner.classList.add('hidden');
    }

    const app = cfg.appearance || {};
    const opPct = Math.round((app.panelOpacity ?? 0.44) * 100);
    const scPct = Math.round((app.scale ?? 1.0) * 100);
    const trMs = Math.round(app.trailDurationMs ?? 340);

    rngOpacity.value = opPct;
    valOpacity.textContent = `${opPct}%`;
    rngScale.value = scPct;
    valScale.textContent = `${scPct}%`;
    rngTrail.value = trMs;
    valTrail.textContent = formatTrail60Fps(trMs);

    chkTrail.checked = app.showStickTrail !== false;
    chkDashBall.checked = app.showDashOnBall !== false;
    chkDesktopOverlay.checked = app.showDesktopOverlay !== false;
    chkClickThrough.checked = Boolean(app.clickThrough);

    previewRenderer.applyAppearance({
      panelOpacity: app.panelOpacity,
      trailDurationMs: app.trailDurationMs,
      showStickTrail: app.showStickTrail,
      showDashOnBall: app.showDashOnBall,
      scale: 1.0
    });

    setCapturingState(cfg.capturingAction || null);
  }

  function setCapturingState(actionId) {
    capturingAction = actionId;
    for (const [id, chip] of chipMap.entries()) {
      chip.classList.toggle('capturing', id === actionId);
    }
    if (actionId) {
      rebindTargetName.textContent = ACTION_LABELS.get(actionId) || actionId;
      rebindToast.classList.remove('hidden');
    } else {
      rebindToast.classList.add('hidden');
    }
  }

  async function startRebind(actionId) {
    setCapturingState(actionId);
    await postApi('/api/rebind/start', { actionId });
  }

  async function cancelRebind() {
    setCapturingState(null);
    await postApi('/api/rebind/cancel');
  }

  function scheduleConfigPush() {
    if (!currentConfig) return;
    if (saveTimer) clearTimeout(saveTimer);
    saveTimer = setTimeout(async () => {
      const app = currentConfig.appearance || {};
      // Omit windowLeft/windowTop so slider adjustments never overwrite concurrent desktop drag coordinates
      const payload = {
        port: currentConfig.port,
        socdMode: currentConfig.socdMode,
        bindings: currentConfig.bindings,
        appearance: {
          panelOpacity: app.panelOpacity,
          scale: app.scale,
          trailDurationMs: app.trailDurationMs,
          showStickTrail: app.showStickTrail,
          showDashOnBall: app.showDashOnBall,
          clickThrough: Boolean(app.clickThrough),
          showDesktopOverlay: app.showDesktopOverlay !== false
        }
      };
      await postApi('/api/config', payload);
    }, 60);
  }

  socdButtons.forEach(btn => {
    btn.addEventListener('click', () => {
      if (!currentConfig) return;
      currentConfig.socdMode = btn.dataset.socd;
      socdButtons.forEach(b => b.classList.toggle('active', b === btn));
      scheduleConfigPush();
    });
  });

  rngOpacity.addEventListener('input', () => {
    if (!currentConfig) return;
    const pct = Number(rngOpacity.value);
    valOpacity.textContent = `${pct}%`;
    currentConfig.appearance.panelOpacity = pct / 100;
    previewRenderer.applyAppearance({ panelOpacity: pct / 100, scale: 1.0 });
    scheduleConfigPush();
  });

  rngScale.addEventListener('input', () => {
    if (!currentConfig) return;
    const pct = Number(rngScale.value);
    valScale.textContent = `${pct}%`;
    currentConfig.appearance.scale = pct / 100;
    scheduleConfigPush();
  });

  rngTrail.addEventListener('input', () => {
    if (!currentConfig) return;
    const ms = Number(rngTrail.value);
    valTrail.textContent = formatTrail60Fps(ms);
    currentConfig.appearance.trailDurationMs = ms;
    previewRenderer.applyAppearance({ trailDurationMs: ms, scale: 1.0 });
    scheduleConfigPush();
  });

  chkTrail.addEventListener('change', () => {
    if (!currentConfig) return;
    currentConfig.appearance.showStickTrail = chkTrail.checked;
    previewRenderer.applyAppearance({ showStickTrail: chkTrail.checked, scale: 1.0 });
    scheduleConfigPush();
  });

  chkDashBall.addEventListener('change', () => {
    if (!currentConfig) return;
    currentConfig.appearance.showDashOnBall = chkDashBall.checked;
    previewRenderer.applyAppearance({ showDashOnBall: chkDashBall.checked, scale: 1.0 });
    scheduleConfigPush();
  });

  chkDesktopOverlay.addEventListener('change', () => {
    if (!currentConfig) return;
    currentConfig.appearance.showDesktopOverlay = chkDesktopOverlay.checked;
    scheduleConfigPush();
  });

  chkClickThrough.addEventListener('change', () => {
    if (!currentConfig) return;
    currentConfig.appearance.clickThrough = chkClickThrough.checked;
    scheduleConfigPush();
  });

  btnCopyObs.addEventListener('click', async () => {
    const url = obsUrlText.textContent.trim();
    try {
      await navigator.clipboard.writeText(url);
      btnCopyObs.textContent = '已复制！';
      setTimeout(() => { btnCopyObs.textContent = '复制 OBS 链接'; }, 1400);
    } catch (_) {
      window.prompt('复制以下链接添加到 OBS 浏览器源：', url);
    }
  });

  btnResetBinds.addEventListener('click', async () => {
    const res = await postApi('/api/bindings/reset');
    if (res.ok) {
      syncUiFromConfig(await res.json());
    }
  });

  btnResetPos.addEventListener('click', async () => {
    const res = await postApi('/api/overlay/reset-position');
    if (res.ok) {
      syncUiFromConfig(await res.json());
    }
  });

  btnResetKeys.addEventListener('click', async () => {
    await postApi('/api/keys/reset');
  });

  btnCancelRebind.addEventListener('click', cancelRebind);

  window.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && capturingAction) {
      cancelRebind();
    }
  });

  function highlightLiveChips(state) {
    if (typeof state.sequence === 'number') {
      if (state.sequence < lastSequence) return;
      lastSequence = state.sequence;
    }
    const active = new Set([...(state.activeDirections || []), ...(state.activeButtons || [])]);
    for (const [id, chip] of chipMap.entries()) {
      chip.classList.toggle('active-now', active.has(id));
    }
    dirReadoutEl.textContent = `方向: ${state.direction}`;
  }

  function connectWs() {
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const ws = new WebSocket(`${proto}//${location.host}/ws?role=studio`);

    ws.onopen = () => {
      wsStatusEl.textContent = '实时监听中';
      wsStatusEl.className = 'pill pill-on';
    };

    ws.onmessage = (ev) => {
      try {
        const msg = JSON.parse(ev.data);
        if (msg.type === 'init') {
          if (msg.config) syncUiFromConfig(msg.config);
          if (msg.state) {
            previewRenderer.updateInputState(msg.state);
            highlightLiveChips(msg.state);
          }
        } else if (msg.type === 'input' && msg.state) {
          previewRenderer.updateInputState(msg.state);
          highlightLiveChips(msg.state);
        } else if (msg.type === 'config' && msg.config) {
          syncUiFromConfig(msg.config);
        } else if (msg.type === 'rebind_captured') {
          setCapturingState(null);
        }
      } catch (_) {}
    };

    ws.onclose = () => {
      wsStatusEl.textContent = '断开重连中...';
      wsStatusEl.className = 'pill pill-off';
      setTimeout(connectWs, 1000);
    };

    ws.onerror = () => {
      try { ws.close(); } catch (_) {}
    };
  }

  connectWs();
})();
