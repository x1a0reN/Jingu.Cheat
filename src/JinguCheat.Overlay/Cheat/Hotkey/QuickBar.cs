using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Hotkey
{
    // -------------------------------------------------------------------------
    // QuickBar.cs (任务 8.3)
    //
    // 战斗会话下的 12 槽快捷条。详见 design.md §13.3 与 R22.5 / R22.6:
    //   - 12 个物理键位 Alpha1..Alpha9 / Alpha0 / Minus / Equals 一一映射到
    //     虚拟动作 quickbar.slot1..quickbar.slot12,通过 HotkeyProfile 注册以
    //     便复用任务 8.2 的录制 / 重绑流程,以及任务 5.2 的配置持久化。
    //   - 每槽存一个 actionId 指向用户选择的真实功能(例如 player.toggleLockHp)。
    //     KeyUp 短按时,从 HotkeyProfile 反查该 actionId 的 Handler 并调用一次。
    //   - 持续按住超过 1 秒视为长按,推送 quickbar-edit 事件让 Web_UI 弹"修改 /
    //     清除"菜单,同时抑制随之而来的短按 KeyUp 派发,避免"长按完了再触发功能"
    //     的不直觉 UX。
    //   - QuickBar 仅在 SessionState.Combat 下激活;离开战斗一律清空按住状态。
    //
    // 设计取舍:
    //   - 物理键路由不靠 HotkeyProfile.TryDispatch:它只在 KeyDown 时触发一次,
    //     无法承载"按住 / 释放"的状态机。改由上层(InputRouter / HotkeySystem
    //     在 8.5 集成时拉通)显式调 OnKeyDown / OnKeyUp / Tick 三个口子;
    //     QuickBar 内部维护按下时间戳与"长按是否已触发"两个 per-slot 标志,
    //     完全可在没有 UnityEngine 的进程内单测。
    //   - 虚拟动作 quickbar.slotN 的 DefaultKey 设为对应物理键(Alpha1..Equals),
    //     Handler 设为 no-op 占位:本类不依赖 TryDispatch,但保留 HotkeyAction
    //     供 UI 把"哪个物理键 → 哪个槽"作为常规热键展示与录制。RegisterDefaultActions
    //     幂等,重复调用只会刷新映射。
    //   - GetKeyNameForSlot / GetSlotForKeyName 是 static 工具,便于上层 InputRouter
    //     做"键名 → 槽编号"的反查;两套方向都做了边界归一化(out-of-range → null/0)。
    // -------------------------------------------------------------------------

    /// <summary>
    /// 战斗快捷条 12 槽状态机。详见 design.md §13.3、tasks.md 8.3、R22.5 / R22.6。
    /// </summary>
    public sealed class QuickBar
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>最小槽位编号(含),与 <see cref="JinguCheat.Overlay.Cheat.Config.CheatConfig.QuickBarMinSlot"/> 保持一致。</summary>
        public const int MinSlot = 1;

        /// <summary>最大槽位编号(含),与 <see cref="JinguCheat.Overlay.Cheat.Config.CheatConfig.QuickBarMaxSlot"/> 保持一致。</summary>
        public const int MaxSlot = 12;

        /// <summary>槽位总数,= <see cref="MaxSlot"/> - <see cref="MinSlot"/> + 1 = 12。</summary>
        public const int SlotCount = MaxSlot - MinSlot + 1;

        /// <summary>长按触发 <c>quickbar-edit</c> 的阈值(毫秒)。R22.6 明确规定 1 秒。</summary>
        public const int LongPressThresholdMs = 1000;

        /// <summary>虚拟动作 Id 前缀。完整 Id = <see cref="VirtualActionPrefix"/> + 槽位编号。</summary>
        public const string VirtualActionPrefix = "quickbar.slot";

        // ---- 槽位 ↔ 键名 静态映射 ----------------------------------------

        /// <summary>
        /// <c>s_slotKeyNames[slot]</c> 给出该槽对应的 <see cref="UnityEngine.KeyCode"/> 字符串名:
        /// 1..9 → <c>Alpha1..Alpha9</c>;10 → <c>Alpha0</c>;11 → <c>Minus</c>;12 → <c>Equals</c>。
        /// 索引 0 永远为 null,用作"非法槽"哨兵。
        /// </summary>
        private static readonly string[] s_slotKeyNames = BuildSlotKeyNames();

        /// <summary>
        /// 反向查表:键名(大小写不敏感)→ 槽位编号。未命中返回 0。用 OrdinalIgnoreCase
        /// 与 <see cref="HotkeyProfile.TryDispatch"/> 的主键比较保持一致。
        /// </summary>
        private static readonly Dictionary<string, int> s_keyNameToSlot = BuildKeyNameToSlot();

        private static string[] BuildSlotKeyNames()
        {
            var arr = new string[MaxSlot + 1];
            for (int i = 1; i <= 9; i++) arr[i] = "Alpha" + i;
            arr[10] = "Alpha0";
            arr[11] = "Minus";
            arr[12] = "Equals";
            return arr;
        }

        private static Dictionary<string, int> BuildKeyNameToSlot()
        {
            var dict = new Dictionary<string, int>(MaxSlot, StringComparer.OrdinalIgnoreCase);
            for (int slot = MinSlot; slot <= MaxSlot; slot++)
            {
                dict[s_slotKeyNames[slot]] = slot;
            }
            return dict;
        }

        /// <summary>
        /// 取槽位对应的物理键名。<paramref name="slot"/> 越界时返回 null。
        /// </summary>
        public static string GetKeyNameForSlot(int slot)
        {
            if (slot < MinSlot || slot > MaxSlot) return null;
            return s_slotKeyNames[slot];
        }

        /// <summary>
        /// 反查物理键名对应的槽位编号(大小写不敏感);非快捷条键返回 0。
        /// </summary>
        public static int GetSlotForKeyName(string keyName)
        {
            if (string.IsNullOrEmpty(keyName)) return 0;
            return s_keyNameToSlot.TryGetValue(keyName, out var slot) ? slot : 0;
        }

        // ---- 实例字段 -----------------------------------------------------

        private readonly HotkeyProfile _profile;
        private readonly CheatEventStream _events;
        private readonly Func<SessionState> _stateProvider;

        /// <summary>每槽按下起始时间戳(毫秒),0 表示未按下。</summary>
        private readonly long[] _pressStartMs = new long[MaxSlot + 1];

        /// <summary>每槽是否处于"按住"状态。</summary>
        private readonly bool[] _isPressed = new bool[MaxSlot + 1];

        /// <summary>
        /// 每槽本次按住周期内是否已触发过长按。true 时 KeyUp 不再短按派发,避免
        /// "长按完了又调一次绑定动作"的双重触发。
        /// </summary>
        private readonly bool[] _longPressFired = new bool[MaxSlot + 1];

        /// <summary>每槽当前绑定的真实动作 Id(指向 <see cref="HotkeyProfile"/> 中的某条 <see cref="HotkeyAction"/>)。</summary>
        private readonly string[] _slotBindings = new string[MaxSlot + 1];

        private readonly object _sync = new object();

        // ---- 构造 ---------------------------------------------------------

        /// <summary>
        /// 构造 QuickBar。
        /// </summary>
        /// <param name="profile">必需:虚拟动作宿主与短按派发的反查源。</param>
        /// <param name="events">必需:长按事件出口。</param>
        /// <param name="stateProvider">
        /// 必需:返回当前 <see cref="SessionState"/> 的回调。仅当返回 <see cref="SessionState.Combat"/>
        /// 时 QuickBar 才接收输入;其它状态下 OnKeyDown / OnKeyUp / Tick 全部静默。
        /// </param>
        /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
        public QuickBar(HotkeyProfile profile, CheatEventStream events, Func<SessionState> stateProvider)
        {
            _profile = profile ?? throw new ArgumentNullException(nameof(profile));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _stateProvider = stateProvider ?? throw new ArgumentNullException(nameof(stateProvider));
        }

        // ---- 注册虚拟动作 -------------------------------------------------

        /// <summary>
        /// 把 12 个虚拟动作 <c>quickbar.slot1..quickbar.slot12</c> 注册到 <see cref="HotkeyProfile"/>。
        /// 默认键位为 <c>Alpha1..Alpha9 / Alpha0 / Minus / Equals</c>,无修饰键。
        /// </summary>
        /// <remarks>
        /// 注意:这些虚拟动作的 <see cref="HotkeyAction.Handler"/> 是 no-op。
        /// 真实的"短按派发 / 长按事件"由本类的 <see cref="OnKeyDown"/> / <see cref="OnKeyUp"/>
        /// / <see cref="Tick"/> 三个回调驱动,InputRouter 在 8.5 集成时显式接入。
        /// 注册它们的目的有两个:
        /// <list type="number">
        /// <item><description>让 UI 能在"热键设置"面板看到这 12 个槽,允许用户通过任务 8.2 的录制流程
        ///     把"哪个物理键触发哪个槽"重绑(例如把 Equals 改成 Backspace)。</description></item>
        /// <item><description>让 <see cref="JinguCheat.Overlay.Cheat.Config.ConfigSerializer"/> 能把
        ///     当前键位序列化进 <c>JinguCheat.Cheats.json</c> 的 <c>hotkeys.actions</c> 段,
        ///     与 <c>quickBar</c> 段(每槽绑的真实 actionId)分别落盘。</description></item>
        /// </list>
        /// 多次调用幂等:同 actionId 重复 <see cref="HotkeyProfile.RegisterAction"/> 是更新语义,
        /// 不会破坏已经被用户重绑过的 <see cref="HotkeyAction.CurrentKey"/>。
        /// </remarks>
        public void RegisterDefaultActions()
        {
            for (int slot = MinSlot; slot <= MaxSlot; slot++)
            {
                var actionId = VirtualActionId(slot);
                if (_profile.GetAction(actionId) != null)
                {
                    // 已注册过(可能来自配置加载),不覆写;保留用户的 CurrentKey 重绑。
                    continue;
                }
                var defaultKey = s_slotKeyNames[slot];
                _profile.RegisterAction(new HotkeyAction(
                    id: actionId,
                    displayName: "快捷条 槽 " + slot,
                    defaultKey: defaultKey,
                    modifiers: "None",
                    handler: null));
            }
        }

        /// <summary>给定槽位生成虚拟动作 Id,例:slot=3 → "quickbar.slot3"。</summary>
        public static string VirtualActionId(int slot) => VirtualActionPrefix + slot;

        // ---- 槽位绑定 -----------------------------------------------------

        /// <summary>
        /// 把一个真实动作绑定到指定槽。<paramref name="actionId"/> 为 null / 空 → 清除绑定。
        /// </summary>
        /// <param name="slot">槽位编号,必须 ∈ [<see cref="MinSlot"/>, <see cref="MaxSlot"/>]。</param>
        /// <param name="actionId">目标动作 Id,典型为 "player.toggleLockHp" 这样的功能 Id。</param>
        /// <returns>true 表示已写入(包括清除);false 表示槽位越界。</returns>
        public bool BindSlot(int slot, string actionId)
        {
            if (slot < MinSlot || slot > MaxSlot) return false;
            lock (_sync)
            {
                _slotBindings[slot] = string.IsNullOrEmpty(actionId) ? null : actionId;
            }
            return true;
        }

        /// <summary>查询槽位当前绑定的真实动作 Id。未绑定或越界返回 null。</summary>
        public string GetBinding(int slot)
        {
            if (slot < MinSlot || slot > MaxSlot) return null;
            lock (_sync) return _slotBindings[slot];
        }

        // ---- 输入事件回调 -------------------------------------------------

        /// <summary>
        /// 上层在检测到快捷条物理键 KeyDown 时调用。非战斗状态 / 槽位越界 / 已经按下时静默。
        /// </summary>
        /// <param name="slot">槽位编号。</param>
        /// <param name="nowMs">当前时间戳(毫秒),需与 <see cref="Tick"/> 同源。</param>
        /// <returns>true 表示本次事件被 QuickBar 接收;false 表示被忽略(可让上游继续走默认路径)。</returns>
        public bool OnKeyDown(int slot, long nowMs)
        {
            if (slot < MinSlot || slot > MaxSlot) return false;
            if (!IsCombat()) return false;
            lock (_sync)
            {
                // 已经按下 → 防御性忽略(上层不应连发两次 KeyDown,但 InputSystem
                // 在某些场景下会把按住事件转成多次 KeyDown,这里幂等处理)。
                if (_isPressed[slot]) return true;
                _isPressed[slot] = true;
                _pressStartMs[slot] = nowMs;
                _longPressFired[slot] = false;
            }
            return true;
        }

        /// <summary>
        /// 上层在检测到快捷条物理键 KeyUp 时调用。
        /// <list type="bullet">
        /// <item><description>本次按住周期已触发长按 → 仅清状态,不调用绑定动作。</description></item>
        /// <item><description>未触发长按 → 视作短按,反查 <see cref="HotkeyProfile"/> 中绑定的动作并调用其 Handler。</description></item>
        /// </list>
        /// </summary>
        /// <param name="slot">槽位编号。</param>
        /// <param name="nowMs">当前时间戳(毫秒)。</param>
        /// <returns>true 表示触发了短按派发(对应 Handler 已被调用);其他情况返回 false。</returns>
        public bool OnKeyUp(int slot, long nowMs)
        {
            if (slot < MinSlot || slot > MaxSlot) return false;

            // 即便此刻已不在 Combat,也要清状态(可能在按住期间切出 Combat)。
            string boundActionId;
            bool dispatchShortPress;
            lock (_sync)
            {
                if (!_isPressed[slot])
                {
                    // 没有对应 KeyDown,通常发生在战斗刚开始 / 切换状态时收到悬空 KeyUp。
                    return false;
                }
                bool longFired = _longPressFired[slot];
                boundActionId = _slotBindings[slot];
                ClearSlotStateUnsafe(slot);
                dispatchShortPress = !longFired && IsCombat();
            }

            if (!dispatchShortPress) return false;
            return TryDispatchBoundAction(boundActionId);
        }

        /// <summary>
        /// 由 <c>CheatManager.Tick</c>(或上层等价调度器)周期调用,扫描所有"按住中"的槽位,
        /// 检查是否到达长按阈值。命中即推 <c>quickbar-edit</c> 事件,并标记 <see cref="_longPressFired"/>
        /// 抑制随后的短按派发。
        /// </summary>
        /// <param name="nowMs">当前时间戳(毫秒)。</param>
        public void Tick(long nowMs)
        {
            if (!IsCombat())
            {
                // 离开战斗一律清空按住状态:避免战斗外悬空的 _isPressed 在下次进战斗时触发误判。
                ResetAll();
                return;
            }

            // 收集本帧需要推送的槽位,事件 push 移到 lock 外。
            List<int> toEmit = null;
            lock (_sync)
            {
                for (int slot = MinSlot; slot <= MaxSlot; slot++)
                {
                    if (!_isPressed[slot]) continue;
                    if (_longPressFired[slot]) continue;
                    if (nowMs - _pressStartMs[slot] < LongPressThresholdMs) continue;

                    _longPressFired[slot] = true;
                    if (toEmit == null) toEmit = new List<int>(2);
                    toEmit.Add(slot);
                }
            }

            if (toEmit == null) return;
            for (int i = 0; i < toEmit.Count; i++)
            {
                EmitQuickbarEdit(toEmit[i]);
            }
        }

        /// <summary>
        /// 强制清空所有按住状态。供上层在"会话切出 Combat"或"紧急关闭"时调用,
        /// 避免悬空的 _isPressed 把下一次按下逻辑搞乱。
        /// </summary>
        public void ResetAll()
        {
            lock (_sync)
            {
                for (int slot = MinSlot; slot <= MaxSlot; slot++)
                {
                    ClearSlotStateUnsafe(slot);
                }
            }
        }

        // ---- 测试 / 诊断辅助 ----------------------------------------------

        /// <summary>当前是否有任意槽处于按住状态。</summary>
        public bool IsAnyPressed
        {
            get
            {
                lock (_sync)
                {
                    for (int slot = MinSlot; slot <= MaxSlot; slot++)
                        if (_isPressed[slot]) return true;
                    return false;
                }
            }
        }

        /// <summary>查询指定槽是否处于按住状态。</summary>
        public bool IsSlotPressed(int slot)
        {
            if (slot < MinSlot || slot > MaxSlot) return false;
            lock (_sync) return _isPressed[slot];
        }

        /// <summary>查询指定槽本次按住是否已触发过长按。</summary>
        public bool HasLongPressFired(int slot)
        {
            if (slot < MinSlot || slot > MaxSlot) return false;
            lock (_sync) return _longPressFired[slot];
        }

        // ---- helpers ------------------------------------------------------

        private bool IsCombat()
        {
            try
            {
                return _stateProvider() == SessionState.Combat;
            }
            catch
            {
                // 上层 stateProvider 异常时保守认定"不在战斗",QuickBar 静默。
                return false;
            }
        }

        /// <summary>必须在持有 <c>_sync</c> 时调用。</summary>
        private void ClearSlotStateUnsafe(int slot)
        {
            _isPressed[slot] = false;
            _pressStartMs[slot] = 0;
            _longPressFired[slot] = false;
        }

        private bool TryDispatchBoundAction(string actionId)
        {
            if (string.IsNullOrEmpty(actionId)) return false;
            var act = _profile.GetAction(actionId);
            if (act == null) return false;
            try
            {
                act.Handler?.Invoke();
            }
            catch
            {
                // Handler 抛异常被吞掉,与 HotkeyProfile.TryDispatch 的 R22.x 保守语义一致:
                // 不让"用户按了一下快捷键"把游戏帧崩掉。具体异常由上层日志器在 Tick 外层捕获。
            }
            return true;
        }

        private void EmitQuickbarEdit(int slot)
        {
            try
            {
                var payload = new Dictionary<string, object>(1)
                {
                    { "slot", slot },
                };
                // -1 = 强制不节流。长按触发频率天然受限于人手按住时长,
                // 与默认节流表无关;若被节流命中会让 UI 错失"修改 / 清除"菜单。
                _events.Push(CheatEventStream.TopicQuickbarEdit, payload, minIntervalMs: -1);
            }
            catch
            {
                // 事件流软失败:推送失败不影响状态机正确性。
            }
        }
    }
}
