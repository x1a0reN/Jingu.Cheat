/* ============================================================
 * ui-feedback.js — Web UI 反馈层
 *
 * 职责（spec §13.3）：
 *   1) Toast 队列：右上角栈式排列，按 level 着色 / 自动消失，
 *      短期重复合并为 "x N"，悬停暂停消失计时。
 *   2) 顶部 Banner：浮动窗口标题栏下方一条横幅；
 *      持久显示直到收到下一帧 / 主动 dismiss；
 *      额外接管 __bridge-state__ / __emergency__ 内部事件。
 *   3) 批量进度条：底部细长条，含 displayName + 进度 + 取消；
 *      只显示一个活动 batch（按 id 区分）。
 *   4) 健康降级 indicator：模块 Tab 按钮加红点，悬停显示 missing。
 *
 * 设计要点：
 *   - 不依赖任何第三方库；DOM 操作纯 vanilla。
 *   - 所有事件订阅都等 cheatIpc 就绪后再绑；ipc 还没好时静等。
 *   - 颜色 / 间距全部走 tokens.css 的 design tokens。
 * ============================================================ */
(function () {
  'use strict';

  // ---------- 模块 → Tab 映射 ----------
  // 模块 Id 与 Tab data-tab 的关系。同 tab 下多个模块的健康状态做聚合，
  // 任一模块 rate < 0.8 时 tab 上点亮 indicator，悬停 tooltip 列出每个
  // 模块的 missing 符号清单。
  const MODULE_TO_TAB = {
    'player':       'role',
    'combat':       'combat',
    'combat-buff':  'combat',
    'inventory':    'items',
    'equipment':    'items',
    'wuxue':        'items',
    'recipe':       'items',
    'time':         'game',
    'map':          'game',
    'shop':         'game',
    'economy':      'game',
    'faction':      'game',
    'npc':          'game',
    'hunting':      'game',
    'task':         'game',
    'minigame':     'game',
    'save-manager': 'game',
  };

  // ---------- Toast 队列 ----------
  // 设计：DOM 节点放在 <body> 末尾，避免被 .window 的 overflow:hidden 吞掉。
  // 每条 Toast 是一个独立 <div>，活动队列上限 5；超出丢最旧。
  // 同文本 + 同级别在 1.5s 内出现视为重复，合并并把计数体现为 "x N"。

  const TOAST_LIFETIME = { info: 3000, warning: 5000, error: 8000 };
  const TOAST_MERGE_WINDOW_MS = 1500;
  const TOAST_MAX_ACTIVE = 5;

  let toastHost = null;
  /** 活动的 Toast 节点列表（最新放最末）。 */
  const toastEntries = [];

  function ensureToastHost() {
    if (toastHost) return toastHost;
    toastHost = document.createElement('div');
    toastHost.id = 'toast-host';
    toastHost.className = 'toast-host';
    document.body.appendChild(toastHost);
    return toastHost;
  }

  function pruneOldestToast() {
    while (toastEntries.length > TOAST_MAX_ACTIVE) {
      const e = toastEntries.shift();
      if (e) removeToast(e, /*immediate*/ true);
    }
  }

  function showToast(text, level) {
    if (!text) return;
    level = (level || 'info').toLowerCase();
    if (!TOAST_LIFETIME[level]) level = 'info';

    const host = ensureToastHost();
    const now = performance.now();

    // 合并最近一条同文同级的 toast
    const last = toastEntries[toastEntries.length - 1];
    if (last && last.text === text && last.level === level &&
        (now - last.createdAt) <= TOAST_MERGE_WINDOW_MS) {
      last.count += 1;
      last.createdAt = now;
      const span = last.el.querySelector('.toast-count');
      if (span) {
        span.textContent = ' x' + last.count;
        span.style.display = '';
      }
      // 续命：重置消失计时
      armToastTimer(last);
      return;
    }

    const el = document.createElement('div');
    el.className = 'toast toast--' + level;
    const textEl = document.createElement('span');
    textEl.className = 'toast-text';
    textEl.textContent = text;
    const countEl = document.createElement('span');
    countEl.className = 'toast-count';
    countEl.style.display = 'none';
    el.appendChild(textEl);
    el.appendChild(countEl);
    host.appendChild(el);

    const entry = {
      el, text, level,
      count: 1,
      createdAt: now,
      timerId: null,
      remaining: TOAST_LIFETIME[level],
      pausedAt: 0,
    };
    toastEntries.push(entry);
    pruneOldestToast();

    // hover 暂停 / 离开续计时
    el.addEventListener('mouseenter', () => pauseToast(entry));
    el.addEventListener('mouseleave', () => resumeToast(entry));

    // 入场动画：下一帧加 .is-shown
    requestAnimationFrame(() => el.classList.add('is-shown'));
    armToastTimer(entry);
  }

  function armToastTimer(entry) {
    if (entry.timerId) { clearTimeout(entry.timerId); entry.timerId = null; }
    entry.remaining = TOAST_LIFETIME[entry.level];
    entry.pausedAt = 0;
    entry.startedAt = performance.now();
    entry.timerId = setTimeout(() => removeToast(entry), entry.remaining);
  }

  function pauseToast(entry) {
    if (!entry.timerId) return;
    clearTimeout(entry.timerId);
    entry.timerId = null;
    const elapsed = performance.now() - entry.startedAt;
    entry.remaining = Math.max(200, entry.remaining - elapsed);
    entry.pausedAt = performance.now();
  }

  function resumeToast(entry) {
    if (entry.timerId) return;
    entry.startedAt = performance.now();
    entry.timerId = setTimeout(() => removeToast(entry), entry.remaining);
  }

  function removeToast(entry, immediate) {
    if (entry.timerId) { clearTimeout(entry.timerId); entry.timerId = null; }
    const idx = toastEntries.indexOf(entry);
    if (idx >= 0) toastEntries.splice(idx, 1);
    if (!entry.el || !entry.el.parentNode) return;
    if (immediate) {
      entry.el.parentNode.removeChild(entry.el);
      return;
    }
    entry.el.classList.remove('is-shown');
    entry.el.classList.add('is-leaving');
    setTimeout(() => {
      if (entry.el && entry.el.parentNode) entry.el.parentNode.removeChild(entry.el);
    }, 220);
  }

  // 暴露给 profile-switcher 用
  window.cheatToast = showToast;

  // ---------- 顶部 Banner ----------
  // 浮在 .window-tabs 之上的横幅。由 banner / __bridge-state__ /
  // __emergency__ 三个事件源驱动，按"占用优先级"协调：
  //   emergency > bridge-down > banner > bridge-up(短暂)
  // emergency 一旦激活、必须用户点"我知道"才消失。

  let bannerEl = null;
  let bannerTextEl = null;
  let bannerCloseBtn = null;
  let bannerAutoTimer = null;
  /** 当前是否被 emergency 占用；true 时其他 banner 暂不覆盖。 */
  let bannerEmergencyActive = false;
  /** 当前是否被 bridge-disconnect 占用（红色"断开重连"）。 */
  let bannerBridgeDown = false;

  function ensureBannerEl() {
    if (bannerEl) return bannerEl;
    bannerEl = document.getElementById('banner');
    if (!bannerEl) return null;
    bannerTextEl = bannerEl.querySelector('.banner-text');
    bannerCloseBtn = bannerEl.querySelector('.banner-close');
    if (bannerCloseBtn) {
      bannerCloseBtn.addEventListener('click', () => {
        bannerEmergencyActive = false;
        hideBanner();
      });
    }
    return bannerEl;
  }

  function showBanner(text, level, opts) {
    const el = ensureBannerEl();
    if (!el) return;
    opts = opts || {};
    if (bannerAutoTimer) { clearTimeout(bannerAutoTimer); bannerAutoTimer = null; }

    const safeLevel = (level || 'info').toLowerCase();
    el.classList.remove('banner--info', 'banner--warning', 'banner--error', 'banner--success');
    el.classList.add('banner--' + safeLevel);
    el.classList.toggle('banner--has-close', !!opts.dismissible);
    if (bannerTextEl) bannerTextEl.textContent = text || '';
    if (bannerCloseBtn) bannerCloseBtn.style.display = opts.dismissible ? '' : 'none';
    el.classList.remove('hidden');

    if (opts.autoHideMs && opts.autoHideMs > 0) {
      bannerAutoTimer = setTimeout(() => hideBanner(), opts.autoHideMs);
    }
  }

  function hideBanner() {
    if (bannerAutoTimer) { clearTimeout(bannerAutoTimer); bannerAutoTimer = null; }
    if (!bannerEl) return;
    bannerEl.classList.add('hidden');
  }

  function handleBannerEvent(payload) {
    if (!payload) return;
    // emergency / bridge-down 在场时，普通 banner 让位（业务事件不应覆盖紧急提示）。
    if (bannerEmergencyActive) return;
    if (bannerBridgeDown) return;
    showBanner(payload.text || '', payload.level || 'info', { dismissible: false });
  }

  function handleBridgeStateEvent(state) {
    if (!state) return;
    // 第一次拿到 state（from === null）只用来同步状态，不显示 banner。
    if (state.from === null) return;

    if (state.to === false) {
      // 断开：红色持久 banner
      bannerBridgeDown = true;
      if (!bannerEmergencyActive) {
        showBanner('已与后端断开连接，正在尝试重连...', 'error', { dismissible: false });
      }
    } else if (state.to === true) {
      // 恢复：仅当之前被标记断开时才显示恢复 banner，避免初次连接误报。
      if (bannerBridgeDown) {
        bannerBridgeDown = false;
        if (!bannerEmergencyActive) {
          showBanner('已恢复连接', 'success', { dismissible: false, autoHideMs: 2000 });
        }
      }
    }
  }

  function handleEmergencyEvent() {
    bannerEmergencyActive = true;
    showBanner('紧急关闭已激活，所有功能已禁用', 'error', { dismissible: true });
  }

  // ---------- 批量进度条 ----------
  // 浮动在窗口底部边缘的细长条。同时只展示一个活动 batch，按 id 区分；
  // 新 batch 抢占旧 batch 的位置。completed/cancelled 后 1s 自动隐藏。

  let progressEl = null;
  let progressNameEl = null;
  let progressFillEl = null;
  let progressTextEl = null;
  let progressCancelBtn = null;
  let activeBatchId = null;
  let progressHideTimer = null;

  function ensureProgressEl() {
    if (progressEl) return progressEl;
    progressEl = document.getElementById('batch-progress');
    if (!progressEl) return null;
    progressNameEl = progressEl.querySelector('.batch-name');
    progressFillEl = progressEl.querySelector('.batch-fill');
    progressTextEl = progressEl.querySelector('.batch-text');
    progressCancelBtn = progressEl.querySelector('.batch-cancel');
    if (progressCancelBtn) {
      progressCancelBtn.addEventListener('click', onCancelBatch);
    }
    return progressEl;
  }

  function onCancelBatch() {
    const ipc = window.cheatIpc;
    if (!ipc || typeof ipc.requestBatchCancel !== 'function') return;
    if (progressCancelBtn) progressCancelBtn.disabled = true;
    Promise.resolve(ipc.requestBatchCancel()).catch(() => {});
  }

  function handleBatchProgress(payload) {
    const el = ensureProgressEl();
    if (!el || !payload) return;

    const id = String(payload.id || '');
    const percent = Math.max(0, Math.min(100, Number(payload.percent) || 0));
    const current = Number(payload.current) || 0;
    const total = Number(payload.total) || 0;
    const displayName = payload.displayName || payload.name || ('批量操作 ' + id);

    // 新 batch 替换旧：清自动隐藏计时、复位取消按钮
    if (id !== activeBatchId) {
      activeBatchId = id;
      if (progressCancelBtn) progressCancelBtn.disabled = false;
    }
    if (progressHideTimer) { clearTimeout(progressHideTimer); progressHideTimer = null; }

    if (progressNameEl) progressNameEl.textContent = displayName;
    if (progressFillEl) progressFillEl.style.width = percent + '%';
    if (progressTextEl) {
      progressTextEl.textContent = total > 0 ? (current + ' / ' + total) : (percent + '%');
    }
    el.classList.remove('hidden');

    if (payload.cancelled) {
      el.classList.add('is-cancelled');
      if (progressTextEl) progressTextEl.textContent = '已取消';
      scheduleProgressHide(1000);
    } else if (payload.completed || percent >= 100) {
      el.classList.remove('is-cancelled');
      el.classList.add('is-done');
      scheduleProgressHide(1000);
    } else {
      el.classList.remove('is-done', 'is-cancelled');
    }
  }

  function scheduleProgressHide(delayMs) {
    if (progressHideTimer) clearTimeout(progressHideTimer);
    progressHideTimer = setTimeout(() => {
      if (progressEl) {
        progressEl.classList.add('hidden');
        progressEl.classList.remove('is-done', 'is-cancelled');
      }
      activeBatchId = null;
      progressHideTimer = null;
    }, delayMs);
  }

  // ---------- 健康降级 indicator ----------
  // 模块 Id 维度的状态表；每次 health-changed 更新对应 module 的 rate/missing。
  // 由聚合函数算出每个 tab 是否需要点亮红点 + 悬停文本。
  /** moduleId -> { rate, missing[] } */
  const healthState = {};

  function handleHealthChanged(payload) {
    if (!payload) return;
    const moduleId = payload.moduleId;
    if (!moduleId) return;
    const rate = (typeof payload.rate === 'number') ? payload.rate : 1.0;
    const missing = Array.isArray(payload.missing) ? payload.missing : [];
    healthState[moduleId] = { rate, missing };
    refreshTabIndicators();
  }

  function refreshTabIndicators() {
    // 聚合：tabName -> [{ moduleId, missing[] }, ...]
    const agg = {};
    Object.keys(healthState).forEach(mid => {
      const tab = MODULE_TO_TAB[mid];
      if (!tab) return;
      const s = healthState[mid];
      if (!s || s.rate >= 0.8) return; // 健康：忽略
      if (!agg[tab]) agg[tab] = [];
      agg[tab].push({ moduleId: mid, missing: s.missing || [] });
    });

    document.querySelectorAll('.tab[data-tab]').forEach(tab => {
      const tabName = tab.dataset.tab;
      const list = agg[tabName];
      let dot = tab.querySelector('.tab-health-dot');
      if (list && list.length > 0) {
        if (!dot) {
          dot = document.createElement('span');
          dot.className = 'tab-health-dot';
          tab.appendChild(dot);
        }
        // tooltip：每个模块一行 "moduleId: sym1, sym2, ..."
        const lines = list.map(it => {
          const head = it.moduleId;
          const tail = it.missing.length > 0
            ? ': ' + it.missing.slice(0, 6).join(', ') +
              (it.missing.length > 6 ? ` (+${it.missing.length - 6})` : '')
            : '';
          return head + tail;
        });
        dot.title = '反射符号缺失：\n' + lines.join('\n');
      } else if (dot) {
        dot.parentNode.removeChild(dot);
      }
    });
  }

  // ---------- 启动：等 cheatIpc 就绪后绑事件 ----------
  function bindIpcEvents(ipc) {
    if (!ipc || typeof ipc.on !== 'function') return;

    ipc.on('toast', payload => {
      if (!payload) return;
      showToast(payload.text || '', payload.level || 'info');
    });

    ipc.on('banner', handleBannerEvent);
    ipc.on('__bridge-state__', handleBridgeStateEvent);
    ipc.on('__emergency__', handleEmergencyEvent);
    ipc.on('batch-progress', handleBatchProgress);
    ipc.on('health-changed', handleHealthChanged);
  }

  function bootstrap() {
    ensureBannerEl();
    ensureProgressEl();
    ensureToastHost();

    if (window.cheatIpc) {
      bindIpcEvents(window.cheatIpc);
      return;
    }
    // cheatIpc 还没起好：每 100ms 查询一次，最多 50 次（5s）。
    let tries = 0;
    const timer = setInterval(() => {
      tries++;
      if (window.cheatIpc) {
        clearInterval(timer);
        bindIpcEvents(window.cheatIpc);
      } else if (tries >= 50) {
        clearInterval(timer);
      }
    }, 100);
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', bootstrap);
  } else {
    bootstrap();
  }
})();
