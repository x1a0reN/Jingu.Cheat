using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace JinguCheat.Overlay.Cheat.Hotkey
{
    /// <summary>
    /// 功能 ID → 按键映射 + 派发器。详见 design.md §13(HotkeyProfile 与 QuickBar)与 R22.x。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 不变量:
    /// </para>
    /// <list type="bullet">
    /// <item><description><see cref="RegisterAction"/> / <see cref="Register"/> 是幂等的——同 actionId
    ///     重复注册视为 <b>更新</b> 而非抛异常,与 design.md §13.1 的"动态可重绑"约束一致。</description></item>
    /// <item><description><see cref="GetAction"/> 不命中时返回 null;调用方按 R22.7 的"未配置即用默认"
    ///     回落语义自行处理。</description></item>
    /// <item><description><see cref="TryDispatch"/> 入口先做前台窗口检查(R22.8):游戏窗口失焦时直接返
    ///     回 false,不调用任何 handler。这复用 jingu-cheat-overlay R8.3 的对齐行为。</description></item>
    /// <item><description>修饰键比较是 <b>顺序无关</b> 的:<c>"Ctrl|Shift"</c> 与 <c>"Shift|Ctrl"</c>
    ///     视作同一组合;空 / null / <c>"None"</c> 也归一为 <c>"None"</c>。</description></item>
    /// <item><description>主键比较 <b>大小写无关</b>(<see cref="StringComparer.OrdinalIgnoreCase"/>),
    ///     与 <see cref="Input.HotkeySystem.ParseKeyCode"/> 的解析行为一致。</description></item>
    /// </list>
    /// <para>
    /// <b>与 <c>HotkeySystem.Poll</c> 的集成路径(design.md §13.1):</b>
    /// 上层(<c>JinguCheatComponent.Update</c> 或 <c>HotkeySystem.Poll</c>)在拉到一个 KeyDown
    /// 事件后,先把该事件转成字符串形式的 <c>(key, modifiers)</c> 调一次 <see cref="TryDispatch"/>;
    /// 命中即视为"事件被吃掉",不再走 ToggleKey 的 base 路径——除非该路径就是 ToggleKey 本身。
    /// 当前任务 8.1 不直接修改 <c>HotkeySystem.cs</c>,集成钩子由 <c>JinguCheatComponent</c>
    /// 在 8.5(InputRouter 串联)阶段拉通,本类只确保 API 形态稳定且单测可独立验证。
    /// </para>
    /// </remarks>
    public sealed partial class HotkeyProfile
    {
        /// <summary>已注册动作:actionId → <see cref="HotkeyAction"/>。线程安全靠 <see cref="_sync"/>。</summary>
        private readonly Dictionary<string, HotkeyAction> _actions =
            new Dictionary<string, HotkeyAction>(StringComparer.Ordinal);

        private readonly object _sync = new object();

        /// <summary>
        /// 前台窗口探针。生产路径默认调 <see cref="DefaultIsGameForeground"/>(P/Invoke 比对 PID),
        /// 单元测试可注入桩函数避免 Win32 副作用。返回 true 表示当前游戏窗口在前台,可派发热键。
        /// </summary>
        private readonly Func<bool> _isGameForeground;

        /// <summary>构造一个使用默认前台窗口探针的 Profile。</summary>
        public HotkeyProfile() : this(null) { }

        /// <summary>
        /// 构造一个 Profile,允许注入自定义前台窗口探针(测试 / 解耦)。
        /// </summary>
        /// <param name="isGameForeground">
        /// 前台窗口探针。<c>null</c> 表示走默认 P/Invoke 实现。返回 false 时
        /// <see cref="TryDispatch"/> 直接返回 false,不会调用任何 handler。
        /// </param>
        public HotkeyProfile(Func<bool> isGameForeground)
        {
            _isGameForeground = isGameForeground ?? DefaultIsGameForeground;
        }

        /// <summary>当前已注册动作的只读快照。仅供测试 / 诊断。</summary>
        public IReadOnlyDictionary<string, HotkeyAction> Actions
        {
            get
            {
                lock (_sync) return new Dictionary<string, HotkeyAction>(_actions, StringComparer.Ordinal);
            }
        }

        /// <summary>
        /// 注册或更新一个热键动作。
        /// </summary>
        /// <param name="action">动作描述符,不能为 null;<see cref="HotkeyAction.Id"/> 不能为空。</param>
        /// <exception cref="ArgumentNullException"><paramref name="action"/> 或其 Id 为 null。</exception>
        /// <exception cref="ArgumentException"><see cref="HotkeyAction.Id"/> 为空字符串。</exception>
        public void RegisterAction(HotkeyAction action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            if (action.Id == null) throw new ArgumentNullException(nameof(action) + ".Id");
            if (action.Id.Length == 0) throw new ArgumentException("HotkeyAction.Id 不能为空。", nameof(action));

            lock (_sync) _actions[action.Id] = action;
        }

        /// <summary>
        /// <see cref="RegisterAction"/> 的别名,与 design.md §13.1 中 <c>Register(HotkeyAction)</c>
        /// 的命名对齐。
        /// </summary>
        public void Register(HotkeyAction action) => RegisterAction(action);

        /// <summary>
        /// 根据 actionId 查询动作,未注册时返回 null。
        /// </summary>
        public HotkeyAction GetAction(string actionId)
        {
            if (string.IsNullOrEmpty(actionId)) return null;
            lock (_sync)
            {
                _actions.TryGetValue(actionId, out var act);
                return act;
            }
        }

        /// <summary>
        /// 重新绑定动作的当前主键 + 修饰键。actionId 未注册时返回 false,不抛异常。
        /// </summary>
        /// <param name="actionId">动作 Id。</param>
        /// <param name="key">主键名(如 "F1");null/空被视为清空,后续 <see cref="TryDispatch"/> 不会命中。</param>
        /// <param name="modifiers">修饰键文本,与 <see cref="HotkeyAction.CurrentModifiers"/> 同格式。</param>
        /// <returns>是否成功重绑。actionId 未找到 → false。</returns>
        public bool Rebind(string actionId, string key, string modifiers)
        {
            if (string.IsNullOrEmpty(actionId)) return false;
            lock (_sync)
            {
                if (!_actions.TryGetValue(actionId, out var act) || act == null) return false;
                act.CurrentKey = key ?? string.Empty;
                act.CurrentModifiers = NormalizeModifiers(modifiers);
                return true;
            }
        }

        /// <summary>
        /// 按 (key, modifiers) 派发到匹配动作的 Handler。
        /// </summary>
        /// <param name="key">触发的主键名(大小写不敏感)。</param>
        /// <param name="modifiers">触发时的修饰键文本(顺序不敏感,空 → "None")。</param>
        /// <returns>
        /// true 表示命中并已调用 Handler(事件应被上游"吃掉");false 表示未命中、key 为空、
        /// 游戏窗口失焦或 Handler 抛异常。Handler 抛异常会被吞掉并视为命中(避免向上游冒泡导致
        /// 游戏帧崩溃),但仍返回 true——上游不应再让该事件穿透到游戏。
        /// </returns>
        /// <remarks>
        /// 性能:动作数量在百量级以下,直接遍历 + 字符串比较即可,不引入额外索引结构;
        /// 后续若有性能需要再加 <c>(NormalizedKey, NormalizedMods) → actionId</c> 反向索引。
        /// </remarks>
        public bool TryDispatch(string key, string modifiers)
        {
            if (string.IsNullOrEmpty(key)) return false;

            // R22.8 前台窗口检查:游戏窗口非前台 → 全部热键静默。
            try
            {
                if (!_isGameForeground()) return false;
            }
            catch
            {
                // 探针自身异常按"非前台"处理,保守拒绝派发。
                return false;
            }

            var normMods = NormalizeModifiers(modifiers);
            HotkeyAction hit = null;
            lock (_sync)
            {
                foreach (var kv in _actions)
                {
                    var act = kv.Value;
                    if (act == null) continue;
                    if (string.IsNullOrEmpty(act.CurrentKey)) continue;
                    if (!string.Equals(act.CurrentKey, key, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(act.CurrentModifiers, normMods, StringComparison.Ordinal)) continue;
                    hit = act;
                    break;
                }
            }

            if (hit == null) return false;

            try
            {
                hit.Handler?.Invoke();
            }
            catch
            {
                // Handler 抛异常视为"已命中、已消费",仍返回 true 以避免事件穿透到游戏。
                // 具体异常由上层日志器在调用栈外层捕获(JinguCheatComponent.Update 已 try/catch)。
            }
            return true;
        }

        // ---- 修饰键归一化 -------------------------------------------------

        /// <summary>
        /// 把任意输入的修饰键文本归一化为规范形式:
        /// <list type="bullet">
        /// <item><description>null / 空 / "none"(任意大小写) → <c>"None"</c></description></item>
        /// <item><description>有效组合按 <c>Ctrl &lt; Shift &lt; Alt</c> 排序后用 <c>|</c> 拼接</description></item>
        /// <item><description>未识别项被忽略,完全无识别项时回退 <c>"None"</c></description></item>
        /// </list>
        /// </summary>
        internal static string NormalizeModifiers(string modifiers)
        {
            if (string.IsNullOrEmpty(modifiers)) return "None";
            bool ctrl = false, shift = false, alt = false;
            var parts = modifiers.Split('|');
            for (int i = 0; i < parts.Length; i++)
            {
                var p = parts[i].Trim();
                if (p.Length == 0) continue;
                if (string.Equals(p, "Ctrl", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p, "Control", StringComparison.OrdinalIgnoreCase)) ctrl = true;
                else if (string.Equals(p, "Shift", StringComparison.OrdinalIgnoreCase)) shift = true;
                else if (string.Equals(p, "Alt", StringComparison.OrdinalIgnoreCase)) alt = true;
                // 其余(包括 "None")当成空,不影响结果
            }
            if (!ctrl && !shift && !alt) return "None";
            var sb = new System.Text.StringBuilder(16);
            if (ctrl) sb.Append("Ctrl");
            if (shift) { if (sb.Length > 0) sb.Append('|'); sb.Append("Shift"); }
            if (alt) { if (sb.Length > 0) sb.Append('|'); sb.Append("Alt"); }
            return sb.ToString();
        }

        // ---- 前台窗口探针(P/Invoke) -------------------------------------

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        /// <summary>
        /// 默认前台窗口探针:取 <see cref="GetForegroundWindow"/> 的 PID 与当前进程比对。
        /// 任何 P/Invoke 异常或前台窗口为 0 都视为"非前台",保守拒绝派发(R22.8)。
        /// </summary>
        private static bool DefaultIsGameForeground()
        {
            try
            {
                var hWnd = GetForegroundWindow();
                if (hWnd == IntPtr.Zero) return false;
                GetWindowThreadProcessId(hWnd, out uint pid);
                return pid == (uint)Process.GetCurrentProcess().Id;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 单条热键动作描述符。详见 design.md §13.1 <c>HotkeyAction</c>。
    /// </summary>
    /// <remarks>
    /// 设计注记:
    /// <list type="bullet">
    /// <item><description>当前 <c>DefaultKey</c> / <c>Modifiers</c> 用 <c>string</c> 表达,而不是直接绑定
    ///     <c>UnityEngine.KeyCode</c>。这是为了让 xUnit 测试在没有 UnityEngine.dll 的进程内仍可装配
    ///     <see cref="HotkeyProfile"/>;任务 8.1 接入真实派发时可再加 <c>KeyCode</c> 强类型字段而不破坏现有 API。</description></item>
    /// <item><description><see cref="Handler"/> 允许 null:占位阶段不强制绑定回调,任务 7.2 的
    ///     <c>EmergencyDisable</c> 在 <see cref="HotkeyProfile.RegisterAction"/> 时直接传入 <c>Trigger</c>
    ///     方法引用,这样 8.1 把派发逻辑接通后无需改注册侧。</description></item>
    /// </list>
    /// </remarks>
    public sealed class HotkeyAction
    {
        /// <summary>动作 Id,例如 <c>"global.emergencyDisable"</c>。</summary>
        public string Id { get; }

        /// <summary>面向 UI 的人类可读名称,允许为空。</summary>
        public string DisplayName { get; }

        /// <summary>默认主键名(<see cref="UnityEngine.KeyCode"/> 字符串形式,如 <c>"Home"</c>)。</summary>
        public string DefaultKey { get; }

        /// <summary>默认修饰键组合,与 <see cref="JinguCheat.Overlay.Cheat.Config.HotkeyActionConfig.Modifiers"/>
        /// 同格式:<c>None</c> / <c>Shift</c> / <c>Ctrl</c> / <c>Alt</c>,组合用 <c>|</c> 拼接。</summary>
        public string Modifiers { get; }

        /// <summary>
        /// 当前生效的主键名。<see cref="HotkeyProfile.Rebind"/> 会就地修改此字段;UI 录制 / 配置加载
        /// 路径都通过 <see cref="HotkeyProfile.Rebind"/> 走,而不是直接构造新 <see cref="HotkeyAction"/>,
        /// 这样 Handler 引用稳定,模块在 OnRegister 时存下来的回调也不会失效。
        /// 初值与 <see cref="DefaultKey"/> 相同。
        /// </summary>
        public string CurrentKey { get; internal set; }

        /// <summary>当前生效的修饰键组合,初值与 <see cref="Modifiers"/> 相同(已规范化)。</summary>
        public string CurrentModifiers { get; internal set; }

        /// <summary>命中时执行的回调,允许 null。</summary>
        public Action Handler { get; }

        /// <summary>构造一个动作描述符。</summary>
        /// <param name="id">动作 Id,不能为空。</param>
        /// <param name="displayName">人类可读名称,允许 null,内部归一化为空串。</param>
        /// <param name="defaultKey">默认主键名,允许 null,内部归一化为空串。</param>
        /// <param name="modifiers">默认修饰键,allow null,归一化为 <c>"None"</c>。</param>
        /// <param name="handler">命中回调,可空。</param>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> 为 null。</exception>
        /// <exception cref="ArgumentException"><paramref name="id"/> 为空字符串。</exception>
        public HotkeyAction(string id, string displayName, string defaultKey, string modifiers, Action handler)
        {
            if (id == null) throw new ArgumentNullException(nameof(id));
            if (id.Length == 0) throw new ArgumentException("HotkeyAction.Id 不能为空。", nameof(id));
            Id = id;
            DisplayName = displayName ?? string.Empty;
            DefaultKey = defaultKey ?? string.Empty;
            Modifiers = HotkeyProfile.NormalizeModifiers(modifiers);
            CurrentKey = DefaultKey;
            CurrentModifiers = Modifiers;
            Handler = handler;
        }
    }
}
