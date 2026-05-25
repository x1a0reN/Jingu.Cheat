/* ============================================================
 * JinguCheat Overlay — 浮动窗口 + HUD 逻辑
 *
 * 1. 拖动窗口（标题栏 mousedown）
 * 2. Tab 切换
 * 3. Slider 数值绑定
 * 4. show/hideOverlay 公开 API → 同步切 .app.is-visible（控制背景暗化 + HUD 显隐）
 * 5. HUD 主题切换：写 <html data-theme="..."> + localStorage 持久化
 * 6. 简易 FPS / Uptime 统计
 * ============================================================ */
(function () {
  'use strict';

  // ---------- DOM ----------
  const app = document.getElementById('app');
  const win = document.getElementById('window');
  const titlebar = document.getElementById('titlebar');
  const btnMinimize = document.getElementById('btn-minimize');
  const btnClose = document.getElementById('btn-close');
  const tabs = document.querySelectorAll('.tab');
  const panes = document.querySelectorAll('.tab-pane');
  const sliders = document.querySelectorAll('.slider[data-target]');
  const fpsEl = document.getElementById('stat-fps');
  const uptimeEl = document.getElementById('stat-uptime');
  const themeSwatches = document.querySelectorAll('.theme-swatch');

  // ---------- 主题 ----------
  const THEME_STORAGE_KEY = 'jingucheat.theme';
  const DEFAULT_THEME = 'violet';
  function applyTheme(name) {
    const safe = name || DEFAULT_THEME;
    document.documentElement.setAttribute('data-theme', safe);
    themeSwatches.forEach(s => s.classList.toggle('is-active', s.dataset.theme === safe));
    try { localStorage.setItem(THEME_STORAGE_KEY, safe); } catch (_) {}
  }
  themeSwatches.forEach(s => {
    s.addEventListener('click', () => applyTheme(s.dataset.theme));
  });
  // 启动时恢复
  let initialTheme = DEFAULT_THEME;
  try { initialTheme = localStorage.getItem(THEME_STORAGE_KEY) || DEFAULT_THEME; } catch (_) {}
  applyTheme(initialTheme);

  // ---------- 背景预设 ----------
  const BG_STORAGE_KEY = 'jingucheat.bg';
  const DEFAULT_BG = 'bg1';
  const bgSwatches = document.querySelectorAll('.bg-swatch');
  function applyBg(name) {
    const safe = name || DEFAULT_BG;
    win.setAttribute('data-bg', safe);
    bgSwatches.forEach(s => s.classList.toggle('is-active', s.dataset.bg === safe));
    try { localStorage.setItem(BG_STORAGE_KEY, safe); } catch (_) {}
  }
  bgSwatches.forEach(s => {
    s.addEventListener('click', () => applyBg(s.dataset.bg));
  });
  let initialBg = DEFAULT_BG;
  try { initialBg = localStorage.getItem(BG_STORAGE_KEY) || DEFAULT_BG; } catch (_) {}
  applyBg(initialBg);

  // ---------- 窗口位置 + 尺寸 ----------
  const WIN_RECT_KEY = 'jingucheat.winRect';
  const DEFAULT_W = 960;
  const DEFAULT_H = 680;
  const MIN_W = 560;
  const MIN_H = 420;

  function clampSize(w, h) {
    return {
      w: Math.max(MIN_W, Math.min(window.innerWidth,  Math.round(w))),
      h: Math.max(MIN_H, Math.min(window.innerHeight, Math.round(h)))
    };
  }
  function setWinSize(w, h) {
    const c = clampSize(w, h);
    win.style.setProperty('--win-w', c.w + 'px');
    win.style.setProperty('--win-h', c.h + 'px');
    winState.w = c.w;
    winState.h = c.h;
  }
  function setWinPos(x, y) {
    win.style.setProperty('--win-x', x + 'px');
    win.style.setProperty('--win-y', y + 'px');
    winState.x = x;
    winState.y = y;
  }
  function centerWindow() {
    const w = winState.w || DEFAULT_W;
    const h = winState.h || DEFAULT_H;
    const x = Math.max(0, Math.floor((window.innerWidth - w) / 2));
    const y = Math.max(0, Math.floor((window.innerHeight - h) / 2));
    setWinPos(x, y);
  }
  function persistRect() {
    try {
      localStorage.setItem(WIN_RECT_KEY, JSON.stringify(winState));
    } catch (_) {}
  }
  const winState = { x: 0, y: 0, w: DEFAULT_W, h: DEFAULT_H };

  // 启动时恢复尺寸/位置
  (function restoreRect() {
    let saved = null;
    try { saved = JSON.parse(localStorage.getItem(WIN_RECT_KEY) || 'null'); } catch (_) {}
    if (saved && typeof saved.w === 'number' && typeof saved.h === 'number') {
      setWinSize(saved.w, saved.h);
      if (typeof saved.x === 'number' && typeof saved.y === 'number') {
        // 防止存档窗口尺寸超过当前屏幕：先让位置不越界
        const x = Math.max(0, Math.min(saved.x, window.innerWidth  - 32));
        const y = Math.max(0, Math.min(saved.y, window.innerHeight - 32));
        setWinPos(x, y);
        winState._restored = true;
      }
    } else {
      setWinSize(DEFAULT_W, DEFAULT_H);
    }
  })();

  // ---------- 拖动 ----------
  let drag = null;
  function onTitlebarDown(e) {
    if (e.button !== 0) return;
    if (e.target && e.target.closest && e.target.closest('.titlebar-actions')) return;
    drag = {
      startX: e.clientX,
      startY: e.clientY,
      origX: winState.x,
      origY: winState.y
    };
    titlebar.style.cursor = 'grabbing';
    e.preventDefault();
  }
  function onMouseMove(e) {
    if (!drag) return;
    const dx = e.clientX - drag.startX;
    const dy = e.clientY - drag.startY;
    let nx = drag.origX + dx;
    let ny = drag.origY + dy;
    const minX = 32 - win.offsetWidth;
    const minY = 0;
    const maxX = window.innerWidth - 32;
    const maxY = window.innerHeight - 56;
    if (nx < minX) nx = minX;
    if (nx > maxX) nx = maxX;
    if (ny < minY) ny = minY;
    if (ny > maxY) ny = maxY;
    setWinPos(nx, ny);
  }
  function onMouseUp() {
    if (!drag) return;
    drag = null;
    titlebar.style.cursor = '';
    persistRect();
  }
  titlebar.addEventListener('mousedown', onTitlebarDown);
  window.addEventListener('mousemove', onMouseMove);
  window.addEventListener('mouseup', onMouseUp);

  // ---------- Resize（8 方向）----------
  const grips = document.querySelectorAll('.resize-grip[data-resize]');
  let resize = null;
  function onGripDown(e) {
    if (e.button !== 0) return;
    const dir = e.currentTarget.dataset.resize;
    resize = {
      dir,
      startX: e.clientX,
      startY: e.clientY,
      origX: winState.x,
      origY: winState.y,
      origW: winState.w,
      origH: winState.h
    };
    win.classList.add('is-resizing');
    e.preventDefault();
    e.stopPropagation();
  }
  function onResizeMove(e) {
    if (!resize) return;
    const dx = e.clientX - resize.startX;
    const dy = e.clientY - resize.startY;
    let nx = resize.origX, ny = resize.origY;
    let nw = resize.origW, nh = resize.origH;

    if (resize.dir.indexOf('e') !== -1) nw = resize.origW + dx;
    if (resize.dir.indexOf('s') !== -1) nh = resize.origH + dy;
    if (resize.dir.indexOf('w') !== -1) {
      nw = resize.origW - dx;
      // 触底 min-width 时位置也不能再左移
      const eff = Math.max(MIN_W, Math.min(window.innerWidth, nw));
      nx = resize.origX + (resize.origW - eff);
      nw = eff;
    }
    if (resize.dir.indexOf('n') !== -1) {
      nh = resize.origH - dy;
      const eff = Math.max(MIN_H, Math.min(window.innerHeight, nh));
      ny = resize.origY + (resize.origH - eff);
      nh = eff;
    }

    setWinSize(nw, nh);
    setWinPos(nx, ny);
  }
  function onResizeUp() {
    if (!resize) return;
    resize = null;
    win.classList.remove('is-resizing');
    persistRect();
    // 字体加载好后重新对齐 tab pill（宽度有可能变了）
    requestAnimationFrame(armPillToActive);
  }
  grips.forEach(g => g.addEventListener('mousedown', onGripDown));
  window.addEventListener('mousemove', onResizeMove);
  window.addEventListener('mouseup',   onResizeUp);

  window.addEventListener('resize', () => {
    if (winState.x > window.innerWidth - 32 || winState.y > window.innerHeight - 56) {
      centerWindow();
    }
  });

  // ---------- Tab + 滑动 pill ----------
  const tabsTrack = document.getElementById('tabs-track');
  const tabsPill  = document.getElementById('tabs-pill');
  const tabList   = Array.from(tabs);
  const paneList  = Array.from(panes);
  const winContent = document.getElementById('window-content');

  function movePillTo(targetTab) {
    if (!tabsTrack || !tabsPill || !targetTab) return;
    const trackRect  = tabsTrack.getBoundingClientRect();
    const targetRect = targetTab.getBoundingClientRect();
    const x = targetRect.left - trackRect.left;
    const w = targetRect.width;
    tabsPill.style.transform = 'translate3d(' + x + 'px, 0, 0)';
    tabsPill.style.width = w + 'px';
    tabsTrack.classList.add('is-armed');
  }

  function activeIndex() {
    return tabList.findIndex(t => t.classList.contains('active'));
  }

  function switchTab(name, opts) {
    opts = opts || {};
    let nextActive = null;
    let nextIdx = -1;
    tabList.forEach((t, i) => {
      const on = t.dataset.tab === name;
      t.classList.toggle('active', on);
      if (on) { nextActive = t; nextIdx = i; }
    });
    paneList.forEach((p, i) => {
      const on = p.dataset.pane === name;
      if (on) {
        p.classList.remove('active');
        // eslint-disable-next-line no-unused-expressions
        p.offsetHeight; // 重启 keyframe
        p.classList.add('active');
        // 内容区滑入方向：按 tab 索引
        if (typeof opts.from === 'number') {
          p.style.setProperty('--pane-from', (opts.from > nextIdx ? '12px' : '-12px'));
        } else {
          p.style.removeProperty('--pane-from');
        }
      } else {
        p.classList.remove('active');
      }
    });
    if (nextActive) movePillTo(nextActive);
  }
  tabList.forEach(tab => {
    tab.addEventListener('click', () => switchTab(tab.dataset.tab, { from: activeIndex() }));
    tab.addEventListener('keydown', e => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        switchTab(tab.dataset.tab, { from: activeIndex() });
      } else if (e.key === 'ArrowRight') {
        const i = activeIndex();
        if (i >= 0 && i < tabList.length - 1) switchTab(tabList[i + 1].dataset.tab, { from: i });
      } else if (e.key === 'ArrowLeft') {
        const i = activeIndex();
        if (i > 0) switchTab(tabList[i - 1].dataset.tab, { from: i });
      }
    });
  });

  // ---------- 内容区滑动手势（horizontal swipe 切 tab）----------
  // 只响应 left/right swipe；如果起手是垂直方向，让位给原生滚动
  let swipe = null;
  const SWIPE_THRESHOLD = 60; // 横向位移超过该值才触发切 tab
  const SWIPE_VERT_LIMIT = 24; // 垂直位移超过该值则放弃（认为是滚动）
  function onContentDown(e) {
    if (e.button !== 0) return;
    // 不抢任何控件的输入：只在背景空白区域起手才参与 swipe
    if (e.target.closest && e.target.closest('input, textarea, select, button, label, .slider, .toggle, .card-body')) return;
    swipe = { x0: e.clientX, y0: e.clientY, fromIdx: activeIndex(), fired: false };
  }
  function onContentMove(e) {
    if (!swipe) return;
    const dx = e.clientX - swipe.x0;
    const dy = e.clientY - swipe.y0;
    if (Math.abs(dy) > SWIPE_VERT_LIMIT && Math.abs(dy) > Math.abs(dx)) {
      swipe = null; // 是垂直滚动，放弃 swipe
      return;
    }
    if (!swipe.fired && Math.abs(dx) >= SWIPE_THRESHOLD) {
      const i = swipe.fromIdx;
      if (dx < 0 && i < tabList.length - 1) {
        switchTab(tabList[i + 1].dataset.tab, { from: i });
        swipe.fired = true;
      } else if (dx > 0 && i > 0) {
        switchTab(tabList[i - 1].dataset.tab, { from: i });
        swipe.fired = true;
      }
    }
  }
  function onContentUp() { swipe = null; }
  if (winContent) {
    winContent.addEventListener('mousedown', onContentDown);
    window.addEventListener('mousemove', onContentMove);
    window.addEventListener('mouseup', onContentUp);
  }

  // ---------- 初始定位 pill ----------
  function armPillToActive() {
    const active = document.querySelector('.tab.active');
    if (active) movePillTo(active);
  }
  if (document.fonts && document.fonts.ready) {
    document.fonts.ready.then(armPillToActive);
  }
  requestAnimationFrame(() => requestAnimationFrame(armPillToActive));
  window.addEventListener('resize', armPillToActive);

  // ---------- Button 涟漪 ----------
  document.addEventListener('click', e => {
    const btn = e.target.closest && e.target.closest('.btn');
    if (!btn) return;
    const r = btn.getBoundingClientRect();
    const ripple = document.createElement('span');
    ripple.className = 'btn-ripple';
    const size = Math.max(r.width, r.height);
    ripple.style.width = ripple.style.height = size + 'px';
    ripple.style.left = (e.clientX - r.left - size / 2) + 'px';
    ripple.style.top  = (e.clientY - r.top  - size / 2) + 'px';
    btn.appendChild(ripple);
    setTimeout(() => ripple.remove(), 650);
  });

  // ---------- Slider 增强：fill 渐变 + 刻度 + 数值绑定 ----------
  function enhanceSlider(slider) {
    if (!slider || slider.dataset.enhanced === '1') return;
    slider.dataset.enhanced = '1';

    // 包一层 .slider-wrap，加刻度
    const row = slider.closest('.slider-row');
    if (!row) return;
    const wrap = document.createElement('div');
    wrap.className = 'slider-wrap';
    slider.parentNode.insertBefore(wrap, slider);
    wrap.appendChild(slider);

    const tickCount = parseInt(slider.dataset.ticks || '5', 10);
    const ticksHost = document.createElement('div');
    ticksHost.className = 'slider-ticks';
    for (let i = 0; i < tickCount; i++) {
      const t = document.createElement('span');
      t.className = 'tick';
      ticksHost.appendChild(t);
    }
    wrap.appendChild(ticksHost);
    const tickEls = Array.from(ticksHost.children);

    // 数值显示绑定
    const target = slider.dataset.target;
    const display = target ? document.querySelector(`[data-bind="${target}"]`) : null;

    function refresh() {
      const min = parseFloat(slider.min || '0');
      const max = parseFloat(slider.max || '100');
      const v   = parseFloat(slider.value);
      const pct = max > min ? ((v - min) / (max - min)) * 100 : 0;
      row.style.setProperty('--slider-fill', pct + '%');

      tickEls.forEach((tick, i) => {
        const tickPct = (i / (tickCount - 1)) * 100;
        tick.classList.toggle('is-passed', tickPct <= pct + 0.5);
      });

      if (display) display.textContent = 'x' + v.toFixed(1);
    }

    slider.addEventListener('input', refresh);
    refresh();
  }
  document.querySelectorAll('.slider').forEach(enhanceSlider);

  // ---------- 标题栏按钮（同步关掉 HUD 和背景暗化）----------
  function setOverlayVisible(visible) {
    if (visible) {
      app.classList.add('is-visible');
      win.classList.add('is-visible');
    } else {
      app.classList.remove('is-visible');
      win.classList.remove('is-visible');
    }
  }
  btnMinimize.addEventListener('click', () => setOverlayVisible(false));
  btnClose.addEventListener('click',    () => setOverlayVisible(false));

  // ---------- 给宿主调用的全局 API ----------
  window.showOverlay = function () { setOverlayVisible(true);  };
  window.hideOverlay = function () { setOverlayVisible(false); };

  // ---------- 入场 ----------
  function init() {
    if (!winState._restored) centerWindow();
    win.classList.add('is-entering');
    requestAnimationFrame(() => {
      requestAnimationFrame(() => setOverlayVisible(true));
    });
    setTimeout(() => {
      win.classList.remove('is-entering');
      win.classList.add('is-settled');
    }, 360);
  }
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }

  // ---------- IPC 客户端启动 ----------
  // CheatIpc.create() 等 CefSharp.BindObjectAsync('cheatBridge') 完成后返回实例。
  // 失败（裸浏览器调试）也不阻塞 UI：实例进入降级模式，所有 call() 直接 reject
  // 'no-mmf:no-cef'，订阅器仍可正常注册，等 13.2 段 panel 适配时再消费。
  let ipc = null;
  if (window.CheatIpc && typeof window.CheatIpc.create === 'function') {
    window.CheatIpc.create().then(client => {
      ipc = client;
      window.cheatIpc = client;  // 让其他 panel JS 直接访问
      // eslint-disable-next-line no-console
      console.log('[CheatIpc] connected, available=' + client.available);

      // 紧急停用：所有开关一键归零（细化由 13.3 段做）
      client.on('__emergency__', () => {
        document.querySelectorAll('input[type="checkbox"]').forEach(cb => { cb.checked = false; });
      });

      // 桥可用性翻转：13.3 段会接收并显示红色 banner，本段先 console。
      client.on('__bridge-state__', (e) => {
        // eslint-disable-next-line no-console
        console.warn('[CheatIpc] bridge state changed:', e);
      });
    }).catch(err => {
      // eslint-disable-next-line no-console
      console.error('[CheatIpc] init failed:', err);
    });
  }

  // ---------- 简易统计 ----------
  let lastFrameTs = performance.now();
  let frames = 0;
  function frameTick(ts) {
    frames++;
    const elapsed = ts - lastFrameTs;
    if (elapsed >= 500) {
      const fpsAcc = Math.round((frames * 1000) / elapsed);
      frames = 0;
      lastFrameTs = ts;
      if (fpsEl) fpsEl.textContent = fpsAcc + ' fps';
    }
    requestAnimationFrame(frameTick);
  }
  requestAnimationFrame(frameTick);

  const startedAt = Date.now();
  function pad(n) { return n.toString().padStart(2, '0'); }
  setInterval(() => {
    if (!uptimeEl) return;
    const sec = Math.floor((Date.now() - startedAt) / 1000);
    const h = Math.floor(sec / 3600);
    const m = Math.floor((sec % 3600) / 60);
    const s = sec % 60;
    uptimeEl.textContent = `${pad(h)}:${pad(m)}:${pad(s)}`;
  }, 1000);
})();
