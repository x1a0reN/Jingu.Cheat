/* ============================================================
 * hotkey-recorder.js — 热键面板 + QuickBar 编辑(task 13.4)
 *
 * 在"游戏" tab 末尾追加一张"热键 / Hotkeys"卡片,提供:
 *   1) 方案下拉框   default / combat / field 切换(R22.4 / R22.7)
 *   2) 热键表       每行一个 action,显示当前键 + 录制按钮 + 恢复默认
 *   3) 录制流程     5 秒倒计时,捕获 keydown,推送给后端
 *   4) 冲突弹窗     收到 hotkey-conflict 事件 → 原生 confirm 决定替换 / 取消
 *   5) QuickBar 编辑 收到 quickbar-edit 事件 → 原生 prompt 让用户输入 actionId
 *
 * 设计要点:
 *   - 和 ui-feedback.js 同款 cheatIpc 等待方式:存在即绑,否则 100ms 轮询。
 *   - 热键表渲染依赖 hotkey.list,任何 op 完成后都重新拉一次,保持表格 ↔ 后端
 *     状态一致。性能不是热点(总动作数 < 50 量级)。
 *   - 录制时给整张表加 .hotkey-recording 类,禁用其他录制按钮,避免并发录制。
 *   - 捕获 keydown 时排除纯修饰键(Control/Shift/Alt)单独触发,只接组合键
 *     的"主键"那一击;e.preventDefault() 阻止 Tab / Esc 触发浏览器行为。
 *   - 不依赖第三方库,纯 vanilla DOM。
 * ============================================================ */
