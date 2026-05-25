using System;
using System.Diagnostics;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Hotkey
{
    // -------------------------------------------------------------------------
    // HotkeyProfile.Recording.cs (任务 8.2)
    //
    // 在 HotkeyProfile 之上叠加"录制下一个按键"的状态机,对应 design.md §13.1
    // 与 R22.2:
    //
    //   1) UI 进入"录制热键"模式 → 调 BeginRecording(actionId, nowMs, timeoutMs=5000)。
    //   2) 接下来 5 秒内每个 KeyDown 事件由上层(JinguCheatComponent / Web_UI 转发)
    //      调一次 FeedKeyDuringRecording(key, modifiers, nowMs)。
    //   3) 主键命中 ToggleKey(默认 Home) → 静默忽略,继续录制(避免把 Overlay 切换键
    //      占走)。
    //   4) 主键已被 *别的* actionId 绑定 → 推 "hotkey-conflict" 事件给 Web_UI,
    //      payload 至少含 existing / requested,UI 弹"是否替换";
    //      *本动作* 已绑到该按键 → 视作 no-op + Bound,直接清状态。
    //   5) 用户确认替换 → 调 ConfirmRebind(actionId, key, mods);
    //      用户取消 → 调 CancelRecording()。
    //   6) 超时(nowMs - startMs >= timeoutMs)→ 任意一次 Feed/Tick 都会自动清状态,
    //      返回 TimedOut,不 Rebind。
    //
    // 关键不变量:
    //   - 录制状态字段(_recordingActionId / _hasPending / ...)只在 _sync 锁内读写,
    //     与 Rebind / TryDispatch 共用同一把锁,保证 ConfirmRebind 在并发录制
    //     超时时仍能给出确定答案(超时优先)。
    //   - FeedKeyDuringRecording / ConfirmRebind / CancelRecording 都不假设 Events
    //     已注入;Events == null 时只是不推事件,流程仍然通畅(便于单元测试)。
    //   - FeedKeyDuringRecording 不做前台窗口检查——录制按键是 UI 行为而非游戏内
    //     行为,前台检查由 UI 侧把控。这与 TryDispatch 的 R22.8 路径刻意区分。
    // -------------------------------------------------------------------------

    /// <summary>
    /// <see cref="FeedKeyDuringRecording(string,string,long)"/> 的返回值,描述本次按键如何
    /// 影响录制状态。
    /// </summary>
    public enum HotkeyRecordingFeedResult
    {
        /// <summary>未在录制 / 空 key / 命中 ToggleKey;录制状态保持不变。</summary>
        Ignored = 0,

        /// <summary>录制已超时;状态已自动清空,不会触发 Rebind。</summary>
        TimedOut = 1,

        /// <summary>无冲突,已就地完成 Rebind。</summary>
        Bound = 2,

        /// <summary>
        /// 与已有动作冲突;已推送 <c>hotkey-conflict</c> 事件,等待 UI 调
        /// <see cref="HotkeyProfile.ConfirmRebind"/> 或 <see cref="HotkeyProfile.CancelRecording"/>。
        /// 此状态下后续的 <see cref="HotkeyProfile.FeedKeyDuringRecording"/> 仍会按超时窗口工作,
        /// 直到用户给出确认或取消,或超时。
        /// </summary>
        ConflictPending = 3,
    }

    public sealed partial class HotkeyProfile
    {
        // ---- 录制状态 -----------------------------------------------------

        private string _recordingActionId;       // null 表示未在录制
        private long _recordingStartMs;
        private int _recordingTimeoutMs;

        // pending 冲突暂存(等用户确认或取消)。
        private bool _hasPending;
        private string _pendingKey;
        private string _pendingMods;

        // 默认时钟,仅供 TickRecording 不带参数版本使用;主路径都是上层显式传 nowMs。
        private static readonly Stopwatch DefaultRecordingClock = Stopwatch.StartNew();

        // ---- 注入项 -------------------------------------------------------

        /// <summary>
        /// 事件流。由 <c>CheatManager.Initialize</c> 装配完毕后注入。null 时
        /// <see cref="FeedKeyDuringRecording"/> 仍然可用,只是不推 <c>hotkey-conflict</c>
        /// 事件——便于单元测试在不构造共享段的前提下验证状态机本身。
        /// </summary>
        public CheatEventStream Events { get; set; }

        /// <summary>
        /// Overlay 切换主键,默认 <c>"Home"</c>(与 <c>HotkeySystem.ToggleKey</c> 一致)。
        /// 录制阶段命中此键直接忽略,避免把 jingu-cheat-overlay 的 Toggle 路径占走。
        /// 大小写不敏感。
        /// </summary>
        public string ToggleKey { get; set; } = "Home";

        // ---- 公开属性 -----------------------------------------------------

        /// <summary>当前是否在录制(包含已进入 pending 等待确认的子状态)。</summary>
        public bool IsRecording
        {
            get { lock (_sync) return _recordingActionId != null; }
        }

        /// <summary>当前正在录制的动作 Id;非录制状态返回 null。</summary>
        public string RecordingActionId
        {
            get { lock (_sync) return _recordingActionId; }
        }

        /// <summary>是否处于"等待用户确认替换"的 pending 子状态。</summary>
        public bool HasPendingConflict
        {
            get { lock (_sync) return _hasPending; }
        }

        // ---- 录制 API -----------------------------------------------------

        /// <summary>
        /// 开始录制下一个按键。若已在录制中,旧会话被覆盖(更符合 UI"再次点击录制按钮"的直觉)。
        /// </summary>
        /// <param name="actionId">要重绑的动作 Id;必须已通过 <see cref="Register"/> 注册。</param>
        /// <param name="nowMs">当前时间戳(毫秒),由调用方按统一时钟(<see cref="Stopwatch"/>)提供。</param>
        /// <param name="timeoutMs">超时窗口(毫秒),默认 5000(R22.2)。&lt;= 0 时回退到 5000。</param>
        /// <returns>true 表示录制已开启;false 表示 actionId 未注册或为空。</returns>
        public bool BeginRecording(string actionId, long nowMs, int timeoutMs = 5000)
        {
            if (string.IsNullOrEmpty(actionId)) return false;
            if (timeoutMs <= 0) timeoutMs = 5000;

            lock (_sync)
            {
                if (!_actions.ContainsKey(actionId)) return false;
                _recordingActionId = actionId;
                _recordingStartMs = nowMs;
                _recordingTimeoutMs = timeoutMs;
                _hasPending = false;
                _pendingKey = null;
                _pendingMods = null;
                return true;
            }
        }

        /// <summary>
        /// 把一次按键事件喂给录制状态机。语义见 <see cref="HotkeyRecordingFeedResult"/>。
        /// </summary>
        /// <param name="key">主键名,与 <see cref="HotkeyAction.CurrentKey"/> 同格式。</param>
        /// <param name="modifiers">修饰键文本;null / 空 / "None" 等价。</param>
        /// <param name="nowMs">当前时间戳(毫秒)。</param>
        public HotkeyRecordingFeedResult FeedKeyDuringRecording(string key, string modifiers, long nowMs)
        {
            string emitConflictExisting = null;
            string emitConflictRequested = null;
            string emitConflictKey = null;
            string emitConflictMods = null;

            HotkeyRecordingFeedResult result;

            lock (_sync)
            {
                // 1) 未在录制 → 忽略。
                if (_recordingActionId == null) return HotkeyRecordingFeedResult.Ignored;

                // 2) 超时优先判定:任何一次 Feed 都顺便完成超时检查。
                if (nowMs - _recordingStartMs >= _recordingTimeoutMs)
                {
                    ClearRecordingStateUnsafe();
                    return HotkeyRecordingFeedResult.TimedOut;
                }

                // 3) 空 key / ToggleKey 直接忽略,不消耗这次按键。
                if (string.IsNullOrEmpty(key)) return HotkeyRecordingFeedResult.Ignored;
                if (string.Equals(key, ToggleKey, StringComparison.OrdinalIgnoreCase))
                    return HotkeyRecordingFeedResult.Ignored;

                string normMods = NormalizeModifiers(modifiers);
                string actionId = _recordingActionId;

                // 4) 在所有动作中查找冲突。同 actionId 即使绑到一样的按键也不算冲突
                //    (相当于"没改动")。冲突方按字典序的第一个匹配返回——动作数量级
                //    在百量级以下,遍历 + 早退即可。
                string existingId = null;
                foreach (var kv in _actions)
                {
                    var act = kv.Value;
                    if (act == null) continue;
                    if (string.Equals(act.Id, actionId, StringComparison.Ordinal)) continue;
                    if (string.IsNullOrEmpty(act.CurrentKey)) continue;
                    if (!string.Equals(act.CurrentKey, key, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(act.CurrentModifiers, normMods, StringComparison.Ordinal)) continue;
                    existingId = act.Id;
                    break;
                }

                if (existingId == null)
                {
                    // 5) 无冲突 → 立即 Rebind + 清录制态。
                    if (_actions.TryGetValue(actionId, out var hit) && hit != null)
                    {
                        hit.CurrentKey = key;
                        hit.CurrentModifiers = normMods;
                    }
                    ClearRecordingStateUnsafe();
                    return HotkeyRecordingFeedResult.Bound;
                }

                // 6) 有冲突 → 进入 pending,等待 ConfirmRebind / CancelRecording。
                _hasPending = true;
                _pendingKey = key;
                _pendingMods = normMods;

                emitConflictExisting = existingId;
                emitConflictRequested = actionId;
                emitConflictKey = key;
                emitConflictMods = normMods;
                result = HotkeyRecordingFeedResult.ConflictPending;
            }

            // 推事件放在 lock 外:CheatEventStream.Push 自身要 lock 内部 _lastSent,
            // 嵌套两把锁会徒增死锁面;事件流是软失败语义,失败也无碍状态正确性。
            TryPushConflictEvent(emitConflictExisting, emitConflictRequested,
                emitConflictKey, emitConflictMods);
            return result;
        }

        /// <summary>
        /// UI 在收到 <c>hotkey-conflict</c> 事件后,用户确认替换时调用。语义等价于
        /// <see cref="Rebind(string,string,string)"/>,但同时清空录制状态。
        /// </summary>
        /// <returns>true 表示已写入新映射;false 表示 actionId 未注册或参数为空。</returns>
        /// <remarks>
        /// 设计上 <see cref="ConfirmRebind"/> *不* 校验当前是否处于 pending 状态——
        /// UI 即便错过 pending 直接调本方法也应能用,这给 UI 端的事件丢失留出弹性。
        /// 若 actionId / key / mods 与当前 pending 一致,则自动顺带清状态;否则
        /// 仅清"恰巧匹配"的部分,避免误清不相关的录制会话。
        /// </remarks>
        public bool ConfirmRebind(string actionId, string key, string modifiers)
        {
            if (string.IsNullOrEmpty(actionId)) return false;
            string normMods = NormalizeModifiers(modifiers);

            lock (_sync)
            {
                if (!_actions.TryGetValue(actionId, out var act) || act == null) return false;
                act.CurrentKey = key ?? string.Empty;
                act.CurrentModifiers = normMods;

                // 若当前录制目标恰好是 actionId,则清状态;否则保留,避免越权。
                if (string.Equals(_recordingActionId, actionId, StringComparison.Ordinal))
                {
                    ClearRecordingStateUnsafe();
                }
                return true;
            }
        }

        /// <summary>
        /// 取消正在进行的录制(包括 pending 子状态),不执行任何 Rebind。
        /// 即便当前未在录制,调用本方法也是安全的 no-op。
        /// </summary>
        public void CancelRecording()
        {
            lock (_sync) ClearRecordingStateUnsafe();
        }

        /// <summary>
        /// 由上层(<c>JinguCheatComponent.Update</c> / <c>CheatManager.Tick</c>)周期调用,
        /// 检查录制是否已超时并清状态。返回 true 表示本次调用清掉了一个超时录制会话。
        /// </summary>
        /// <param name="nowMs">当前时间戳(毫秒)。</param>
        public bool TickRecording(long nowMs)
        {
            lock (_sync)
            {
                if (_recordingActionId == null) return false;
                if (nowMs - _recordingStartMs < _recordingTimeoutMs) return false;
                ClearRecordingStateUnsafe();
                return true;
            }
        }

        /// <summary>无参便捷重载,使用进程级 <see cref="Stopwatch"/> 时钟。</summary>
        public bool TickRecording() => TickRecording(DefaultRecordingClock.ElapsedMilliseconds);

        // ---- helpers ------------------------------------------------------

        /// <summary>必须在持有 <c>_sync</c> 时调用。</summary>
        private void ClearRecordingStateUnsafe()
        {
            _recordingActionId = null;
            _recordingStartMs = 0;
            _recordingTimeoutMs = 0;
            _hasPending = false;
            _pendingKey = null;
            _pendingMods = null;
        }

        private void TryPushConflictEvent(string existing, string requested, string key, string mods)
        {
            var events = Events;
            if (events == null) return;
            try
            {
                var payload = new System.Collections.Generic.Dictionary<string, object>(4)
                {
                    { "existing", existing ?? string.Empty },
                    { "requested", requested ?? string.Empty },
                    { "key", key ?? string.Empty },
                    { "modifiers", mods ?? "None" },
                };
                // 强制不节流(-1):冲突事件是用户主动操作触发,频率天然受限,
                // 与默认节流表无关;若被节流命中会让 UI 错失"是否替换"对话框。
                events.Push(CheatEventStream.TopicHotkeyConflict, payload, minIntervalMs: -1);
            }
            catch
            {
                // 事件流是软失败:推送失败不应影响状态机正确性。
            }
        }
    }
}
