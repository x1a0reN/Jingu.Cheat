/* ============================================================
 * panel-binder.js — 声明式 IPC 绑定
 *
 * 给 HTML 控件打 data-ipc-* 标签即可自动接到 window.cheatIpc：
 *
 *   <!-- 开关 toggle：args.enabled = checkbox.checked -->
 *   <input type="checkbox" data-ipc-toggle="player.lock-hp">
 *
 *   <!-- 数值输入：args.value = parseFloat(input.value)，
 *        失焦 / Enter / 200ms debounce 触发；可改 data-ipc-arg -->
 *   <input type="number" data-ipc-input="player.set-hp" data-ipc-arg="value">
 *
 *   <!-- 滑条：默认 args.multiplier = parseFloat(input.value)，
 *        200ms throttle，结束时再补一次 -->
 *   <input type="range" data-ipc-slider="equipment.set-effect-mul"
 *          data-ipc-arg="multiplier"
 *          data-ipc-extra='{"effectId":"Atk"}'>
 *
 *   <!-- 按钮：click 直接派发 -->
 *   <button data-ipc-button="player.one-key-recover">一键恢复</button>
 *
 *   <!-- 按钮 + confirm：点击先 window.confirm 通过才发 -->
 *   <button data-ipc-button="inventory.clear-bag"
 *           data-ipc-confirm="清空背包不可撤销，是否继续？"
 *           data-ipc-extra='{"confirm":true}'>清空背包</button>
 *
 *   <!-- 按钮 + input-source：点击时从同卡片内的 input 读取 number 注入 args
 *        data-ipc-input-source = 目标 input 的 id（多个用逗号分隔）
 *        data-ipc-input-arg    = 注入的参数名（多个用逗号分隔，与 source 一一对应；默认 value） -->
 *   <input id="give-item-id" type="number">
 *   <button data-ipc-button="inventory.give"
 *           data-ipc-input-source="give-item-id"
 *           data-ipc-input-arg="itemId">发放</button>
 *
 *   <!-- 多输入按钮：itemId 与 amount 同时注入 -->
 *   <input id="cur-id" type="number">
 *   <input id="cur-amount" type="number">
 *   <button data-ipc-button="economy.set-currency"
 *           data-ipc-input-source="cur-id,cur-amount"
 *           data-ipc-input-arg="currencyItemId,amount">设置</button>
 *
 *   <!-- 占位：暂无对应后端 op，加 data-ipc-todo 作为提示，binder 跳过 -->
 *   <input class="input" data-ipc-todo="player 模块未实现 set-hp-max">
 *
 * 共享行为：
 *  - data-ipc-extra：JSON 对象，merge 到 args（如 effectId）
 *  - 失败 toast：cheatToast(msg, level)（13.3 段提供）
 *  - 桥不可用：所有绑定控件 disabled = true，桥恢复后自动放开
 *  - 紧急停用：所有 data-ipc-toggle checkbox 视觉归零（后端已先归零）
 *  - 会话裁剪（task 13.2 第 4 段）：订阅 session-changed 事件，按控件
 *    所属模块的 AvailableIn 自动 disabled / 加 .is-session-forbidden 类。
 *    控件可显式声明 data-ipc-module="<id>"（覆盖 spec 解析出的模块）。
 *    含 data-ipc-session-any 的控件不参与会话裁剪（如 about / dev-tools）。
 *  - 状态读回（task 13.5 第 1 段）：启动 / profile-changed 时调用每个出现过的
 *    模块的 get-state op，按控件上的 data-ipc-state-key 把后端 config 字段回填到 UI。
 *    支持的字段路径用点号嵌套（如 "config.lockHp" / "live.maxHp" / "config.effectOverrides.Atk"）。
 *    省略 data-ipc-state-key 的控件保持单向 UI→后端，不接收 read-back。
 *
 * 状态读回（拉后端最新值刷 UI）当前不做，由 13.5 段补。
 * ============================================================ */
