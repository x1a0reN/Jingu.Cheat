/* ============================================================
 * profile-switcher.js — Profile 切换 / 导入 / 导出 / 重置 卡片
 *
 * 对应 spec §13.5。挂载到"关于" Tab 末尾，提供：
 *   - profile 下拉框（启动时拉 list-profiles）
 *   - 切换按钮 → config.switch-profile
 *   - 导入 / 导出 → config.import / config.export（路径暂硬编码到
 *     游戏目录下的 ./Profiles/<name>.json，等后期 13.x 加文件对话框）
 *   - 重置全部 → 原生 confirm 二次确认 → config.reset-all { confirm: true }
 *   - 监听 profile-changed → 刷新下拉框 + 弹 toast
 *
 * 设计要点：
 *   - 所有 IPC 调用做 try/catch，把后端错误统一翻成 toast，UI 不卡死。
 *   - cheatIpc 不可用时所有按钮置灰。
 *   - 直接复用 ui-feedback.js 暴露的 window.cheatToast。
 * ============================================================ */
(function () {
  'use strict';

  // 默认导入 / 导出文件名。后期接入文件选择对话框前的临时落点。
  const DEFAULT_IMPORT_PATH = 'JinguCheat.Imported.json';
  const DEFAULT_EXPORT_PATH = 'JinguCheat.Exported.json';

  function toast(text, level) {
    if (typeof window.cheatToast === 'function') {
      window.cheatToast(text, level || 'info');
    }
  }

  function buildCard(aboutPane) {
    const card = document.createElement('div');
    card.className = 'card profile-card';
    card.innerHTML = [
      '<div class="card-header">',
      '  <span class="card-title"><span class="card-title-dot"></span>配置档案</span>',
      '  <span class="card-subtitle">Profile</span>',
      '</div>',
      '<div class="card-body">',
      '  <div class="field">',
      '    <span class="field-label">当前档案',
      '      <span class="field-hint">切换会重新加载所有模块状态</span>',
      '    </span>',
      '    <select class="select profile-select" id="profile-select"></select>',
      '  </div>',
      '  <div class="field profile-actions" style="justify-content: flex-end; gap: 8px; flex-wrap: wrap;">',
      '    <button class="btn" type="button" id="profile-import">导入配置</button>',
      '    <button class="btn" type="button" id="profile-export">导出配置</button>',
      '    <button class="btn btn-danger" type="button" id="profile-reset">重置全部</button>',
      '  </div>',
      '</div>',
    ].join('\n');
    aboutPane.appendChild(card);
    return card;
  }

  function fillProfileOptions(selectEl, profiles, active) {
    selectEl.innerHTML = '';
    (profiles || []).forEach(name => {
      const opt = document.createElement('option');
      opt.value = name;
      opt.textContent = name;
      if (name === active) opt.selected = true;
      selectEl.appendChild(opt);
    });
  }

  function setActions(card, enabled) {
    card.querySelectorAll('button, select').forEach(el => { el.disabled = !enabled; });
  }

  async function loadProfiles(card, ipc) {
    const select = card.querySelector('#profile-select');
    if (!select) return;
    if (!ipc) {
      select.innerHTML = '<option>未连接</option>';
      setActions(card, false);
      return;
    }
    try {
      const data = await ipc.call('config', 'list-profiles', {});
      fillProfileOptions(select, data && data.profiles, data && data.active);
      setActions(card, true);
    } catch (e) {
      toast('加载 profile 列表失败：' + (e && e.message ? e.message : e), 'error');
    }
  }

  async function switchProfile(card, ipc, name) {
    try {
      await ipc.call('config', 'switch-profile', { name: name });
      toast('已切换到 profile: ' + name, 'info');
    } catch (e) {
      toast('切换失败：' + (e && e.message ? e.message : e), 'error');
      // 失败时把下拉框恢复到原 active
      loadProfiles(card, ipc);
    }
  }

  async function importProfile(ipc) {
    try {
      const ret = await ipc.call('config', 'import', { path: DEFAULT_IMPORT_PATH });
      const active = (ret && ret.active) || '';
      toast('已导入配置' + (active ? '，当前: ' + active : ''), 'info');
    } catch (e) {
      toast('导入失败：' + (e && e.message ? e.message : e), 'error');
    }
  }

  async function exportProfile(ipc) {
    try {
      const ret = await ipc.call('config', 'export', { path: DEFAULT_EXPORT_PATH });
      const path = (ret && ret.path) || DEFAULT_EXPORT_PATH;
      toast('已导出到 ' + path, 'info');
    } catch (e) {
      toast('导出失败：' + (e && e.message ? e.message : e), 'error');
    }
  }

  async function resetAll(ipc) {
    // 原生 confirm 做二次确认；后端要求 args.confirm === true 才执行。
    const ok = window.confirm('确认清空全部配置？所有模块将恢复默认值，无法撤销。');
    if (!ok) return;
    try {
      await ipc.call('config', 'reset-all', { confirm: true });
      toast('已重置全部配置', 'info');
    } catch (e) {
      toast('重置失败：' + (e && e.message ? e.message : e), 'error');
    }
  }

  function bindCard(card, ipc) {
    const select = card.querySelector('#profile-select');
    const btnImport = card.querySelector('#profile-import');
    const btnExport = card.querySelector('#profile-export');
    const btnReset = card.querySelector('#profile-reset');

    if (select) {
      select.addEventListener('change', () => {
        if (!ipc) return;
        const name = select.value;
        if (!name) return;
        switchProfile(card, ipc, name);
      });
    }
    if (btnImport) btnImport.addEventListener('click', () => ipc && importProfile(ipc));
    if (btnExport) btnExport.addEventListener('click', () => ipc && exportProfile(ipc));
    if (btnReset)  btnReset.addEventListener('click',  () => ipc && resetAll(ipc));
  }

  function bindEvents(card, ipc) {
    if (!ipc || typeof ipc.on !== 'function') return;
    ipc.on('profile-changed', payload => {
      // 后端切换成功后，刷新列表保证 active 一致；同时弹 toast 提示。
      const to = payload && payload.to;
      if (to) toast('Profile 已切换为: ' + to, 'info');
      loadProfiles(card, ipc);
    });
  }

  function bootstrap() {
    const aboutPane = document.querySelector('.tab-pane[data-pane="about"]');
    if (!aboutPane) return;
    const card = buildCard(aboutPane);

    // 等 cheatIpc 就绪：与 ui-feedback.js 同款轮询。
    let tries = 0;
    function tryBind() {
      const ipc = window.cheatIpc;
      if (ipc) {
        bindCard(card, ipc);
        bindEvents(card, ipc);
        loadProfiles(card, ipc);
        return;
      }
      tries++;
      if (tries < 50) setTimeout(tryBind, 100);
      else setActions(card, false);
    }
    tryBind();
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', bootstrap);
  } else {
    bootstrap();
  }
})();
