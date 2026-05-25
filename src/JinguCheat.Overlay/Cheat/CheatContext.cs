using System;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// Cheat_Module 运行所需依赖的注入容器。在 <see cref="ICheatModule.OnRegister"/>
    /// 阶段一次性传入，模块持有引用、不再自行 new。
    /// </summary>
    /// <remarks>
    /// 9 个引用对应 design.md §2 末尾的依赖列表：
    /// <list type="bullet">
    /// <item><description><see cref="Bridge"/>：反射缓存核心，所有读 / 写 / Invoke 的唯一入口。</description></item>
    /// <item><description><see cref="Save"/>：SaveManager / SaveData / GlobalData 强类型代理。</description></item>
    /// <item><description><see cref="Catalog"/>：50+ 张 DBLoad.* 静态表的只读快照，供 UI 检索与下拉枚举。</description></item>
    /// <item><description><see cref="Config"/>：JinguCheat.Cheats.json 持久化与 Profile 切换。</description></item>
    /// <item><description><see cref="Hotkeys"/>：功能 ID → KeyCode 映射，复用 HotkeySystem。</description></item>
    /// <item><description><see cref="Ipc"/>：CheatControlBlock 请求 / 响应 router。</description></item>
    /// <item><description><see cref="Events"/>：事件流推送（toast / banner / batch-progress / live-watch / combat-tick）。</description></item>
    /// <item><description><see cref="Batch"/>：批量操作分帧执行 + 进度回调。</description></item>
    /// <item><description><see cref="Log"/>：按日期切分的标签日志，模块异常 / 反射缺失统一在此记录。</description></item>
    /// </list>
    /// 各成员暂以占位类型声明（仅满足编译），具体实现由后续任务（2.x ~ 8.x）逐步填充。
    /// </remarks>
    public sealed class CheatContext : IDisposable
    {
        public GameBridge.GameBridge Bridge { get; }
        public SaveManagerWrapper Save { get; }
        public DBLoadCatalog Catalog { get; }
        public ConfigStore Config { get; }
        public HotkeyProfile Hotkeys { get; }
        public CheatIpcServer Ipc { get; }
        public CheatEventStream Events { get; }
        public BatchOperationRunner Batch { get; }
        public TaggedLogger Log { get; }

        public CheatContext(
            GameBridge.GameBridge bridge,
            SaveManagerWrapper save,
            DBLoadCatalog catalog,
            ConfigStore config,
            HotkeyProfile hotkeys,
            CheatIpcServer ipc,
            CheatEventStream events,
            BatchOperationRunner batch,
            TaggedLogger log)
        {
            Bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            Save = save ?? throw new ArgumentNullException(nameof(save));
            Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            Config = config ?? throw new ArgumentNullException(nameof(config));
            Hotkeys = hotkeys ?? throw new ArgumentNullException(nameof(hotkeys));
            Ipc = ipc ?? throw new ArgumentNullException(nameof(ipc));
            Events = events ?? throw new ArgumentNullException(nameof(events));
            Batch = batch ?? throw new ArgumentNullException(nameof(batch));
            Log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <summary>
        /// 释放所有持有 IDisposable 的依赖。空实现占位由具体类型在后续任务中按需重写。
        /// 顺序遵循"高层先放、底层后放"：Ipc / Events 先于 Bridge / Catalog。
        /// </summary>
        public void Dispose()
        {
            // 占位：各成员目前均为空 stub，无需释放；后续 2.x / 4.x / 5.x 任务实现真正资源时
            // 在此追加 (Ipc as IDisposable)?.Dispose() 等调用。
        }
    }
}
