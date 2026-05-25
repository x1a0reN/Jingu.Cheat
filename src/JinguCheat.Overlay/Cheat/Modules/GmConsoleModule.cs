using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// GM 控制台模块 <c>gm-console</c>。详见 design.md §M19 / §5 与 requirements.md R20.1。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 设计要点：
    /// <list type="bullet">
    /// <item><description><b>AvailableIn = All ∪ Menu</b>：与 design.md §5 的 22-module 表完全对齐。
    ///   <see cref="SessionMask.All"/> 已包含 <see cref="SessionMask.Menu"/>，写 <c>All | Menu</c>
    ///   仅是字面表达，方便阅读对照。Boot 阶段排除：UIManager 单例此时尚未就绪，反射调用必然失败。</description></item>
    /// <item><description><b>唯一 op：<c>open-gm-window</c></b>。除此之外的 op 一律返回
    ///   <see cref="CheatIpcServer.ErrorOpNotFound"/>。</description></item>
    /// <item><description><b>WindowType 可用性预检</b>：调 <see cref="GameBridge.GameBridge.EnumValue"/>
    ///   解析 <c>WindowType.GmWindow</c>。返回 null 即视为窗口枚举在当前游戏版本不存在 →
    ///   返回 <see cref="CheatIpcServer.ErrorWindowNotFound"/>(<c>WINDOW_NOT_FOUND</c>)，
    ///   让 UI 弹 toast 提示"GmWindow 不可用"(R20.1)。
    ///   命中后由 <see cref="UIManagerProxy.OpenUI(string, object[])"/> 内部再次走 EnumValue
    ///   缓存，零开销。</description></item>
    /// <item><description><b>UIManagerProxy 注入</b>：默认在 <see cref="OnRegisterCore"/> 阶段基于
    ///   <see cref="CheatContext.Bridge"/> 自建一个 <see cref="UIManagerProxy"/>。测试与主控装配
    ///   可通过 <see cref="UIManagerProxyOverride"/> / <see cref="WindowTypeEnumNameOverride"/>
    ///   注入桩对象与 fake 枚举类型，避免依赖 <c>Assembly-CSharp.dll</c>。</description></item>
    /// <item><description><b>无内部状态</b>：模块自身不持任何可变快照，<see cref="CheatModuleBase.Snapshot"/> /
    ///   <see cref="CheatModuleBase.Restore"/> 走基类默认实现（返回 null / no-op）即可。</description></item>
    /// </list>
    /// </para>
    /// </remarks>
    public sealed class GmConsoleModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id，用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "gm-console";

        /// <summary>唯一 op：打开游戏自带 GM 窗口。</summary>
        public const string OpOpenGmWindow = "open-gm-window";

        /// <summary>游戏内 GM 控制台对应的 <c>WindowType</c> 枚举字面量。</summary>
        public const string GmWindowName = "GmWindow";

        /// <summary>默认 <c>WindowType</c> 枚举类型全名，与 <see cref="UIManagerProxy.DefaultWindowTypeEnumName"/> 保持一致。</summary>
        public const string DefaultWindowTypeEnumName = UIManagerProxy.DefaultWindowTypeEnumName;

        // ---- 注入钩子（internal 暴露给单元测试 / 主控装配）---------------------

        /// <summary>
        /// 直接注入 <see cref="UIManagerProxy"/>（覆盖默认在 <see cref="OnRegisterCore"/> 中基于
        /// <see cref="CheatContext.Bridge"/> 构造的实例）。仅供单元测试 / 主控装配使用。
        /// </summary>
        /// <remarks>
        /// 与 <see cref="ConfigStoreModule.ProfileManagerOverride"/> 同款套路：测试在 <c>OnRegister</c>
        /// 之前赋值，<see cref="OnRegisterCore"/> 见到非 null 时直接采用，不再自建。
        /// </remarks>
        internal UIManagerProxy UIManagerProxyOverride { get; set; }

        /// <summary>
        /// 覆盖 <c>WindowType</c> 枚举类型全名。仅供单元测试在没有 <c>Assembly-CSharp.dll</c> 的环境下，
        /// 把 <c>JinguCheat.Overlay.Tests.FakeWindowType</c> 之类的 fake 枚举挂进来。
        /// </summary>
        internal string WindowTypeEnumNameOverride { get; set; }

        // ---- 私有状态 -----------------------------------------------------

        /// <summary><see cref="OnRegisterCore"/> 阶段确定的 UIManager 反射代理。</summary>
        private UIManagerProxy _ui;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "GM 控制台";

        /// <summary>
        /// AvailableIn = <see cref="SessionMask.All"/> ∪ <see cref="SessionMask.Menu"/>。
        /// </summary>
        /// <remarks>
        /// 位运算上等价于 <see cref="SessionMask.All"/>，仍按 design.md §5 的字面表达写出来便于对照。
        /// 不含 <see cref="SessionMask.Boot"/>：UIManager 单例此时尚未就绪，OpenUI 必然失败。
        /// </remarks>
        public override SessionMask AvailableIn => SessionMask.All | SessionMask.Menu;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.None;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "UIManager",
            "WindowType",
        };

        // ---- 生命周期 -----------------------------------------------------

        /// <summary>
        /// 注入依赖之后建立 <see cref="UIManagerProxy"/>。优先取 <see cref="UIManagerProxyOverride"/>，
        /// 否则基于 <see cref="CheatContext.Bridge"/> 自建。
        /// </summary>
        protected override void OnRegisterCore()
        {
            _ui = UIManagerProxyOverride;
            if (_ui == null && Ctx?.Bridge != null)
            {
                _ui = new UIManagerProxy(Ctx.Bridge, log: null);
            }
        }

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");
            }

            switch (req.Op)
            {
                case OpOpenGmWindow:
                    return HandleOpenGmWindow();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- op: open-gm-window -------------------------------------------

        /// <summary>
        /// R20.1：调用 <c>UIManager.Instance.OpenUI(WindowType.GmWindow)</c>。
        /// WindowType.GmWindow 不存在时返回 <see cref="CheatIpcServer.ErrorWindowNotFound"/>。
        /// </summary>
        private CheatResponse HandleOpenGmWindow()
        {
            var bridge = Ctx?.Bridge;
            if (bridge == null)
            {
                // 这里不区分"模块未注册"和"Bridge 缺失"：实战中两者都意味着 IPC 链路根本不通，
                // 用户能看到的现象都是"打不开"，REFLECTION_MISSING 已经足够准确。
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing, "Bridge 未注入");
            }

            // 1) WindowType 枚举可用性预检（R20.1 IF 该 WindowType 在游戏中不存在或返回 null）。
            //    EnumValue 内部缓存（typeFullName, memberName）→ 装箱 enum，命中失败也写入 _enumMissing
            //    短路集，连续调用不会反复触发反射风暴。
            string enumTypeName = string.IsNullOrEmpty(WindowTypeEnumNameOverride)
                ? DefaultWindowTypeEnumName
                : WindowTypeEnumNameOverride;
            if (bridge.EnumValue(enumTypeName, GmWindowName) == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorWindowNotFound,
                    "WindowType." + GmWindowName + " 在当前游戏版本中不可用");
            }

            // 2) UIManagerProxy 必须已就位 —— 默认 OnRegisterCore 会建好；测试场景如果忘传
            //    Override 会在这里兜住，避免后续 NRE。
            if (_ui == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing, "UIManagerProxy 未就绪");
            }

            // 3) 触发 OpenUI（异步派发到主线程；UIManager 单例缺失 / OpenUI 反射失败也都被
            //    UIManagerProxy 内部静默吞掉，不会抛回到这里）。
            //    OpenUI 在内部会再次走 EnumValue 把 GmWindow 转成装箱 enum —— 上一步已经命中
            //    缓存，因此这次 0 开销。
            try
            {
                _ui.OpenUI(GmWindowName);
            }
            catch (Exception ex)
            {
                return CheatResponse.FromException(ex);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "window", GmWindowName },
            });
        }
    }
}