(function () {
  'use strict';

  // ---------- 常量 ----------

  const RECORDING_TIMEOUT_MS = 5000;
  const HOTKEY_MODULE = 'hotkey';
  const QUICKBAR_MODULE = 'quickbar';

  // 后端事件 topic(与 CheatEventStream 常量一致)。
  const TOPIC_HOTKEY_CONFLICT = 'hotkey-conflict';
  const TOPIC_QUICKBAR_EDIT = 'quickbar-edit';

  // ---------- 局部状态 ----------

  let cardEl = null;            // 整个热键卡片
  let schemeSelectEl = null;    // 方案下拉框
  let actionsTbodyEl = null;    // 热键表 <tbody>

  /** 当前正在录制的 actionId;null 表示没有录制。 */
  let recordingActionId = null;
  /** 倒计时定时器。 */
  let recordingTimerId = 0;
  /** 倒计时起始时间(performance.now)。 */
  let recordingStartedAt = 0;
  /** 记录被录制按钮原文,取消时恢复。 */
  let recordingButtonOriginalText = '';
  /** 全局 keydown 监听,录制结束统一移除。 */
  let recordingKeydownHandler = null;

  // ---------- 入口 ----------

  function bootstrap() {
    mountCard();
    waitIpcReady();
  }

  function waitIpcReady() {
    if (window.cheatIpc) {
      onIpcReady(window.cheatIpc);
      return;
    }
    let tries = 0;
    const timer = setInterval(() => {
      tries++;
      if (window.cheatIpc) {
        clearInterval(timer);
        onIpcReady(window.cheatIpc);
      } else if (tries >= 50) {
        // 5s 仍未就绪:面板进入降级展示态,后端暂不可用。
        clearInterval(timer);
        showFallbackEmpty('cheatBridge 未就绪,热键功能暂不可用。');
      }
    }, 100);
  }

  function onIpcReady(ipc) {
    // 订阅冲突 / 长按事件
    if (typeof ipc.on === 'function') {
      ipc.on(TOPIC_HOTKEY_CONFLICT, handleHotkeyConflict);
      ipc.on(TOPIC_QUICKBAR_EDIT, handleQuickbarEdit);
    }
    // 首次拉取数据
    refreshSchemes();
    refreshActions();
  }

  // ---------- 卡片挂载 ----------

  function mountCard() {
    const gamePane = document.querySelector('.tab-pane[data-pane="game"]');
    if (!gamePane) return;

    // 防御:重复挂载短路。
    if (gamePane.querySelector('.hotkey-card')) return;

    const card = document.createElement('div');
    card.className = 'card hotkey-card';
    card.innerHTML = [
      '<div class="card-header">',
      '  <span class="card-title"><span class="card-title-dot"></span>热键 / Hotkeys</span>',
      '  <span class="card-subtitle">录制 / 方案切换 / 恢复默认</span>',
      '</div>',
      '<div class="card-body">',
      '  <div class="field">',
      '    <span class="field-label">热键方案',
      '      <span class="field-hint">切换后立即生效</span>',
      '    </span>',
      '    <select class="select hotkey-scheme-select"></select>',
      '  </div>',
      '  <div class="hotkey-table-wrap">',
      '    <table class="hotkey-table">',
      '      <thead>',
      '        <tr>',
      '          <th class="col-name">动作</th>',
      '          <th class="col-key">当前热键</th>',
      '          <th class="col-actions">操作</th>',
      '        </tr>',
      '      </thead>',
      '      <tbody class="hotkey-actions-tbody">',
      '        <tr><td colspan="3" class="empty">加载中…</td></tr>',
      '      </tbody>',
      '    </table>',
      '  </div>',
      '</div>',
    ].join('');

    gamePane.appendChild(card);

    cardEl = card;
    schemeSelectEl = card.querySelector('.hotkey-scheme-select');
    actionsTbodyEl = card.querySelector('.hotkey-actions-tbody');

    schemeSelectEl.addEventListener('change', onSchemeChange);
  }

  function showFallbackEmpty(text) {
    if (!actionsTbodyEl) return;
    actionsTbodyEl.innerHTML =
      '<tr><td colspan="3" class="empty">' + escapeHtml(text) + '</td></tr>';
  }

  // ---------- 数据刷新 ----------

  async function refreshSchemes() {
    const ipc = window.cheatIpc;
    if (!ipc || !schemeSelectEl) return;
    try {
      const data = await ipc.call(HOTKEY_MODULE, 'list-schemes', {});
      const schemes = (data && data.schemes) || [];
      const active = (data && data.active) || 'default';

      schemeSelectEl.innerHTML = '';
      if (!schemes.length) {
        // 没有 DefineScheme 注入(任务 8.4 之前的运行环境):显示默认占位
        const opt = document.createElement('option');
        opt.value = active;
        opt.textContent = active + ' (仅当前)';
        schemeSelectEl.appendChild(opt);
        schemeSelectEl.disabled = true;
        return;
      }
      schemeSelectEl.disabled = false;
      for (const name of schemes) {
        const opt = document.createElement('option');
        opt.value = name;
        opt.textContent = displayNameForScheme(name);
        if (name === active) opt.selected = true;
        schemeSelectEl.appendChild(opt);
      }
    } catch (err) {
      // 列方案失败不影响录制功能,降级为只读
      console.warn('[hotkey] list-schemes 失败:', err && err.message);
      schemeSelectEl.disabled = true;
    }
  }

  async function refreshActions() {
    const ipc = window.cheatIpc;
    if (!ipc || !actionsTbodyEl) return;
    try {
      const data = await ipc.call(HOTKEY_MODULE, 'list', {});
      const actions = (data && data.actions) || [];
      renderActions(actions);
    } catch (err) {
      console.warn('[hotkey] list 失败:', err && err.message);
      showFallbackEmpty('热键列表加载失败: ' + (err && err.message ? err.message : ''));
    }
  }

  function renderActions(actions) {
    if (!actionsTbodyEl) return;
    if (!actions.length) {
      actionsTbodyEl.innerHTML =
        '<tr><td colspan="3" class="empty">暂无可配置的热键。</td></tr>';
      return;
    }

    const frag = document.createDocumentFragment();
    for (const a of actions) {
      const tr = document.createElement('tr');
      tr.dataset.actionId = a.id;

      const tdName = document.createElement('td');
      tdName.className = 'col-name';
      tdName.textContent = a.displayName || a.id;
      tr.appendChild(tdName);

      const tdKey = document.createElement('td');
      tdKey.className = 'col-key';
      tdKey.innerHTML =
        '<span class="kbd">' + escapeHtml(formatKeyCombo(a.key, a.modifiers)) + '</span>' +
        (a.isDefault ? '' : '<span class="hotkey-changed" title="已被修改">·</span>');
      tr.appendChild(tdKey);

      const tdActions = document.createElement('td');
      tdActions.className = 'col-actions';
      tdActions.innerHTML = [
        '<button type="button" class="btn btn-record" data-action="record">录制</button>',
        '<button type="button" class="btn btn-reset" data-action="reset">恢复默认</button>',
      ].join(' ');
      tr.appendChild(tdActions);

      tdActions.querySelector('[data-action="record"]')
        .addEventListener('click', () => onRecordClick(a.id));
      tdActions.querySelector('[data-action="reset"]')
        .addEventListener('click', () => onResetClick(a.id));

      frag.appendChild(tr);
    }
    actionsTbodyEl.innerHTML = '';
    actionsTbodyEl.appendChild(frag);
  }

  // ---------- 录制流程 ----------

  function onRecordClick(actionId) {
    if (!actionId) return;
    if (recordingActionId) {
      // 已有录制在进行中:点击同一行视作"取消",其它行忽略。
      if (recordingActionId === actionId) cancelRecording('user-click');
      return;
    }
    startRecording(actionId);
  }

  function startRecording(actionId) {
    const tr = findRowByActionId(actionId);
    if (!tr) return;
    const btn = tr.querySelector('[data-action="record"]');
    if (!btn) return;

    recordingActionId = actionId;
    recordingStartedAt = performance.now();
    recordingButtonOriginalText = btn.textContent;
    btn.classList.add('is-recording');
    cardEl && cardEl.classList.add('hotkey-recording');
    updateRecordingCountdown(btn);

    recordingTimerId = setInterval(() => {
      const elapsed = performance.now() - recordingStartedAt;
      if (elapsed >= RECORDING_TIMEOUT_MS) {
        cancelRecording('timeout');
        return;
      }
      updateRecordingCountdown(btn);
    }, 200);

    recordingKeydownHandler = (e) => onRecordingKeydown(e, actionId);
    // capture: true 让我们抢先于其他 listener 拿到事件,Esc 也能立即取消
    document.addEventListener('keydown', recordingKeydownHandler, true);
  }

  function updateRecordingCountdown(btn) {
    const remaining = Math.max(0, RECORDING_TIMEOUT_MS - (performance.now() - recordingStartedAt));
    const sec = Math.ceil(remaining / 1000);
    btn.textContent = '按下任意键… ' + sec + 's';
  }

  function onRecordingKeydown(e, actionId) {
    if (recordingActionId !== actionId) return;

    // Esc 主动取消
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      cancelRecording('escape');
      return;
    }

    // 纯修饰键不算"按下任意键"
    if (e.key === 'Control' || e.key === 'Shift' || e.key === 'Alt' ||
        e.key === 'Meta'    || e.key === 'OS') {
      return;
    }

    e.preventDefault();
    e.stopPropagation();

    const key = mapKeyToUnityCode(e);
    if (!key) {
      // 无法映射的键(如 Compose / Process)忽略,继续等下一个有效按键
      return;
    }
    const modifiers = formatModifiers(e);

    // 提交到后端,发送过程中先把录制状态收回(避免 5s 超时与请求往返互相打架)。
    finishRecording();
    sendStartRecording(actionId, key, modifiers);
  }

  function cancelRecording(reason) {
    if (!recordingActionId) return;
    const actionId = recordingActionId;
    finishRecording();

    // 通知后端清理状态;timeout 情况下后端会自然超时,不强制调一次也无碍。
    const ipc = window.cheatIpc;
    if (ipc) {
      ipc.call(HOTKEY_MODULE, 'cancel-rebind', { id: actionId })
        .catch(() => { /* 软失败 */ });
    }
  }

  function finishRecording() {
    if (recordingTimerId) {
      clearInterval(recordingTimerId);
      recordingTimerId = 0;
    }
    if (recordingKeydownHandler) {
      document.removeEventListener('keydown', recordingKeydownHandler, true);
      recordingKeydownHandler = null;
    }
    if (recordingActionId) {
      const tr = findRowByActionId(recordingActionId);
      if (tr) {
        const btn = tr.querySelector('[data-action="record"]');
        if (btn) {
          btn.classList.remove('is-recording');
          btn.textContent = recordingButtonOriginalText || '录制';
        }
      }
    }
    recordingActionId = null;
    recordingStartedAt = 0;
    recordingButtonOriginalText = '';
    cardEl && cardEl.classList.remove('hotkey-recording');
  }

  // ---------- 后端调用 ----------

  async function sendStartRecording(actionId, key, modifiers) {
    const ipc = window.cheatIpc;
    if (!ipc) return;
    try {
      const data = await ipc.call(HOTKEY_MODULE, 'start-recording', {
        id: actionId,
        key: key,
        modifiers: modifiers,
      });
      // 立即刷新一次,保证 UI 同步;冲突态由 hotkey-conflict 事件触发弹窗。
      const status = data && data.status;
      if (status === 'bound' || status === 'timeout' || status === 'ignored') {
        await refreshActions();
      }
      // status === 'conflict':等 hotkey-conflict 事件弹原生 confirm。
    } catch (err) {
      console.warn('[hotkey] start-recording 失败:', err && err.message);
    }
  }

  async function onResetClick(actionId) {
    const ipc = window.cheatIpc;
    if (!ipc) return;
    try {
      await ipc.call(HOTKEY_MODULE, 'reset', { id: actionId });
      await refreshActions();
    } catch (err) {
      console.warn('[hotkey] reset 失败:', err && err.message);
    }
  }

  async function onSchemeChange(e) {
    const ipc = window.cheatIpc;
    if (!ipc) return;
    const name = e.target.value;
    try {
      await ipc.call(HOTKEY_MODULE, 'switch-scheme', { name: name });
      await refreshActions();
    } catch (err) {
      console.warn('[hotkey] switch-scheme 失败:', err && err.message);
      // 切换失败,回拉一次保证下拉框对齐后端状态
      await refreshSchemes();
    }
  }

  // ---------- 事件回调 ----------

  function handleHotkeyConflict(payload) {
    if (!payload) return;
    const requested = payload.requested || '';
    const existing  = payload.existing  || '';
    const key       = payload.key       || '';
    const modifiers = payload.modifiers || 'None';

    const text =
      '热键 ' + formatKeyCombo(key, modifiers) +
      ' 已被 ' + (existing || '<未知>') + ' 占用。\n' +
      '是否替换为 ' + (requested || '<当前>') + '?';

    // 原生 confirm 在 CefSharp 内会被默认 accept,因此通过 ipc.handleDialog 路径
    // 走的是 confirm-rebind / cancel-rebind 显式 op,不依赖浏览器对话框返回值。
    const replace = window.confirm(text);
    const ipc = window.cheatIpc;
    if (!ipc) return;

    if (replace) {
      ipc.call(HOTKEY_MODULE, 'confirm-rebind', {
        id: requested,
        key: key,
        modifiers: modifiers,
        replace: true,
      })
      .then(() => refreshActions())
      .catch(err => console.warn('[hotkey] confirm-rebind 失败:', err && err.message));
    } else {
      ipc.call(HOTKEY_MODULE, 'cancel-rebind', { id: requested })
        .catch(() => { /* 软失败 */ });
    }
  }

  function handleQuickbarEdit(payload) {
    if (!payload) return;
    const slot = payload.slot;
    if (typeof slot !== 'number') return;

    const input = window.prompt(
      '编辑快捷条槽位 ' + slot + '\n' +
      '输入要绑定的 actionId(留空清除绑定):'
    );
    const ipc = window.cheatIpc;
    if (!ipc) return;

    if (input === null) return; // 用户点取消
    const trimmed = input.trim();
    if (trimmed.length === 0) {
      ipc.call(QUICKBAR_MODULE, 'clear', { slot: slot })
        .catch(err => console.warn('[quickbar] clear 失败:', err && err.message));
    } else {
      ipc.call(QUICKBAR_MODULE, 'bind', { slot: slot, actionId: trimmed })
        .catch(err => console.warn('[quickbar] bind 失败:', err && err.message));
    }
  }

  // ---------- 工具函数 ----------

  /**
   * 把 KeyboardEvent 映射为 UnityEngine.KeyCode 字符串名(后端 HotkeyAction.CurrentKey 的格式)。
   * 这里只覆盖常用键(F1..F12 / 字母 / 数字 / 方向 / Esc / Tab / Space 等),
   * 未覆盖的键返回 null,让上层继续等下一个按键。
   */
  function mapKeyToUnityCode(e) {
    const code = e.code || '';
    const key = e.key || '';

    // F1..F24
    if (/^F\d+$/.test(code)) return code;

    // 字母 KeyA..KeyZ → A..Z
    if (/^Key[A-Z]$/.test(code)) return code.charAt(3);

    // 主键盘数字 Digit0..Digit9 → Alpha0..Alpha9
    if (/^Digit\d$/.test(code)) return 'Alpha' + code.charAt(5);

    // 小键盘数字 Numpad0..Numpad9 → Keypad0..Keypad9
    if (/^Numpad\d$/.test(code)) return 'Keypad' + code.charAt(6);

    // 方向键
    switch (code) {
      case 'ArrowUp':    return 'UpArrow';
      case 'ArrowDown':  return 'DownArrow';
      case 'ArrowLeft':  return 'LeftArrow';
      case 'ArrowRight': return 'RightArrow';
      case 'Space':      return 'Space';
      case 'Enter':      return 'Return';
      case 'Tab':        return 'Tab';
      case 'Backspace':  return 'Backspace';
      case 'Delete':     return 'Delete';
      case 'Insert':     return 'Insert';
      case 'Home':       return 'Home';
      case 'End':        return 'End';
      case 'PageUp':     return 'PageUp';
      case 'PageDown':   return 'PageDown';
      case 'Escape':     return 'Escape';
      case 'Minus':      return 'Minus';
      case 'Equal':      return 'Equals';
      case 'BracketLeft':  return 'LeftBracket';
      case 'BracketRight': return 'RightBracket';
      case 'Backslash':    return 'Backslash';
      case 'Semicolon':    return 'Semicolon';
      case 'Quote':        return 'Quote';
      case 'Comma':        return 'Comma';
      case 'Period':       return 'Period';
      case 'Slash':        return 'Slash';
      case 'Backquote':    return 'BackQuote';
      case 'NumpadAdd':      return 'KeypadPlus';
      case 'NumpadSubtract': return 'KeypadMinus';
      case 'NumpadMultiply': return 'KeypadMultiply';
      case 'NumpadDivide':   return 'KeypadDivide';
      case 'NumpadDecimal':  return 'KeypadPeriod';
      case 'NumpadEnter':    return 'KeypadEnter';
    }

    // 兜底:e.key 是单字符且可打印 → 直接拿大写
    if (key.length === 1) {
      const ch = key.toUpperCase();
      if (ch >= 'A' && ch <= 'Z') return ch;
    }
    return null;
  }

  function formatModifiers(e) {
    const parts = [];
    if (e.ctrlKey)  parts.push('Ctrl');
    if (e.shiftKey) parts.push('Shift');
    if (e.altKey)   parts.push('Alt');
    return parts.length ? parts.join('|') : 'None';
  }

  function formatKeyCombo(key, modifiers) {
    const parts = [];
    if (modifiers && modifiers !== 'None') {
      parts.push.apply(parts, modifiers.split('|').filter(Boolean));
    }
    if (key) parts.push(key);
    return parts.length ? parts.join(' + ') : '(未绑定)';
  }

  function displayNameForScheme(name) {
    switch (name) {
      case 'default': return '默认';
      case 'combat':  return '战斗向';
      case 'field':   return '日常向';
      default:        return name;
    }
  }

  function findRowByActionId(actionId) {
    if (!actionsTbodyEl || !actionId) return null;
    return actionsTbodyEl.querySelector('tr[data-action-id="' + cssEscape(actionId) + '"]');
  }

  function cssEscape(s) {
    // 简化版 CSS.escape:仅处理常见字符。actionId 一般是 'player.toggleLockHp' 形式,无需复杂转义。
    return String(s).replace(/[^a-zA-Z0-9_\-\.]/g, '\\$&');
  }

  function escapeHtml(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  // ---------- 启动 ----------

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', bootstrap);
  } else {
    bootstrap();
  }
})();
