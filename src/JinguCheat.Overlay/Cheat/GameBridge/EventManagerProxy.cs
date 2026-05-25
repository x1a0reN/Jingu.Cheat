using System;
using System.Reflection;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// <c>EventManager.Send(EventEnum, params object[])</c> 的反射封装。
    /// 详见 design.md §6 Game_Bridge 与任务 3.4。
    /// </summary>
    /// <remarks>
    /// 使用场景：<c>NpcModule.revive</c> 在写完 <c>m_deaded=false</c> 后需要广播一个 NPC 状态变化事件
    /// 让 UI 与 SceneMgr 重新刷新。游戏在不同版本上的事件枚举名可能不一致（曾出现
    /// <c>NpcChange</c> / <c>NpcShowChange</c> / <c>NpcRefresh</c> 三种命名漂移），
    /// 直接硬编码会因 <see cref="Enum.Parse(Type, string, bool)"/> 报 <see cref="ArgumentException"/> 把模块整片打挂。
    ///
    /// 设计原则：
    /// <list type="bullet">
    /// <item><description><b>解析失败静默跳过</b>：<see cref="TrySend"/> 对 enum / 单例 / 类型解析任何一环失败
    ///     都返回 <c>false</c>，不抛异常；调用方按 fire-and-forget 处理。</description></item>
    /// <item><description><b>候选名重试</b>：<see cref="TrySendAny"/> 按顺序尝试一组候选枚举名，
    ///     第一个解析成功且分发成功的即返回，避免上层为每种漂移写 try/catch。</description></item>
    /// <item><description><b>params 反射语义</b>：游戏方法签名为
    ///     <c>Send(EventEnum kind, params object[] args)</c>，反射层等价于
    ///     <c>Send(EventEnum, object[])</c> —— 这里把用户参数原样包成一个 <see cref="object"/> 数组
    ///     作为单一参数传递给 <see cref="GameBridge.Invoke"/>，<b>不</b> 摊平到外层 <c>params</c>，
    ///     否则 <see cref="MethodInfo.Invoke"/> 会因实参个数不匹配抛 <see cref="TargetParameterCountException"/>。</description></item>
    /// <item><description><b>类型懒加载 + 一次性</b>：<c>EventManager</c> 类型按名延迟解析，
    ///     失败结果（_emType=null + _emTypeResolved=true）也会被缓存以永久短路 Boot 阶段的反射开销。</description></item>
    /// </list>
    /// 测试友好：通过 <see langword="internal"/> 构造重载注入 fake 类型名，让 xUnit 进程在没有
    /// <c>Assembly-CSharp.dll</c> 的情况下也能跑通整套读 / 单例 / 枚举 / Invoke 链路。
    /// </remarks>
    public sealed class EventManagerProxy
    {
        // ---- 默认游戏类型名（可在 internal 构造里覆盖供测试） -----------

        /// <summary><c>EventManager</c> 单例类型全名。</summary>
        public const string DefaultEventManagerTypeName = "EventManager";

        /// <summary><c>EventManager.Send</c> 第一个形参的 enum 类型全名。</summary>
        public const string DefaultEventEnumTypeName = "EventEnum";

        /// <summary><c>Send</c> 方法名。集中维护方便后续若游戏改名一次性替换。</summary>
        private const string SendMethodName = "Send";

        // ---- 依赖 -------------------------------------------------------
        private readonly GameBridge _b;
        private readonly Bootstrap.TaggedLogger _log;
        private readonly string _eventManagerTypeName;
        private readonly string _eventEnumTypeName;

        // 已解析的 EventManager 类型缓存：null + resolved=true 表示"已确认缺失"
        private Type _emType;
        private bool _emTypeResolved;
        private readonly object _typeSync = new object();

        // ---- 构造 -------------------------------------------------------

        /// <summary>
        /// 生产构造：使用游戏内默认类型名（<c>EventManager</c> / <c>EventEnum</c>）。
        /// </summary>
        public EventManagerProxy(GameBridge bridge, Bootstrap.TaggedLogger log = null)
            : this(bridge, DefaultEventManagerTypeName, DefaultEventEnumTypeName, log)
        {
        }

        /// <summary>
        /// 测试 / 主控装配用构造：注入自定义类型名。允许在没有 <c>Assembly-CSharp.dll</c>
        /// 的 xUnit 环境中把 fake 单例类型挂进来跑通整套链路。
        /// </summary>
        internal EventManagerProxy(
            GameBridge bridge,
            string eventManagerTypeName,
            string eventEnumTypeName,
            Bootstrap.TaggedLogger log = null)
        {
            _b = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _eventManagerTypeName = string.IsNullOrEmpty(eventManagerTypeName)
                ? DefaultEventManagerTypeName : eventManagerTypeName;
            _eventEnumTypeName = string.IsNullOrEmpty(eventEnumTypeName)
                ? DefaultEventEnumTypeName : eventEnumTypeName;
            _log = log;
        }

        // ============================================================
        // 对外 API
        // ============================================================

        /// <summary>
        /// 派发单个事件。返回 <see langword="true"/> 表示已经成功调度 <see cref="GameBridge.Invoke"/>；
        /// 任何一环（类型 / 单例 / enum 成员）解析失败都返回 <see langword="false"/> 并静默跳过。
        /// </summary>
        /// <param name="enumName"><c>EventEnum</c> 的成员名，例如 <c>"NpcChange"</c>。大小写不敏感。</param>
        /// <param name="args">透传给 <c>Send</c> 第二个 <c>object[]</c> 形参的可变参数。</param>
        /// <returns>是否已经把调用排队（fire-and-forget；不代表 Send 已执行）。</returns>
        public bool TrySend(string enumName, params object[] args)
        {
            if (string.IsNullOrEmpty(enumName)) return false;

            // 1) 单例就绪？—— 不抛异常，缺失视为"事件不可用"
            object instance = ResolveEventManagerInstance();
            if (instance == null) return false;

            // 2) Enum 成员名解析为装箱 enum 值
            object boxed = _b.EnumValue(_eventEnumTypeName, enumName);
            if (boxed == null) return false;

            // 3) 反射层 Send 签名等价于 (EventEnum, object[])，把用户 params 原样包成单个数组
            //    传给 Invoke 的第二个形参，避免 params 摊平到外层 Invoke。
            object[] argsArray = args ?? Array.Empty<object>();

            try
            {
                _b.Invoke(instance, SendMethodName, boxed, argsArray);
            }
            catch (Exception ex)
            {
                // GameBridge.Invoke 已自带 try/catch；这里再兜底一次仅为防御万一上游签名变更
                _log?.Exception("EventManagerProxy.TrySend " + enumName, ex);
                return false;
            }
            return true;
        }

        /// <summary>
        /// 候选名重试：按 <paramref name="candidates"/> 顺序尝试派发，第一个解析成功的即返回 <see langword="true"/>。
        /// 全部失败返回 <see langword="false"/>。
        /// </summary>
        /// <param name="candidates">
        /// 候选 <c>EventEnum</c> 成员名，例如
        /// <c>new[] { "NpcChange", "NpcShowChange", "NpcRefresh" }</c>。
        /// 用于兼容游戏不同版本下的命名漂移。
        /// </param>
        /// <param name="args">所有候选共享的 <c>Send</c> 透传参数。</param>
        public bool TrySendAny(string[] candidates, params object[] args)
        {
            if (candidates == null || candidates.Length == 0) return false;
            for (int i = 0; i < candidates.Length; i++)
            {
                // params 处可以直接把 object[] 透传给 TrySend 的 params object[] —— C# 编译器
                // 在已经是 object[] 的情况下不会再包一层。
                if (TrySend(candidates[i], args)) return true;
            }
            return false;
        }

        // ============================================================
        // 私有辅助
        // ============================================================

        /// <summary>解析 <c>EventManager</c> 单例。失败结果也会被缓存以永久短路。</summary>
        private object ResolveEventManagerInstance()
        {
            Type t = _emTypeResolved ? _emType : ResolveTypeOnce();
            return t == null ? null : _b.Singletons.GetInstance(t);
        }

        private Type ResolveTypeOnce()
        {
            lock (_typeSync)
            {
                if (_emTypeResolved) return _emType;
                _emType = _b.Cache.ResolveType(_eventManagerTypeName);
                _emTypeResolved = true;
                return _emType;
            }
        }
    }
}
