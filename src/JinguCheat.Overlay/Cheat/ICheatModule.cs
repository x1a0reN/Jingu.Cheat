using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// 修改器单一业务域功能容器（Cheat_Module）的统一接口。
    /// <para>
    /// 由 <see cref="CheatModuleBase"/> 默认实现样板代码，绝大多数子类只需重写 OnEnter / OnTick / OnRevert / Handle 即可。
    /// 详见 design.md §2 ICheatModule（模块接口）。
    /// </para>
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><b>状态裁剪</b>：<see cref="AvailableIn"/> / <see cref="ReadOnlyIn"/> 决定模块在哪些
    /// <see cref="SessionState"/> 下可写 / 只读，不在集合内时 Web_UI 渲染为禁用态。</description></item>
    /// <item><description><b>反射健康检查</b>：<see cref="RequiredSymbols"/> 列出依赖的反射符号，由
    /// <see cref="GetHealth"/> 汇总成 <see cref="HealthReport"/>，可用率 &lt; 80% 时模块自动禁用。</description></item>
    /// <item><description><b>持久化</b>：<see cref="Snapshot"/> / <see cref="Restore"/> 使用 UTF-8 JSON 文本作为状态载体，
    /// 由 ConfigStore 写入 <c>JinguCheat.Cheats.json</c>；空 / null 视为"使用默认配置"。
    /// 之所以不直接用 <c>Newtonsoft.Json.Linq.JObject</c>，是因为本项目运行在 .NET Framework 4.7.2 + Unity Mono 上，
    /// 引入 Newtonsoft 会牵连 System.Drawing.Common 等被 Unity China 精简版 strip 掉的类型；后续 ConfigStore
    /// 任务会基于 string 帧体提供轻量 JSON 解析器。</description></item>
    /// </list>
    /// </remarks>
    public interface ICheatModule
    {
        /// <summary>稳定 Id，用于配置文件、IPC 帧 module 字段、热键功能 Id。</summary>
        string Id { get; }

        /// <summary>面板与日志显示的中文名。</summary>
        string DisplayName { get; }

        /// <summary>声明模块在哪些会话状态下可写。</summary>
        SessionMask AvailableIn { get; }

        /// <summary>声明模块在哪些会话状态下仅可读（不写 SaveData / Role）。</summary>
        SessionMask ReadOnlyIn { get; }

        /// <summary>定时 Tick 间隔，0 表示不需要周期调度。</summary>
        int TickIntervalMs { get; }

        /// <summary>反射依赖清单，参与 <see cref="HealthReport"/> 计算。</summary>
        IReadOnlyList<string> RequiredSymbols { get; }

        /// <summary>仅在 Cheat_Manager 装配阶段调用一次，注入 <see cref="CheatContext"/> 并注册热键 / 订阅事件。</summary>
        void OnRegister(CheatContext ctx);

        /// <summary>会话状态进入模块的可用集合时调用，模块在此处拍快照、订阅游戏事件。</summary>
        void OnSessionEnter(SessionState state);

        /// <summary>会话状态离开模块的可用集合时调用，模块视情况回滚或退订。</summary>
        void OnSessionExit(SessionState state);

        /// <summary>
        /// 周期 Tick，<see cref="TickIntervalMs"/> &gt; 0 时由 Cheat_Manager 按 nowMs - lastTickMs 调度。
        /// 抛异常会被基类捕获并参与熔断计数；连续 3 次失败将永久禁用模块直至重启。
        /// </summary>
        void Tick(long nowMs);

        /// <summary>紧急关闭 / 异常熔断 / 进程退出时调用，模块必须把 SaveData / Role 字段恢复到首次启用前的快照值。</summary>
        void Revert();

        /// <summary>统计反射符号可用率，由 <see cref="GameBridge.GameBridge.CheckSymbols"/> 按 <see cref="RequiredSymbols"/> 生成。</summary>
        HealthReport GetHealth();

        /// <summary>IPC 请求入口，同步返回 <see cref="CheatResponse"/>；耗时操作应转交 BatchOperationRunner。</summary>
        CheatResponse Handle(CheatRequest req);

        /// <summary>
        /// 把模块当前的开关 / 数值 / 选项序列化为 UTF-8 JSON 文本。
        /// 返回 null 或空串视为"无需持久化"。
        /// </summary>
        string Snapshot();

        /// <summary>
        /// 从 ConfigStore 还原状态。<paramref name="state"/> 为 null / 空串时表示"使用默认配置"，
        /// 实现方应当容忍并仅做必要初始化。
        /// </summary>
        void Restore(string state);
    }
}
