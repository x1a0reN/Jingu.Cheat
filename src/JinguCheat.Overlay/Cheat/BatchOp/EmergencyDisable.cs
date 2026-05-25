using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.BatchOp
{
    /// <summary>
    /// 全模块紧急关闭(Shift+Home)。详见 design.md §14、tasks.md 7.2、requirements.md R24.7。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 触发流程(<see cref="Trigger"/>):
    /// </para>
    /// <list type="number">
    /// <item><description><b>逐模块 Revert</b>:按注册顺序对每个 <see cref="ICheatModule"/> 调一次
    ///     <see cref="ICheatModule.Revert"/>。<b>每个模块独立 try/catch</b>,任何一个抛异常仅写日志,
    ///     不影响后续模块继续回滚——这是 R24.7"紧急关闭"语义的硬约束:用户按下应急键时,
    ///     不能因单个模块状态损坏导致其他模块卡在"已修改"态。</description></item>
    /// <item><description><b>设置共享段标志</b>:把 <see cref="CheatSharedSegment.EmergencyFlag"/> 写为
    ///     <c>true</c>,UI 据此把所有功能开关 UI 置零(R24.7 + design.md §9.2)。</description></item>
    /// <item><description><b>推送横幅</b>:通过 <see cref="CheatEventStream.PushBanner"/> 输出
    ///     <c>"已紧急关闭全部模块"</c>(<see cref="BannerLevel.Warning"/>),
    ///     UI 在顶部固定显示直至用户主动关闭。</description></item>
    /// </list>
    /// <para>
    /// 设计预算(R24.7 + design.md §14):整个 <see cref="Trigger"/> 必须在 1 秒内完成。
    /// 因此本类不持有 <see cref="MainThreadDispatcher"/> 队列,也不做任何 IO 阻塞:
    /// <see cref="ICheatModule.Revert"/> 自身的实现负责"集合一次性赋值"等快路径,而本类
    /// 只做循环 + try/catch + 共享段一字节写,在 22 个 fake 模块上单元测试 &lt; 50ms。
    /// </para>
    /// <para>
    /// 与 <see cref="CheatManager.Dispose"/> 的关系:进程退出时由 <see cref="CheatManager.Dispose"/>
    /// 直接遍历模块调 <see cref="ICheatModule.Revert"/>,<b>不</b>经过本类——避免在已经走 Dispose
    /// 路径的语境下还推一条"紧急关闭"横幅造成 UI 误解。本类专门服务于"运行期由用户主动触发"的
    /// 场景(键盘 Shift+Home / IPC 直接发请求等)。
    /// </para>
    /// <para>
    /// 与 <see cref="HotkeyProfile"/> 的对接:任务 7.2 仅暴露 <see cref="ActionId"/> 与
    /// <see cref="DefaultKeyName"/> 两个常量;实际把"按下 Shift+Home → 调 <see cref="Trigger"/>"
    /// 串起来由任务 8.1 的 <c>HotkeyProfile.Register</c> 完成。这样既不强行依赖尚未实现的
    /// <see cref="HotkeyProfile"/> 公开 API,也保留单元测试可独立驱动 <see cref="Trigger"/>
    /// 的能力。
    /// </para>
    /// </remarks>
    public sealed class EmergencyDisable
    {
        /// <summary>
        /// 热键功能 ID,与 design.md §13.1 配置示例 <c>{ "id": "global.emergencyDisable", "key": "Shift+Home" }</c> 一致。
        /// 任务 8.1 的 <c>HotkeyProfile.Register</c> 在装配阶段读取此常量。
        /// </summary>
        public const string ActionId = "global.emergencyDisable";

        /// <summary>默认按键(Shift+Home)。文本格式与 ConfigStore 中 <c>HotkeyActionConfig.Key</c> 字段一致。</summary>
        public const string DefaultKeyName = "Shift+Home";

        /// <summary>横幅文案,UI 端可据此做关键字命中渲染。</summary>
        public const string TriggerBannerText = "已紧急关闭全部模块";

        /// <summary>解除横幅文案。</summary>
        public const string ResetBannerText = "紧急关闭已解除";

        // ---- 依赖 ---------------------------------------------------------

        private readonly Func<IEnumerable<ICheatModule>> _modulesProvider;
        private readonly CheatEventStream _events;
        private readonly CheatSharedSegment _segment;
        private readonly TaggedLogger _log;

        // ---- 构造 ---------------------------------------------------------

        /// <summary>
        /// 构造紧急关闭执行器。
        /// </summary>
        /// <param name="modulesProvider">
        /// 已注册模块快照的提供器。<b>每次 <see cref="Trigger"/> 都会重新调用</b>,
        /// 因此调用方可以传入 <c>() =&gt; _modules</c> 让 EmergencyDisable 看到最新的模块清单,
        /// 而不是构造时的快照。返回 null 视为空集合(no-op)。
        /// </param>
        /// <param name="events">
        /// 事件流。<see cref="Trigger"/> 通过它推送横幅,并(在 <see cref="CheatSharedSegment"/> 已注入
        /// <see cref="CheatEventStream"/> 的情况下)走 <see cref="CheatEventStream.SetEmergencyFlag"/>
        /// 同步共享段标志位。允许 null:此时仅在直接注入了 <paramref name="segment"/> 时写共享段。
        /// </param>
        /// <param name="segment">
        /// 可选共享段引用。仅当 <paramref name="events"/> 内部未持有共享段时本路径才生效;
        /// 即"二选一,任一可以让 <see cref="CheatSharedSegment.EmergencyFlag"/> 被正确写入"。
        /// 单元测试通常显式注入此参数以避免构造完整事件流。
        /// </param>
        /// <param name="log">日志器,允许 null。</param>
        /// <exception cref="ArgumentNullException"><paramref name="modulesProvider"/> 为 null。</exception>
        public EmergencyDisable(
            Func<IEnumerable<ICheatModule>> modulesProvider,
            CheatEventStream events,
            CheatSharedSegment segment = null,
            TaggedLogger log = null)
        {
            _modulesProvider = modulesProvider ?? throw new ArgumentNullException(nameof(modulesProvider));
            _events = events;
            _segment = segment;
            _log = log;
        }

        // ---- 核心入口 -----------------------------------------------------

        /// <summary>
        /// 触发紧急关闭:逐模块 <see cref="ICheatModule.Revert"/> → 设共享段 EmergencyFlag → 推横幅。
        /// </summary>
        /// <remarks>
        /// 异常隔离矩阵:
        /// <list type="bullet">
        /// <item><description>单模块 Revert 抛异常 → 写 Exception 日志(带模块 Id),继续下一个模块。</description></item>
        /// <item><description><see cref="CheatSharedSegment.EmergencyFlag"/> 写入抛异常 → 写日志,
        ///     不影响横幅推送。</description></item>
        /// <item><description>横幅推送失败(ring 满 / 序列化失败) → 由 <see cref="CheatEventStream"/>
        ///     内部消化,本类不感知。</description></item>
        /// </list>
        /// 顺序:先 Revert 全部模块,再设标志,最后弹横幅。这样即使横幅推送失败,
        /// 共享段标志已设置,UI 也会通过下一帧的"读 emergencyDisable 字段"路径感知到。
        /// </remarks>
        public void Trigger()
        {
            _log?.Warning("EmergencyDisable triggered");

            var modules = SafeProvideModules();
            if (modules != null)
            {
                foreach (var m in modules)
                {
                    if (m == null) continue;
                    try
                    {
                        m.Revert();
                    }
                    catch (Exception ex)
                    {
                        // 单模块崩溃不影响其他模块继续回滚:R24.7"紧急关闭"的硬约束。
                        _log?.Exception("EmergencyDisable.Revert " + (m.Id ?? "<null-id>"), ex);
                    }
                }
            }

            ApplyEmergencyFlag(true);

            try
            {
                _events?.PushBanner(TriggerBannerText, BannerLevel.Warning);
            }
            catch (Exception ex)
            {
                _log?.Exception("EmergencyDisable.PushBanner", ex);
            }
        }

        /// <summary>
        /// 解除紧急关闭:清 <see cref="CheatSharedSegment.EmergencyFlag"/> 并推一条 Info 横幅。
        /// 不会反向把模块"自动启用"——是否重新打开开关由用户在 UI 上决定。
        /// </summary>
        public void Reset()
        {
            ApplyEmergencyFlag(false);

            try
            {
                _events?.PushBanner(ResetBannerText, BannerLevel.Info);
            }
            catch (Exception ex)
            {
                _log?.Exception("EmergencyDisable.Reset.PushBanner", ex);
            }
        }

        // ---- 内部辅助 ------------------------------------------------------

        private IEnumerable<ICheatModule> SafeProvideModules()
        {
            try
            {
                return _modulesProvider();
            }
            catch (Exception ex)
            {
                _log?.Exception("EmergencyDisable.modulesProvider", ex);
                return null;
            }
        }

        /// <summary>
        /// 把紧急关闭标志同步到共享段。优先走 <see cref="CheatEventStream.SetEmergencyFlag"/>
        /// (它内部持有共享段引用),退化路径直接写注入的 <see cref="CheatSharedSegment"/>。
        /// 二者都缺失时本方法是 no-op。
        /// </summary>
        private void ApplyEmergencyFlag(bool flag)
        {
            // events.SetEmergencyFlag 在事件流构造时未注入 segment 的情况下是 no-op,
            // 此时本类显式注入的 _segment 兜底,保证测试与生产路径都能写入。
            try
            {
                _events?.SetEmergencyFlag(flag);
            }
            catch (Exception ex)
            {
                _log?.Exception("EmergencyDisable.SetEmergencyFlag(events)", ex);
            }

            if (_segment != null)
            {
                try
                {
                    _segment.EmergencyFlag = flag;
                }
                catch (Exception ex)
                {
                    _log?.Exception("EmergencyDisable.SetEmergencyFlag(segment)", ex);
                }
            }
        }
    }
}
