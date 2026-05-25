using System;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// 游戏 <c>UIManager.Instance</c> 的反射代理。详见 design.md §6 / §M17 / §M19。
    /// </summary>
    /// <remarks>
    /// 设计要点：
    /// <list type="bullet">
    /// <item><description><b>三大反射 API</b>：<see cref="Opened(string)"/> / <see cref="OpenUI(string, object[])"/> /
    ///     <see cref="GetWindow(string)"/> 各自负责对应的 <c>UIManager</c> 方法封装。
    ///     调用方传字符串窗口名（<c>"LianDanWindow"</c> / <c>"GmWindow"</c> 等），
    ///     由本类内部经 <see cref="GameBridge.EnumValue"/> 装箱为对应游戏 <c>WindowType</c> 枚举值。</description></item>
    /// <item><description><b>SessionDetector 复用</b>：<see cref="AnyMinigameWindowOpened"/> 是 R1.4
    ///     的核心判定，扫 7 种小游戏窗口短路返回；<see cref="IsLoginWindowOpened"/> 是 R1.1 的
    ///     Menu 状态信号。两个方法都保持 <see langword="virtual"/>，让单元测试可以子类化注入。</description></item>
    /// <item><description><b>类型按名延迟解析 + 永久短路</b>：与
    ///     <see cref="SaveManagerWrapper"/> 同款套路 —— 首次访问时通过
    ///     <see cref="ReflectionCache.ResolveType"/> 解析 <c>UIManager</c> 类型，
    ///     失败结果缓存，后续直接 O(1) 短路返回，避免 Boot 阶段反射风暴。</description></item>
    /// <item><description><b>失败全静默</b>：<c>UIManager</c> 缺失 / 单例未就绪 / 窗口枚举缺失 /
    ///     反射调用抛异常，全部降级为 <see langword="false"/> 或 <see langword="null"/>，
    ///     与 SessionDetector 在过渡期对 stub 的容忍约束保持一致。</description></item>
    /// </list>
    /// </remarks>
    public class UIManagerProxy
    {
        // ---- 默认游戏类型名 / 枚举名（可由 internal 构造覆盖供测试） ------

        /// <summary><c>UIManager</c> 单例类型全名。</summary>
        public const string DefaultUIManagerTypeName = "UIManager";

        /// <summary><c>WindowType</c> 枚举类型全名。</summary>
        public const string DefaultWindowTypeEnumName = "WindowType";

        // ---- 窗口名常量（沿用 design.md / requirements.md 写法）-----------

        /// <summary>R1.4 / R18 七种小游戏窗口的 <c>WindowType</c> 字面量。</summary>
        public static readonly string[] MinigameWindowNames = new[]
        {
            "LianDanWindow",
            "DaZaoWindow",
            "EatWindow",
            "XiuLianWindow",
            "ChessWindow",
            "FishWindow",
            "HuntWindow",
        };

        /// <summary>R1.1 主菜单 LoginWindow 字面量。</summary>
        public const string LoginWindowName = "LoginWindow";

        /// <summary>R20.1 GM 控制台 GmWindow 字面量。</summary>
        public const string GmWindowName = "GmWindow";

        // ---- 依赖 -----------------------------------------------------------
        private readonly GameBridge _bridge;
        private readonly Bootstrap.TaggedLogger _log;

        private readonly string _uiManagerTypeName;
        private readonly string _windowTypeEnumName;

        // 类型缓存：null + resolved=true 表示"已确认缺失"
        private Type _uiManagerType;
        private bool _uiManagerTypeResolved;
        private readonly object _typeSync = new object();

        // ---- 构造 -----------------------------------------------------------

        /// <summary>
        /// 测试 stub 构造：不持有 <see cref="GameBridge"/>，所有反射 API 均返回 false / null。
        /// </summary>
        /// <remarks>
        /// 保留这个无参构造主要用于 <c>SessionDetectorTests.TestableUIManagerProxy</c> 这类
        /// 子类化 + 重写 <see cref="AnyMinigameWindowOpened"/> / <see cref="IsLoginWindowOpened"/>
        /// 的测试场景。生产代码请使用 <see cref="UIManagerProxy(GameBridge, Bootstrap.TaggedLogger)"/>。
        /// </remarks>
        public UIManagerProxy() { }

        /// <summary>
        /// 生产构造：使用游戏内默认类型名（<c>UIManager</c> / <c>WindowType</c>）。
        /// </summary>
        public UIManagerProxy(GameBridge bridge, Bootstrap.TaggedLogger log = null)
            : this(bridge, DefaultUIManagerTypeName, DefaultWindowTypeEnumName, log)
        {
        }

        /// <summary>
        /// 测试 / 主控装配用构造：注入自定义类型名。允许在没有 <c>Assembly-CSharp.dll</c> 的
        /// xUnit 环境中把 fake 单例类型 + fake <c>WindowType</c> 枚举挂进来跑通整套链路。
        /// </summary>
        internal UIManagerProxy(
            GameBridge bridge,
            string uiManagerTypeName,
            string windowTypeEnumName,
            Bootstrap.TaggedLogger log = null)
        {
            _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _uiManagerTypeName = string.IsNullOrEmpty(uiManagerTypeName) ? DefaultUIManagerTypeName : uiManagerTypeName;
            _windowTypeEnumName = string.IsNullOrEmpty(windowTypeEnumName) ? DefaultWindowTypeEnumName : windowTypeEnumName;
            _log = log;
        }

        // ============================================================
        // 三大反射 API（全部 virtual，供测试 mock；缺失依赖一律静默）
        // ============================================================

        /// <summary>
        /// 调用 <c>UIManager.Instance.Opened(WindowType)</c> 判定指定窗口是否打开。
        /// </summary>
        /// <param name="windowName"><c>WindowType</c> 字面量名称，例如 <c>"LianDanWindow"</c>。</param>
        /// <returns>窗口已打开返回 true；其余情况（Bridge 未注入 / 类型缺失 / 枚举缺失 / 反射异常）一律 false。</returns>
        public virtual bool Opened(string windowName)
        {
            if (_bridge == null) return false;
            if (string.IsNullOrEmpty(windowName)) return false;
            var ui = ResolveUIManagerInstance();
            if (ui == null) return false;
            object boxed = _bridge.EnumValue(_windowTypeEnumName, windowName);
            if (boxed == null) return false;
            // UIManager.Opened 在 Tick / SessionDetector 主线程栈调用，走同步 Invoke 即可。
            return _bridge.InvokeSync<bool>(ui, "Opened", boxed);
        }

        /// <summary>
        /// 调用 <c>UIManager.Instance.OpenUI(WindowType, params object[])</c> 打开窗口。
        /// </summary>
        /// <param name="windowName"><c>WindowType</c> 字面量。</param>
        /// <param name="args">透传给游戏 OpenUI 的剩余参数（例如 <c>danFangId</c>）。允许为空。</param>
        /// <remarks>
        /// 走 <see cref="GameBridge.Invoke"/> 异步派发到主线程，并自动经过 <c>BusyThreshold</c> 队列保护。
        /// 注意：游戏内 <c>params object[]</c> 在 IL 层就是 <c>object[]</c> 单形参，
        /// 因此底层 reflection 调用必须把 <paramref name="args"/> 整体作为<b>一个</b>实参传入，
        /// 而不是平铺成 N 个独立形参 —— 否则 GetMethod 会按 (WindowType, T1, T2, ...) 匹配不到方法。
        /// </remarks>
        public virtual void OpenUI(string windowName, params object[] args)
        {
            if (_bridge == null) return;
            if (string.IsNullOrEmpty(windowName)) return;
            var ui = ResolveUIManagerInstance();
            if (ui == null) return;
            object boxed = _bridge.EnumValue(_windowTypeEnumName, windowName);
            if (boxed == null) return;

            // 把 args 作为 OpenUI 的第二个形参（对应 IL 签名里的 object[]）整体传入。
            // 调用方传 null 时退化为空 object[]，与"无参 OpenUI 调用"保持等价语义。
            object[] paramsPayload = args ?? Array.Empty<object>();
            _bridge.Invoke(ui, "OpenUI", boxed, paramsPayload);
        }

        /// <summary>
        /// 调用 <c>UIManager.Instance.GetWindow(WindowType)</c> 获取窗口实例。
        /// </summary>
        /// <param name="windowName"><c>WindowType</c> 字面量。</param>
        /// <returns>窗口实例（任意游戏侧 Window 类型）。窗口未打开 / 反射失败时返回 null。</returns>
        public virtual object GetWindow(string windowName)
        {
            if (_bridge == null) return null;
            if (string.IsNullOrEmpty(windowName)) return null;
            var ui = ResolveUIManagerInstance();
            if (ui == null) return null;
            object boxed = _bridge.EnumValue(_windowTypeEnumName, windowName);
            if (boxed == null) return null;
            return _bridge.InvokeSync<object>(ui, "GetWindow", boxed);
        }

        // ============================================================
        // SessionDetector 友好的高层判定（保持 virtual 让测试子类化覆盖）
        // ============================================================

        /// <summary>
        /// 任意一个小游戏窗口是否打开。短路扫描 <see cref="MinigameWindowNames"/>，
        /// 命中第一个 <see cref="Opened(string)"/> 返回 true 的就直接返回。
        /// </summary>
        public virtual bool AnyMinigameWindowOpened()
        {
            // 没有 Bridge：直接返回 false，避免对每个名字都跑一遍 Opened 的早返。
            if (_bridge == null) return false;
            for (int i = 0; i < MinigameWindowNames.Length; i++)
            {
                if (Opened(MinigameWindowNames[i])) return true;
            }
            return false;
        }

        /// <summary>
        /// <c>LoginWindow</c> 是否打开。等价于 <c>Opened("LoginWindow")</c>。
        /// </summary>
        public virtual bool IsLoginWindowOpened() => Opened(LoginWindowName);

        // ============================================================
        // 私有辅助
        // ============================================================

        /// <summary>
        /// 解析 <c>UIManager</c> 单例实例。类型缺失或单例未就绪时返回 null。
        /// </summary>
        private object ResolveUIManagerInstance()
        {
            var t = ResolveUIManagerType();
            if (t == null) return null;
            try { return _bridge.Singletons.GetInstance(t); }
            catch (Exception ex)
            {
                _log?.Exception("UIManagerProxy.ResolveInstance", ex);
                return null;
            }
        }

        private Type ResolveUIManagerType()
        {
            if (_uiManagerTypeResolved) return _uiManagerType;
            lock (_typeSync)
            {
                if (_uiManagerTypeResolved) return _uiManagerType;
                _uiManagerType = _bridge.Cache.ResolveType(_uiManagerTypeName);
                _uiManagerTypeResolved = true;
            }
            return _uiManagerType;
        }
    }
}