(function () {
  'use strict';

  // ---- 常量 ----
  const DEBOUNCE_MS = 200;   // 数值输入连续修改合并发送
  const THROTTLE_MS = 200;   // 滑条节流
  const BIND_FLAG = '__ipcBound';

  const SELECTOR_ALL =
    '[data-ipc-toggle], [data-ipc-input], [data-ipc-slider], [data-ipc-button]';

  // ---- 模块 → AvailableIn 表（与 C# 端 SessionMask 保持一致）----
  // 仅枚举位名集合（"Boot" "Menu" "Field" "Combat" "Minigame"），
  // 控件所属模块未在表中时按 ['Field','Minigame'] 兜底（最常见的 SaveData 写入集）。
  // 与 design.md §5 的 22 模块表 + 各 .cs 的 AvailableIn 字面值一致。
  const MODULE_AVAILABLE_IN = Object.freeze({
    'player':             ['Field', 'Combat', 'Minigame'],
    'team':               ['Field', 'Minigame'],
    'wuxue':              ['Field', 'Minigame'],
    'inventory':          ['Field', 'Minigame'],
    'equipment':          ['Field', 'Combat', 'Minigame'],
    'recipe':             ['Field', 'Minigame'],
    'hunting':            ['Field', 'Minigame'],
    'economy':            ['Field', 'Minigame'],
    'shop':               ['Field'],
    'time':               ['Field'],
    'map':                ['Field'],
    'npc':                ['Field'],
    'task':               ['Field'],
    'faction':            ['Field'],
    'achievement':        ['Field', 'Menu'],
    'minigame':           ['Minigame'],
    'combat':             ['Combat'],
    'combat-buff':        ['Combat'],
    'quickbar':           ['Combat'],
    'hotkey':             ['Boot', 'Menu', 'Field', 'Combat', 'Minigame'],
    'save-manager':       ['Menu', 'Field', 'Combat', 'Minigame'],
    'config':             ['Boot', 'Menu', 'Field', 'Combat', 'Minigame'],
    'gm-console':         ['Menu', 'Field', 'Combat', 'Minigame'],
    'reflection-console': ['Menu', 'Field', 'Combat', 'Minigame'],
  });

  // 当前 SessionState；初始 null = 未知。
  // 重要设计选择：未知会话时控件**默认放行**，让用户能正常点击。
  // 后端 IPC 层通过 SESSION_FORBIDDEN 错误码做最后门禁，前端不重复。
  // 这样即便 SessionDetector 没及时推送 session-changed（如 BepInEx 启动早于
  // SaveManager 单例），UI 也立即可用，不会出现"所有按钮点不动"的 deadlock。
  let _currentSession = null;
  // 桥可用性；与会话裁剪是 AND 关系。
  let _bridgeAvailable = false;

  // ---- 工具 ----
  function parseSpec(value) {
    if (!value || typeof value !== 'string') return null;
    const idx = value.indexOf('.');
    if (idx <= 0 || idx === value.length - 1) return null;
    return { module: value.slice(0, idx), op: value.slice(idx + 1) };
  }

  function parseExtra(el) {
    const raw = el.getAttribute('data-ipc-extra');
    if (!raw) return null;
    try {
      const obj = JSON.parse(raw);
      if (obj && typeof obj === 'object' && !Array.isArray(obj)) return obj;
      console.warn('[panel-binder] data-ipc-extra 必须是 JSON 对象:', raw);
      return null;
    } catch (e) {
      console.warn('[panel-binder] data-ipc-extra JSON parse 失败:', raw, e);
      return null;
    }
  }

  function buildArgs(extra, argName, value) {
    const args = extra ? Object.assign({}, extra) : {};
    if (argName) args[argName] = value;
    return args;
  }

  // 解析控件归属的模块 Id。优先使用显式 data-ipc-module；否则从已绑定的
  // toggle / input / slider / button spec 里取 module 段；都没有 → null。
  function resolveModuleId(el) {
    const explicit = el.getAttribute('data-ipc-module');
    if (explicit) return explicit;
    const attrs = ['data-ipc-toggle', 'data-ipc-input', 'data-ipc-slider', 'data-ipc-button'];
    for (let i = 0; i < attrs.length; i++) {
      const v = el.getAttribute(attrs[i]);
      if (!v) continue;
      const idx = v.indexOf('.');
      if (idx > 0) return v.slice(0, idx);
    }
    return null;
  }

  // 控件是否声明"任意会话都可用"（开发者工具 / 关于 tab 等场景）。
  function isSessionAny(el) {
    return el.hasAttribute('data-ipc-session-any');
  }

  // 当前会话下，控件是否被 SessionState 允许（不计桥可用性）。
  // 设计选择：会话信息缺失（_currentSession==null）时**默认放行**，
  // 由后端 IPC 层用 SESSION_FORBIDDEN 错误码做最后门禁。
  // 这避免"前端把控件全部 disabled 等不到事件就锁死"的 deadlock。
  function isSessionAllowed(el) {
    if (isSessionAny(el)) return true;
    if (_currentSession == null) return true;       // 会话未知 → 放行
    const moduleId = resolveModuleId(el);
    if (!moduleId) return true;
    const allowed = MODULE_AVAILABLE_IN[moduleId];
    if (!allowed) return true;
    return allowed.indexOf(_currentSession) >= 0;
  }

  function toast(msg, level) {
    if (typeof window.cheatToast === 'function') {
      window.cheatToast(msg, level || 'error');
    } else {
      // 13.3 段未就绪时退化为 console
      console.warn('[panel-binder][toast]', level || 'error', msg);
    }
  }

  // ---- 实际派发 ----
  // 返回 Promise，调用方可在 catch 里回滚 UI（toggle 视觉等）。
  function ipcCall(specStr, mod, op, args) {
    const ipc = window.cheatIpc;
    if (!ipc) {
      toast('Bridge 未初始化，操作已忽略', 'warn');
      return Promise.reject(new Error('no-ipc'));
    }
    // 不用 ipc.available 做前置拦截：它是 1Hz flags 的缓存，可能已经过期。
    // 真正发送时 cheatBridge 会主动 TryEnsureOpen；这里放行才能让刚恢复的 Bridge
    // 立刻可用，不至于被前端旧状态锁死。啧，前端缓存当真理是经典翻车点。
    return ipc.call(mod, op, args).catch(function (err) {
      const code = (err && err.code) ? err.code : 'UNKNOWN';
      const msg = (err && err.message) ? err.message : String(err);
      // 用户可见的 toast：短码 + module.op，详细堆栈进 console
      if (code === 'no-mmf') {
        toast('Bridge 暂不可用，已尝试重连：' + specStr, 'warn');
      } else {
        toast(specStr + ' 失败 [' + code + ']', 'error');
      }
      console.warn('[panel-binder] call failed:', specStr, args, msg);
      throw err;
    });
  }

  // ---- 单元绑定 ----
  function bindToggle(el) {
    const spec = parseSpec(el.getAttribute('data-ipc-toggle'));
    if (!spec) return;
    const argName = el.getAttribute('data-ipc-arg') || 'enabled';
    const extra = parseExtra(el);
    const specStr = spec.module + '.' + spec.op;

    el.addEventListener('change', function () {
      if (el.__ipcSuppressEmit) return;
      const desired = !!el.checked;
      const args = buildArgs(extra, argName, desired);
      ipcCall(specStr, spec.module, spec.op, args).catch(function () {
        // 失败回滚 UI，避免误导用户以为开关已生效
        el.checked = !desired;
      });
    });
  }

  function bindInput(el) {
    const spec = parseSpec(el.getAttribute('data-ipc-input'));
    if (!spec) return;
    const argName = el.getAttribute('data-ipc-arg') || 'value';
    const extra = parseExtra(el);
    const isNumber = (el.type === 'number' || el.type === 'range');
    const specStr = spec.module + '.' + spec.op;

    let timer = null;

    function readValue() {
      const raw = el.value;
      if (raw === '' || raw == null) return null;
      if (isNumber) {
        const n = parseFloat(raw);
        if (Number.isNaN(n)) return null;
        return n;
      }
      return raw;
    }

    function fire() {
      timer = null;
      if (el.__ipcSuppressEmit) return;
      const v = readValue();
      if (v === null) return;
      const args = buildArgs(extra, argName, v);
      ipcCall(specStr, spec.module, spec.op, args);
    }

    function flushPending() {
      if (timer) { clearTimeout(timer); timer = null; }
    }

    // input：debounce —— 用户连续打字 / 拖动只发最后一次
    el.addEventListener('input', function () {
      flushPending();
      timer = setTimeout(fire, DEBOUNCE_MS);
    });
    // change：失焦 / 离开输入框时立即发
    el.addEventListener('change', function () {
      flushPending();
      fire();
    });
    // Enter：立即发并失焦
    el.addEventListener('keydown', function (e) {
      if (e.key === 'Enter') {
        flushPending();
        fire();
        if (typeof el.blur === 'function') el.blur();
      }
    });
  }

  function bindSlider(el) {
    const spec = parseSpec(el.getAttribute('data-ipc-slider'));
    if (!spec) return;
    const argName = el.getAttribute('data-ipc-arg') || 'multiplier';
    const extra = parseExtra(el);
    const specStr = spec.module + '.' + spec.op;

    let lastFire = 0;
    let trailingTimer = null;

    function send() {
      trailingTimer = null;
      lastFire = Date.now();
      if (el.__ipcSuppressEmit) return;
      const raw = parseFloat(el.value);
      if (Number.isNaN(raw)) return;
      const args = buildArgs(extra, argName, raw);
      ipcCall(specStr, spec.module, spec.op, args);
    }

    el.addEventListener('input', function () {
      const now = Date.now();
      const dt = now - lastFire;
      if (dt >= THROTTLE_MS) {
        if (trailingTimer) { clearTimeout(trailingTimer); trailingTimer = null; }
        send();
      } else if (!trailingTimer) {
        // 末尾再补一次，确保停下时最终值被发送
        trailingTimer = setTimeout(send, THROTTLE_MS - dt);
      }
    });
    // change：mouseup / 键盘 step 完成时浏览器派发，立即同步一次最终值
    el.addEventListener('change', function () {
      if (trailingTimer) { clearTimeout(trailingTimer); trailingTimer = null; }
      send();
    });
  }

  function bindButton(el) {
    const spec = parseSpec(el.getAttribute('data-ipc-button'));
    if (!spec) return;
    const extra = parseExtra(el);
    const specStr = spec.module + '.' + spec.op;
    const confirmMsg = el.getAttribute('data-ipc-confirm');
    const inputSourceAttr = el.getAttribute('data-ipc-input-source');
    const inputArgAttr = el.getAttribute('data-ipc-input-arg') || 'value';

    // 解析为 { id, arg }[] —— 支持单一 / 多输入（逗号分隔）
    const inputBindings = [];
    if (inputSourceAttr) {
      const ids = inputSourceAttr.split(',').map(s => s.trim()).filter(Boolean);
      const args = inputArgAttr.split(',').map(s => s.trim()).filter(Boolean);
      for (let i = 0; i < ids.length; i++) {
        inputBindings.push({ id: ids[i], arg: args[i] || 'value' });
      }
    }

    el.addEventListener('click', function () {
      // 复合输入：从指定 input 读值注入 args（number / range → 浮点；text 等 → 原字符串）
      const injected = {};
      for (let i = 0; i < inputBindings.length; i++) {
        const b = inputBindings[i];
        const src = document.getElementById(b.id);
        if (!src) {
          toast(specStr + ' 输入控件丢失 [' + b.id + ']', 'error');
          return;
        }
        const raw = src.value;
        if (raw === '' || raw == null) {
          toast(specStr + ' 请先填写 ' + b.arg, 'warn');
          return;
        }
        const isNumberInput = (src.type === 'number' || src.type === 'range');
        if (isNumberInput) {
          const n = parseFloat(raw);
          if (Number.isNaN(n)) {
            toast(specStr + ' 输入不是有效数字 [' + b.arg + ']', 'warn');
            return;
          }
          injected[b.arg] = n;
        } else {
          injected[b.arg] = raw;
        }
      }

      // 二次确认（不可逆 / batch 类操作）
      if (confirmMsg) {
        let ok = false;
        try { ok = window.confirm(confirmMsg); } catch (_) { ok = false; }
        if (!ok) return;
      }

      const args = Object.assign({}, extra || {}, injected);
      ipcCall(specStr, spec.module, spec.op, args);
    });
  }

  // ---- 扫描 + 幂等 ----
  function scan(root) {
    root = root || document;
    const list = root.querySelectorAll(SELECTOR_ALL);
    for (let i = 0; i < list.length; i++) {
      const el = list[i];
      if (el[BIND_FLAG]) continue;
      el[BIND_FLAG] = true;

      if (el.hasAttribute('data-ipc-toggle')) bindToggle(el);
      if (el.hasAttribute('data-ipc-input'))  bindInput(el);
      if (el.hasAttribute('data-ipc-slider')) bindSlider(el);
      if (el.hasAttribute('data-ipc-button')) bindButton(el);
    }
  }

  // ---- 桥可用性同步：true → 解锁 / false → 禁用 ----
  function applyAvailability(available) {
    _bridgeAvailable = !!available;
    refreshDisabledMask();
  }

  // ---- 会话切换：根据 to 字符串重算控件 disabled 状态 ----
  function applySessionState(toState) {
    // 后端 payload 里 to 是 SessionState 枚举名（"Boot"/"Menu"/"Field"/"Combat"/"Minigame"）
    if (typeof toState === 'string' && toState) {
      _currentSession = toState;
    }
    refreshDisabledMask();
  }

  // ---- 计算并应用 disabled / .is-ipc-offline / .is-session-forbidden ----
  // 设计选择：disable 用得保守。
  //   - 桥不可用：只打 .is-ipc-offline 视觉类（淡灰），但不阻止点击 ——
  //     用户点击后 ipcCall 内会 toast"Bridge 不可用"，体验更明确。
  //   - 会话不允许：同上，仅打 .is-session-forbidden 视觉类，不 disable，
  //     由后端 SESSION_FORBIDDEN 错误码做最后门禁。
  // 之前用 disabled=true 直接锁死，结果 winhttp 注入晚 / SessionDetector 没及时推送时
  // 整个 UI 都点不动，体验极差。
  function refreshDisabledMask() {
    const offline = !_bridgeAvailable;
    const list = document.querySelectorAll(SELECTOR_ALL);
    for (let i = 0; i < list.length; i++) {
      const el = list[i];
      const sessionOk = isSessionAllowed(el);
      // 不再无差别 disable：浏览器原生 disabled 仅在确认场景下使用，
      // 让"未连接 / 不在合适会话"的视觉提示成为软性引导。
      if ('disabled' in el) {
        try { el.disabled = false; } catch (_) {}
      }
      el.classList.toggle('is-ipc-offline', offline);
      el.classList.toggle('is-session-forbidden', !offline && !sessionOk);
    }
  }

  // ---- 紧急停用：所有 toggle 视觉归零（后端已先归零）----
  function applyEmergencyZero() {
    const list = document.querySelectorAll('[data-ipc-toggle]');
    for (let i = 0; i < list.length; i++) {
      const el = list[i];
      if (el.type === 'checkbox' || el.type === 'radio') {
        el.checked = false;
      }
    }
  }

  // ---- 状态读回（task 13.5 第 1 段）------------------------------------
  // 让控件作者通过 data-ipc-state-key 显式声明"后端 get-state 返回中的字段路径"，
  // binder 启动时（以及收到 profile-changed 时）按模块批量拉一次 get-state 并填回。
  // 路径支持点号嵌套，根节点是 get-state 的整个 data 对象（{ config, live? } 等）。
  // 例如：
  //   <input type="checkbox" data-ipc-toggle="player.lock-hp" data-ipc-state-key="config.lockHp">
  //   <input type="number"   data-ipc-input="player.set-hp-max" data-ipc-arg="value" data-ipc-state-key="live.maxHp">
  //   <input type="range"    data-ipc-slider="combat.set-crit-rate" data-ipc-arg="value" data-ipc-state-key="config.critRate">
  function readPath(root, path) {
    if (!root || !path) return undefined;
    const parts = path.split('.');
    let cur = root;
    for (let i = 0; i < parts.length; i++) {
      if (cur == null) return undefined;
      cur = cur[parts[i]];
    }
    return cur;
  }

  // 把单个控件的值按 valueRaw 设置（避免触发 input/change 事件 → 防止"读回又写回"循环）。
  function applyValueToElement(el, valueRaw) {
    if (valueRaw === undefined) return;
    // 静默修改：set 标志位，bindToggle/bindInput/bindSlider 内的事件回调里若发现该
    // 标志位为 true 则不派发 IPC（见下方 _suppressEmit 的 ifs）。
    el.__ipcSuppressEmit = true;
    try {
      if (el.type === 'checkbox' || el.type === 'radio') {
        el.checked = !!valueRaw;
      } else if (el.type === 'number' || el.type === 'range') {
        const num = (typeof valueRaw === 'number') ? valueRaw
                  : (valueRaw == null) ? null
                  : Number(valueRaw);
        if (num !== null && !Number.isNaN(num)) {
          el.value = String(num);
          // 对 range 类型，同步显示对应的 .slider-value（与 Overlay.js 显示约定保持一致）
          if (el.type === 'range') {
            try { el.dispatchEvent(new Event('input', { bubbles: true })); } catch (_) {}
          }
        }
      } else {
        // text / search / 等：value 为 null 时清空
        el.value = (valueRaw == null) ? '' : String(valueRaw);
      }
    } finally {
      // 异步重置标志位，让本次同步赋值产生的事件队列消化完毕再放开
      setTimeout(function () { el.__ipcSuppressEmit = false; }, 0);
    }
  }

  // 收集页面上所有需要 read-back 的控件，按模块归组：
  //   { 'player': [el1, el2, ...], 'combat': [...], ... }
  function collectStateConsumersByModule() {
    const list = document.querySelectorAll('[data-ipc-state-key]');
    const grouped = {};
    for (let i = 0; i < list.length; i++) {
      const el = list[i];
      const moduleId = resolveModuleId(el);
      if (!moduleId) continue;
      if (!grouped[moduleId]) grouped[moduleId] = [];
      grouped[moduleId].push(el);
    }
    return grouped;
  }

  // 主入口：拉取所有出现过的模块 get-state 并填回 UI。
  // - 桥不可用 / SaveData 未就绪导致 SESSION_FORBIDDEN 一律软失败（不弹 toast，仅 console.debug）
  // - 同一模块允许多个控件读不同字段，所以每个模块只拉一次 get-state 然后批量分发
  function requestStateReadback() {
    const ipc = window.cheatIpc;
    if (!ipc || !ipc.available) return;

    const grouped = collectStateConsumersByModule();
    const moduleIds = Object.keys(grouped);
    for (let i = 0; i < moduleIds.length; i++) {
      const mod = moduleIds[i];
      const consumers = grouped[mod];
      ipc.call(mod, 'get-state', {}).then(function (data) {
        if (!data || typeof data !== 'object') return;
        for (let k = 0; k < consumers.length; k++) {
          const el = consumers[k];
          const path = el.getAttribute('data-ipc-state-key');
          const v = readPath(data, path);
          if (v !== undefined) applyValueToElement(el, v);
        }
      }).catch(function (err) {
        // OP_NOT_FOUND（模块没实现 get-state）/ SESSION_FORBIDDEN 都按软失败处理
        const code = err && err.code;
        if (code === 'OP_NOT_FOUND' || code === 'SESSION_FORBIDDEN') {
          // 静默
        } else {
          console.debug('[panel-binder] get-state failed:', mod, err && err.message);
        }
      });
    }
  }

  // ---- 等待 ipc：Overlay.js 的 CheatIpc.create() 是异步的，
  //      用 100ms 轮询拿到 window.cheatIpc 即订阅事件 ----
  function waitIpc() {
    if (window.cheatIpc) {
      onIpcReady(window.cheatIpc);
      return;
    }
    setTimeout(waitIpc, 100);
  }

  function onIpcReady(ipc) {
    // 拿到后立刻按当前可用性同步一次
    applyAvailability(!!ipc.available);

    // 订阅桥状态翻转（design.md §9.4 内置 topic）
    try {
      ipc.on('__bridge-state__', function (e) {
        applyAvailability(!!(e && e.to));
      });
    } catch (err) {
      console.warn('[panel-binder] subscribe __bridge-state__ failed:', err);
    }

    // 订阅会话切换（task 13.2 第 4 段：SessionState 自动启停）
    // payload 形如 { from: "Field", to: "Combat" }，由 CheatEventStream.PushSessionChanged 推送
    try {
      ipc.on('session-changed', function (payload) {
        if (payload && typeof payload.to === 'string') {
          applySessionState(payload.to);
        }
      });
    } catch (err) {
      console.warn('[panel-binder] subscribe session-changed failed:', err);
    }

    // 启动兜底：CheatManager 仅在状态变更时推 session-changed，若桥就绪后
    // 1.5 秒仍未收到首帧（典型场景：玩家在 Boot 阶段就打开 overlay），把会话
    // 视为 'Boot' 处理。这样 hotkey / config / dev-tools 等 Boot 可用模块
    // 不至于被永久卡禁用；之后真正进入 Menu/Field 时收到的事件再覆盖即可。
    setTimeout(function () {
      if (_currentSession == null) {
        applySessionState('Boot');
      }
    }, 1500);

    // 订阅紧急停用（与 Overlay.js 内的 emergency 处理共存：双方都把 checkbox 归零，幂等）
    try {
      ipc.on('__emergency__', function () {
        applyEmergencyZero();
      });
    } catch (err) {
      console.warn('[panel-binder] subscribe __emergency__ failed:', err);
    }

    // 订阅 profile 切换事件（task 13.5 第 2 段）：profile 切换后 ConfigStore 已就位，
    // 直接复用 read-back 路径把每个模块的配置回填到 UI。
    try {
      ipc.on('profile-changed', function () {
        // ConfigStore 切换后 backend 内部已 ApplyActiveProfileToModules，立刻拉一次新值。
        requestStateReadback();
      });
    } catch (err) {
      console.warn('[panel-binder] subscribe profile-changed failed:', err);
    }

    // 桥可用时立刻拉一次 state 回填 UI（启动初次进入 / bridge 重连后）。
    if (ipc.available) requestStateReadback();
    // 桥从不可用→可用的翻转也触发一次。
    try {
      ipc.on('__bridge-state__', function (e) {
        if (e && e.to) requestStateReadback();
      });
    } catch (err) { /* 静默：与上面订阅 __bridge-state__ 互不相关 */ }
  }

  function init() {
    scan(document);
    waitIpc();
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }

  // 暴露给调试 / 后续动态插入控件时手动重新扫描
  window.PanelBinder = {
    scan: scan,
    applyAvailability: applyAvailability,
    applySessionState: applySessionState,
    refreshDisabledMask: refreshDisabledMask,
    requestStateReadback: requestStateReadback,
    moduleAvailableIn: MODULE_AVAILABLE_IN,
  };
})();
