# Implementation Plan: Cheat Features

## Overview

本实现计划把"今古群侠传"修改器的**业务功能层**拆解为可增量执行的编码任务。系统在已交付的 `jingu-cheat-overlay` 渲染管线之上构建：UI 渲染、共享内存帧、DX11 Hook、CefSharp 离屏、TRICKER 浮窗等基础设施直接复用，本 Spec 专注于"用户面板每个开关、滑条、按钮按下去之后真正落到游戏内存"的部分。

实现语言：C#（业务逻辑层，托管侧 .NET Framework 4.7.2）+ JSON（IPC 帧体 / 配置文件）+ HTML/CSS/JS（Web UI 各 Panel，由 jingu-cheat-overlay 已交付的 CefSharp 引擎承载）。

任务编排沿用属性驱动开发：每个组件实现完成后立即编写并跑通其属性测试（Property 1-14），最后由集成测试与端到端冒烟收口。

## Tasks

- [x] 1. 项目骨架与核心接口定义
  - [x] 1.1 在 `src/JinguCheat.Overlay/` 下创建 `Cheat/` 根目录与子目录
    - 创建子目录：`Cheat/`、`Cheat/GameBridge/`、`Cheat/Modules/`、`Cheat/Ipc/`、`Cheat/Config/`、`Cheat/Hotkey/`、`Cheat/BatchOp/`
    - 在 `JinguCheat.Overlay.csproj` 内确认 `Compile Include` 通配符已覆盖新子目录（默认通配即可）
    - 创建 `Cheat/CheatRoadmap.md` 占位说明文件，仅写一句"业务功能层入口，详见 design.md"
    - _Requirements: 1.1, 1.9_

  - [x] 1.2 定义会话状态枚举与位掩码
    - 创建 `Cheat/SessionState.cs`：定义 `SessionState` 枚举（Boot / Menu / Field / Combat / Minigame）
    - 在同文件内定义 `[Flags] SessionMask` 与扩展方法 `Contains(SessionState s)`
    - 定义常量 `SessionMask.All = Menu | Field | Combat | Minigame`、`SessionMask.NotBoot = All`
    - _Requirements: 1.1, 1.2, 1.3, 1.4, 1.5_

  - [x] 1.3 定义 ICheatModule 与 CheatContext
    - 创建 `Cheat/ICheatModule.cs`：声明 `Id` `DisplayName` `AvailableIn` `ReadOnlyIn` `TickIntervalMs` `RequiredSymbols` 属性，`OnRegister` `OnSessionEnter` `OnSessionExit` `Tick` `Revert` `GetHealth` `Handle` `Snapshot` `Restore` 方法
    - 创建 `Cheat/CheatContext.cs`：聚合 `GameBridge` `SaveManagerWrapper` `DBLoadCatalog` `ConfigStore` `HotkeyProfile` `CheatIpcServer` `CheatEventStream` `BatchOperationRunner` `TaggedLogger` 共 9 个引用
    - 创建 `Cheat/HealthReport.cs`：`ModuleId` `Total` `Available` `Missing` `Rate` 五个属性
    - _Requirements: 24.2, 24.3, 24.4_

  - [x] 1.4 定义 IPC 帧基本类型
    - 创建 `Cheat/Ipc/CheatRequest.cs`：`Module` `Op` `Args`(JObject) `CorrelationId`，并提供 `Parse(byte[] frame)` 静态方法
    - 创建 `Cheat/Ipc/CheatResponse.cs`：`Ok(object data)` / `Error(string code, string message)` / `FromException(Exception ex)` 三个静态构造、`ToJson()` 序列化
    - 创建 `Cheat/Ipc/ToastLevel.cs` `BannerLevel.cs` 简单枚举（Info / Warning / Error）
    - _Requirements: 1.7, 24.4_

- [x] 2. Game_Bridge 反射层
  - [x] 2.1 实现 ReflectionCache 三层 lazy resolve
    - 创建 `Cheat/GameBridge/ReflectionCache.cs`：`Dictionary<string, Type>` `Dictionary<(Type,string), FieldInfo>` `Dictionary<(Type,string,int), MethodInfo>` `HashSet<string> _knownMissing` 私有字段
    - 实现 `ResolveType(string fullName)`：先查缓存，未命中走 `Assembly-CSharp` + 全部已加载程序集；嵌套类型支持把最后一个 `.` 替换为 `+` 重试
    - 实现 `ResolveField(Type, string)` `ResolveMethod(Type, string, params Type[])`：`BindingFlags.Public | NonPublic | Instance | Static`
    - 实现 `IsAvailable(string symbolPath)` `MarkUnavailable(string symbolPath)`：解析失败立即写入 `_knownMissing`，下次直接短路返回 null
    - _Requirements: 24.2_

  - [x] 2.2 实现 MonoSingletonProbe 单例探测
    - 创建 `Cheat/GameBridge/MonoSingletonProbe.cs`：`Dictionary<Type, PropertyInfo>` 缓存 `Instance` 静态属性
    - 实现 `GetInstance<T>()`：先查 PropertyInfo，未命中尝试 PropertyInfo / FieldInfo 两种形式
    - 兼容 `Fight.GamePlay` `BuffManager` `DamageManager` 等 `Fight` 命名空间下的单例
    - _Requirements: 1.1, 1.3, 1.5_

  - [x] 2.3 实现 GameBridge 强类型读写包装
    - 创建 `Cheat/GameBridge/GameBridge.cs`，依赖 `ReflectionCache` `MonoSingletonProbe` `MainThreadDispatcher`
    - 实现读 API：`ReadField<T>(object instance, string fieldName)` `ReadStaticField<T>(string typeFullName, string fieldName)`，可在任意线程同步调用
    - 实现异步写 API：`WriteField` `WriteStaticField` `Invoke` `InvokeStatic` 全部封装 `MainThreadDispatcher.Schedule` + try/catch + ConvertIfNeeded
    - 实现同步写 API：`WriteFieldSync` `InvokeSync<T>` 仅供已知主线程栈使用
    - 实现 `ConvertIfNeeded(object value, Type targetType)`：处理 int/float/double/string→enum/long→各整宽度/装箱 enum
    - 实现 `EnumValue(string typeFullName, string memberName)`：`ResolveType + Enum.Parse(ignoreCase: true)` 缓存命中后零开销
    - _Requirements: 1.7, 24.4_

  - [x] 2.4 实现 HealthReport 与符号校验
    - 在 `GameBridge` 上实现 `CheckSymbols(IReadOnlyList<string> symbols)` 返回 `HealthReport`
    - 解析符号语法：`Type` / `Type.field` / `Type.method(arity)` / `Type.method(T1,T2,...)` 四种形式
    - 缺失符号时把符号串原样加入 `_knownMissing`
    - _Requirements: 24.2, 24.3_

  - [x] 2.5 实现 MainThreadDispatcher 队列长度保护
    - 在 `GameBridge.WriteField` `Invoke` 等写入入口前检查 `MainThreadDispatcher.PendingCount`
    - 超过 200 时直接 return 并通过 `CheatEventStream.PushToast("修改器繁忙，请稍后再试", Warning)` 反馈
    - 提供 `static int BusyThreshold = 200` 常量便于测试覆盖
    - _Requirements: 24.8_

  - [x] 2.6 编写属性测试：ReflectionCache 命中确定性
    - **Property 4: ReflectionCache 命中确定性**
    - 用 FsCheck 生成符号路径序列，验证有效路径首次返回非 null 与后续调用引用相等；无效路径返回 null 且后续 O(1) 短路（用 `Stopwatch` 比对二次调用 < 100ns）
    - **Validates: Requirements 24.2**

  - [x] 2.7 编写属性测试：主线程派发顺序保留
    - **Property 5: 主线程派发顺序保留**
    - 模拟 1000 个 `WriteField` 提交，使用 fake `MainThreadDispatcher` 收集执行顺序，验证 FIFO
    - **Validates: Requirements 1.7, 24.4, 24.7_

- [x] 3. SaveManagerWrapper 与 DBLoadCatalog
  - [x] 3.1 实现 SaveManagerWrapper 强类型代理
    - 创建 `Cheat/GameBridge/SaveManagerWrapper.cs`，依赖 `GameBridge`
    - 实现 `IsReady` `SaveDataObj` `GlobalDataObj` 属性，全部容忍 null 返回
    - 实现高频值类型属性：`Hp` `Mp` `JingLi` `TiLi` `Turn` `GameTime` `RealTime` `LeaderId`（getter/setter）
    - 实现高频集合直访：`ItemDic` `NpcDic` `CharacterDic` `WuXueExpDic` `CampHash` 通过 `IDictionary` / `ICollection` 暴露
    - 实现高频方法封装：`ChangeItem` `RecoverPercent` `AddEffectValue` `Equip` `Unload` `ReceiveTask` `CompleteTask` `FailTask` `OpenTreasure` `AddHour` `RefreshTurn` `SetCharacterInfo` `SetFriendLv`
    - 实现 SaveManager 自身方法：`QuickSave` `FixedSave(string, int)` `GetSaves(string saveEnumName)`
    - _Requirements: 2.1-2.8, 3.1-3.7, 5.2-5.6, 6.4-6.5, 9.2, 11.2-11.4, 14.6, 21.3-21.4_

  - [x] 3.2 实现 DBLoadCatalog 静态表只读快照
    - 创建 `Cheat/GameBridge/DBLoadCatalog.cs`：`Dictionary<string, IDictionary>` 持有 50+ 张表的 `m_dic` 引用
    - 实现 `Get(string tableName)`：首次访问时反射读 `m_dic` 字段并缓存，后续 O(1) 返回
    - 实现 `Keys(string tableName)` `Lookup<TData>(string tableName, int id)` 辅助方法
    - 在 `Initialize()` 中预探测 32 张固化表（`DBLoad.Item` 到 `DBLoad.BaoXiang`），缺失项写日志但不阻塞
    - 注意：禁止暴露任何写 API，所有调用方都不能往 `m_dic` 里塞东西
    - _Requirements: 4.1, 5.1, 6.1, 9.1, 10.1, 11.1, 16.1, 19.1-19.7_

  - [x] 3.3 实现 ItemSearchEntry 模糊搜索缓存
    - 在 `Cheat/Modules/InventoryModule.cs`（占位文件）准备前置：在 `DBLoadCatalog` 上实现 `BuildItemSearchIndex()`，遍历 `DBLoad.Item.Dic` 抽 `(id, lowerName, quality, type, type2, description)` 元组
    - 提供 `IReadOnlyList<ItemSearchEntry> ItemEntries { get; }` 属性供 InventoryModule 复用
    - _Requirements: 5.1, 5.7_

  - [x] 3.4 实现 EventManagerProxy 事件枚举派发
    - 创建 `Cheat/GameBridge/EventManagerProxy.cs`：封装 `EventManager.Send(EventEnum, params object[])`
    - 实现 `TrySend(string enumName, params object[] args)`：通过 `GameBridge.EnumValue("EventEnum", enumName)` 解析；解析失败静默跳过、不抛异常
    - 实现候选名重试：`TrySendAny(string[] candidates, params object[] args)` 例如 `["NpcChange","NpcShowChange","NpcRefresh"]`
    - _Requirements: 4.2, 6.6, 9.4, 14.2, 20.6_

- [x] 4. IPC 控制块与帧协议
  - [x] 4.1 实现共享段头部与 RingBuffer 布局
    - 创建 `Cheat/Ipc/CheatControlBlock.cs`：`StructLayout(LayoutKind.Sequential, Pack = 1)` 定义 `CheatControlHeader`（magic / version / totalSize / 三段 ring offset & size / batch* / emergencyDisable / reserved[6]）
    - 定义 `RingHeader` 结构（writeSeq / readSeq / capacity / reserved）与 `CheatFrameHeader`（length / kind / correlationId / reserved）
    - 在 `Cheat/Ipc/CheatSharedSegment.cs` 中用 `MemoryMappedFile.CreateOrOpen("Local\\JinguCheat.Cheat.Control", 8 MB)` 分配；启动时写入 magic `'JCCB' = 0x42434A43` 与 version 1
    - _Requirements: 23.1_

  - [x] 4.2 实现 RingBufferReader / RingBufferWriter
    - 创建 `Cheat/Ipc/RingBuffer.cs`：基于 `byte*` / 偏移量实现单生产者单消费者 ring
    - `TryDequeue(out byte[] frame)`：比较 `readSeq < writeSeq`，按 `seq % capacity` 计算 offset，复制帧体；处理跨边界拼接
    - `Enqueue(byte[] frame)`：写帧头 + payload，volatile 写 `writeSeq`
    - 业务消息小、积压少，写端不做覆盖检测，但容量不足时返回 false 让上层重试
    - _Requirements: 23.1_

  - [x] 4.3 实现 CheatIpcServer router
    - 创建 `Cheat/Ipc/CheatIpcServer.cs`：持有 `Dictionary<string, ICheatModule>` 与 `RingBufferReader/Writer`
    - 实现 `Pump(long nowMs)`：循环 `TryDequeue`，路由到 `module.Handle(req)`，通用错误码 `MODULE_NOT_FOUND` `OP_NOT_FOUND` `BAD_REQUEST` `REFLECTION_MISSING` `UNSUPPORTED_TYPE` `BUSY` `SESSION_FORBIDDEN` `EMERGENCY_DISABLED` `WINDOW_NOT_FOUND` `COMBAT_FORBIDDEN`
    - 模块异常自动 `CheatResponse.FromException` 包装并写日志
    - _Requirements: 1.7, 24.4_

  - [x] 4.4 实现 CheatEventStream 事件推送与节流
    - 创建 `Cheat/Ipc/CheatEventStream.cs`：持有 `RingBufferWriter`（事件 ring）与 `Dictionary<string, long> _lastSent`
    - 实现 `Push(string topic, object payload, int minIntervalMs = 0)`：节流后序列化 JSON，按 `kind = 2` 写入 ring
    - 实现 `PushToast(string text, ToastLevel level)` `PushBanner(string text, BannerLevel level)` `PushSessionChanged(SessionState from, to)` 等便捷方法
    - 速率上限按 §9.4 表配置：`live-watch` 200ms / `combat-tick` 200ms / `time-tick` 1000ms / `combat-log` 50ms 合批 / `batch-progress` ≈ 60Hz
    - _Requirements: 13.7, 17.7, 20.5, 24.6_

  - [x] 4.5 实现 emergencyDisable / batch 进度共享标志位
    - 在 `CheatSharedSegment` 上暴露 `bool EmergencyFlag { get; set; }` `int BatchPercent { get; set; }` `bool BatchInProgress { get; set; }` `bool BatchCancelRequested { get; set; }`，全部 volatile 写
    - 在 `CheatEventStream.SetEmergencyFlag(bool)` 中同步设置头部 `emergencyDisable` 字段
    - _Requirements: 24.6, 24.7_

  - [x] 4.6 编写属性测试：共享内存 ring buffer 不丢帧
    - **Property 14: 共享内存 ring buffer 不丢帧**
    - 用 FsCheck 生成 1..1000 长度的 byte[] 序列，单生产者单消费者交错读写，验证读端按相同顺序读到全部帧
    - **Validates: Requirements 23.1, 23.5**

- [x] 5. 配置存储与 Profile 管理
  - [x] 5.1 定义 CheatConfig schema
    - 创建 `Cheat/Config/CheatConfigSchema.cs`：定义 `CheatConfig` `ProfileConfig` `ModuleConfigs`（含 `PlayerConfig` `InventoryConfig` `TimeConfig` `CombatConfig` 等子类）
    - 定义 `HotkeyActionConfig` `QuickBarSlotConfig` `MapBookmark` `ReflectionShortcut`
    - 约束验证：`profiles` 至少含 `default`；`mapBookmarks` ≤ 20；`reflectionShortcuts` ≤ 50；`watchList` ≤ 16；`currencyIds` ≤ 5；`quickBar` 槽位 1..12 唯一
    - 静态 `CurrentSchemaVersion = 1`
    - _Requirements: 14.8, 20.7, 22.1, 23.1, 23.6_

  - [x] 5.2 实现 ConfigStore 加载与 debounced 写入
    - 创建 `Cheat/Config/ConfigStore.cs`，路径 `<PluginPaths.PluginRoot>/JinguCheat.Cheats.json`
    - 实现 `Load()`：UTF-8 无 BOM 读取 + JSON 解析；失败用默认配置并写日志，不阻塞启动
    - 实现 `MarkDirty()`：500ms debounce 后调用 `Flush()`
    - 实现 `Flush()`：UTF-8 无 BOM 写文件、原子 rename
    - 实现 `Import(string path)` `Export(string path)` `ResetAll()`
    - _Requirements: 1.9, 23.1, 23.2, 23.3, 23.4, 23.5, 23.8_

  - [x] 5.3 实现 ProfileManager 切换
    - 创建 `Cheat/Config/ProfileManager.cs`：`SwitchProfile(string name)` 在 100ms 内对所有 `ICheatModule` 调用 `Snapshot` 持久化当前 profile，再对所有模块调 `Restore` 切到目标 profile
    - 通过 `CheatEventStream.Push("profile-changed", ...)` 通知 UI
    - _Requirements: 23.6_

  - [x] 5.4 实现 ConfigMigrator schema 升级
    - 创建 `Cheat/Config/ConfigMigrator.cs`：`Migrate(JObject raw)` 基于 `schemaVersion` 字段循环调用 `MigrateVnToVn1`
    - 迁移失败时把原文件复制为 `JinguCheat.Cheats.<yyyyMMdd_HHmmss>.bak.json` 并使用默认配置启动
    - 至少占位实现 `MigrateV0ToV1`（即把无版本字段视为 0 → 1）
    - _Requirements: 23.7_

  - [x] 5.5 编写属性测试：配置 round-trip
    - **Property 6: 配置 round-trip**
    - FsCheck 生成合法 `CheatConfig`，验证 `Save → Load` 后 `c1.Equals(c2)` 字段级深比较为真
    - **Validates: Requirements 23.1, 23.4, 23.5**

  - [x] 5.6 编写属性测试：schemaVersion 单调迁移
    - **Property 7: schemaVersion 单调迁移**
    - 构造 `schemaVersion = 0..currentVersion-1` 的样本，验证迁移按版本号递增依次调用、终态 `schemaVersion == currentVersion`
    - **Validates: Requirements 23.7**

- [x] 6. CheatModuleBase 与会话状态机
  - [x] 6.1 实现 SessionDetector
    - 创建 `Cheat/SessionDetector.cs`：`Detect(GameBridge bridge, UIManagerProxy ui)` 按优先级 Combat > Minigame > Field > Menu > Boot 返回 `SessionState`
    - Combat 判定：`Fight.GamePlay.Instance != null && m_actionRole != null`
    - Minigame 判定：`UIManager.Opened(LianDanWindow / DaZaoWindow / EatWindow / XiuLianWindow / ChessWindow / FishWindow / HuntWindow)` 任一为真
    - Field 判定：`SaveManagerWrapper.SaveData != null`
    - Menu 判定：`SceneMgr.m_curScene == SceneEnum.Login` 或 `UIManager.Opened(LoginWindow)`
    - 其余均为 Boot
    - _Requirements: 1.1, 1.2, 1.3, 1.4, 1.5_

  - [x] 6.2 实现 UIManagerProxy
    - 创建 `Cheat/GameBridge/UIManagerProxy.cs`：封装 `UIManager.Instance.Opened(WindowType)` `OpenUI(WindowType, params object[])` `GetWindow(WindowType)`
    - 实现 `AnyMinigameWindowOpened()`：扫描 7 种 WindowType，返回首个 Opened
    - WindowType 枚举值缓存通过 `GameBridge.EnumValue("WindowType", name)` 获取
    - _Requirements: 1.4, 7.6, 18.7, 20.1_

  - [x] 6.3 实现 CheatModuleBase 抽象基类
    - 创建 `Cheat/CheatModuleBase.cs`：实现 `OnRegister` `OnSessionEnter` `OnSessionExit` `Tick` `Revert` 默认逻辑
    - 实现熔断计数：`_consecutiveFailures` 连续 3 次抛异常 → `_trippedOpen = true` → 调 `OnRevert` → `PushToast("已自动禁用")`
    - 实现快照协议：`Originals = Dictionary<string, object>`，`TakeSnapshot` `OnRevert` 留给子类重写
    - 提供受保护辅助：`EnsureGreaterEqual(SaveManagerWrapper, fieldName, target)` `SnapshotCollection<T>(IDictionary)` `RestoreCollection<T>(IDictionary, Dictionary)`
    - _Requirements: 1.7, 24.4_

  - [x] 6.4 实现 CheatManager 主控
    - 创建 `Cheat/CheatManager.cs`：装配 `CheatContext` + 注册 22 个模块（按 §5 表）
    - 实现 `Initialize(string pluginRoot)`：建 `CheatSharedSegment` → `ConfigStore.Load` → 注册全部模块 → 启动 `CheatIpcServer`
    - 实现 `Tick(long nowMs)`：每 100ms 调 `SessionDetector.Detect` → 检测到状态切换则 `TransitionTo` → 遍历模块按 `TickIntervalMs` 调度
    - 实现 `TransitionTo(SessionState newState)`：旧状态可用模块调 `OnSessionExit`，新状态可用模块调 `OnSessionEnter`，推送 `session-changed` 事件
    - 实现 `Dispose()`：监听 `Application.quitting`，3 秒内对所有启用模块调 `Revert`
    - _Requirements: 1.1, 1.2, 1.3, 1.4, 1.5, 1.7, 1.8_

  - [x] 6.5 集成 CheatManager 到 JinguCheatComponent
    - 修改 `src/JinguCheat.Overlay/Bootstrap/JinguCheatComponent.cs`：在 `OverlayManager.Initialize` 完成后 `CheatManager.Initialize`
    - 在 `Update` 中 `OverlayManager.UpdateFrame` 之后追加 `CheatManager.Tick(nowMs)`
    - 在 `OnDestroy` 中先于 `OverlayManager.Dispose` 调用 `CheatManager.Dispose`
    - _Requirements: 1.1, 1.8_

  - [x] 6.6 实现 Assembly-CSharp.dll 兼容性自检
    - 在 `CheatManager.Initialize` 早期计算 `<GameRoot>/JinGu_Data/Managed/Assembly-CSharp.dll` 的 SHA-256
    - 与 `ConfigStore.KnownAssemblyHashes` 比对，不匹配时通过 `CheatEventStream.PushBanner("游戏版本可能不兼容...", Warning)` 显示横幅
    - 横幅非阻塞，缺失符号由各模块 `HealthReport` 单独暴露
    - _Requirements: 24.1_

  - [x] 6.7 实现 TaggedLogger 与日志切分
    - 创建 `Cheat/TaggedLogger.cs`：路径 `<PluginPaths.PluginRoot>/Logs/JinguCheat.Cheats.<yyyyMMdd>.log`
    - 启动期扫描 `Logs/` 目录，删除 mtime 早于 7 天前的文件
    - 单文件超过 50MB 切分 `.1` `.2`
    - 提供 `Info` `Warning` `Error` `Exception(string tag, Exception ex)` 方法
    - _Requirements: 24.5_

  - [x] 6.8 编写属性测试：会话状态判定唯一性
    - **Property 1: 会话状态判定唯一性**
    - FsCheck 生成 (SaveManagerReady, FightReady, MinigameOpened) 三元组，验证 `Detect` 返回值唯一且确定性
    - **Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5**

  - [x] 6.9 编写属性测试：模块可用性裁剪
    - **Property 2: 模块可用性裁剪**
    - 对 22 个模块 × 5 种状态做笛卡尔积，验证 `IsModuleEnabled` 与 `AvailableIn`/`ReadOnlyIn` 一致；模拟状态切换验证 100ms 内完成 IPC 推送
    - **Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5**

  - [x] 6.10 编写属性测试：Revert 还原原值
    - **Property 3: Revert 还原原值**
    - 用 fake module 构造任意写操作序列，验证 `Revert` 后 `Originals` 中所有字段值与快照一致
    - **Validates: Requirements 1.7, 1.8, 24.4, 24.7**

  - [x] 6.11 编写属性测试：熔断不可恢复
    - **Property 9: 熔断不可恢复（直到重启）**
    - fake module 故意抛异常 ≥ 3 次，验证后续 `Tick` `OnSessionEnter` `Handle` 全部短路、不再写入
    - **Validates: Requirements 1.7, 24.4**

  - [x] 6.12 编写属性测试：冷启动空状态安全
    - **Property 11: 冷启动空状态安全**
    - 模拟 `SaveManager.Instance == null` 时 `Tick` 全部模块，验证零异常、零反射调用、零业务 IPC 推送
    - **Validates: Requirements 1.5, 2.9**

- [x] 7. BatchOperationRunner 与紧急关闭
  - [x] 7.1 实现 BatchOperation 与 BatchOperationRunner
    - 创建 `Cheat/BatchOp/BatchOperation.cs`：`Id` `DisplayName` `Steps`(`IEnumerator<int>`) `Total` `Cancellable`
    - 创建 `Cheat/BatchOp/BatchOperationRunner.cs`：`Submit(BatchOperation)` 返回 batchId、`Cancel(string batchId)` 设置 cancellation 标志
    - `Tick()` 由 `CheatManager.Tick` 驱动，每帧默认推进 50 个 step（可配置）
    - 完成 / 取消 / 进度均通过 `CheatEventStream.Push("batch-progress", { id, percent, current, total })`
    - 队列长度上限保护：`MainThreadDispatcher.PendingCount > 200` 时 `Submit` 返回 `Error("BUSY")`
    - _Requirements: 5.3, 6.7, 9.3, 24.6, 24.8_

  - [x] 7.2 实现 EmergencyDisable
    - 创建 `Cheat/BatchOp/EmergencyDisable.cs`：`Trigger()` 顺序对所有模块调 `Revert`，单模块 try/catch 不影响其他
    - 设置 `CheatSharedSegment.EmergencyFlag = true` 让 UI 把所有开关归零
    - 通过 `HotkeyProfile` 注册 `global.emergencyDisable` 默认 `Shift+Home`
    - 设计预算：1 秒内完成；通过单元测试验证 22 个 module 串行 Revert 在模拟 fake 实现下 < 50ms
    - _Requirements: 24.7_

  - [x] 7.3 实现冲突功能提示表
    - 在 `CheatManager` 中维护静态 `ConflictTable`：`(player.lockHp, combat.playerInvincible)` `(player.lockMp, combat.infiniteMp)` `(time.skipBehaviorCost, time.infiniteTiLi)`
    - 配置变更回调时检查冲突，命中即 `PushToast("功能 A 与 B 重复...", Info)`，不强制关闭
    - _Requirements: 24.9_

  - [x] 7.4 编写属性测试：批量操作进度单调性
    - **Property 8: 批量操作进度单调性**
    - FsCheck 生成 1..10000 长度的 op，验证 `batch-progress` 事件流的 `percent` 单调非递减；中途 `Cancel` 后不再推进度
    - **Validates: Requirements 5.3, 6.7, 9.3, 24.6**

- [x] 8. HotkeyProfile 与快捷栏
  - [x] 8.1 实现 HotkeyProfile 注册与派发
    - 创建 `Cheat/Hotkey/HotkeyProfile.cs`：`HotkeyAction { Id, DisplayName, DefaultKey, Modifiers, Handler }`
    - 实现 `Register(HotkeyAction)` `Rebind(actionId, KeyCode, ModifierKey)` `TryDispatch(KeyCode, ModifierKey)`
    - 与现有 `HotkeySystem.Poll` 集成：在派发前调 `TryDispatch`，命中即吃掉事件
    - 前台窗口检查：`GetForegroundWindow` + `GetWindowThreadProcessId` 与当前进程 PID 比对
    - _Requirements: 22.1, 22.2, 22.3, 22.7, 22.8_

  - [x] 8.2 实现热键录制
    - 在 `HotkeyProfile` 中实现 `RecordMode`：5 秒内捕获下一个非 ToggleKey 按键并写入映射
    - 冲突时 `CheatEventStream.Push("hotkey-conflict", { existing, requested })` 让 UI 弹"是否替换"
    - 用户确认后调 `Rebind`
    - _Requirements: 22.2_

  - [x] 8.3 实现 QuickBar 快捷条
    - 创建 `Cheat/Hotkey/QuickBar.cs`：12 槽，`Alpha1..Alpha0` + `Minus` + `Equals` 注册为虚拟动作 `quickbar.slotN`
    - 长按 1 秒 `CheatEventStream.Push("quickbar-edit", { slot })` 让 UI 弹"修改/清除"菜单
    - QuickBar 仅在 Combat 状态下激活
    - _Requirements: 22.5, 22.6_

  - [x] 8.4 实现 Hotkey 方案切换
    - 在 `HotkeyProfile` 中提供 `SwitchScheme(string name)`：默认 / 战斗向 / 日常向
    - 切换在 100ms 内完成全部映射应用，通过 `MarkDirty` 持久化
    - _Requirements: 22.4, 22.7_

- [x] 9. 全局可用模块（Menu ∪ All）
  - [x] 9.1 实现 SaveManagerWrapperModule
    - 创建 `Cheat/Modules/SaveManagerWrapperModule.cs`，Id = `save-manager`，AvailableIn = All ∪ Menu
    - 实现 op：`list-saves` `quick-save` `fixed-save` `quick-backup` `export` `import` `delete` `edit-leader`
    - 备份目录 `<GameRoot>/JinguCheat/SaveBackup/`，命名 `<原名>_<yyyyMMdd_HHmmss>.bak`
    - 导入校验：文件大小 1KB-50MB、首 4 字节 magic 校验
    - 备份目录大小超过 500MB 通过 toast 提示
    - 编辑 leader：明文 JSON 解析失败时回退只读模式并提示"存档已加密"
    - 自动备份 hook：`CheatManager.TransitionTo(Menu → Field)` 时自动备份当前存档
    - _Requirements: 1.6, 1.8, 21.1-21.9_

  - [x] 9.2 实现 ConfigStoreModule
    - 创建 `Cheat/Modules/ConfigStoreModule.cs`，Id = `config`，AvailableIn = All ∪ Menu ∪ Boot
    - 实现 op：`list-profiles` `switch-profile` `export` `import` `reset-all`
    - `reset-all` 二次确认后清空全部模块状态恢复默认值
    - _Requirements: 23.4, 23.5, 23.6, 23.8_

  - [x] 9.3 实现 GmConsoleModule
    - 创建 `Cheat/Modules/GmConsoleModule.cs`，Id = `gm-console`，AvailableIn = All ∪ Menu
    - 唯一 op：`open-gm-window`，调 `UIManager.OpenUI(EnumValue("WindowType","GmWindow"))`
    - WindowType 不存在时返回 `Error("WINDOW_NOT_FOUND")`
    - _Requirements: 20.1_

  - [x] 9.4 实现 ReflectionConsoleModule（路径解析器）
    - 创建 `Cheat/Modules/ReflectionConsoleModule.cs`，Id = `reflection-console`，AvailableIn = All ∪ Menu，TickIntervalMs = 200（仅 LiveWatch 开时）
    - 创建 `Cheat/GameBridge/PathResolver.cs`：贪心匹配最长 Type 前缀 + 逐段解析 field/property
    - 实现 op：`read` `write` `dump` `event-trigger` `live-watch-add` `live-watch-remove` `shortcut-save` `shortcut-list`
    - 写入类型转换矩阵：Int32/Int64/Single/Double `Convert.ChangeType`、Boolean 接受 `true/false/1/0`、Enum `Enum.Parse`、其他返回 `UNSUPPORTED_TYPE`
    - dump：BFS 展开深度 ≤ 3、集合长度 ≤ 50，白名单跳过 `Texture2D` 等 Unity 资源
    - LiveWatch：每 200ms 重读 watch list 推 `live-watch` 事件，最多 16 条
    - _Requirements: 20.2, 20.3, 20.4, 20.5, 20.6, 20.7, 20.8_

  - [x] 9.5 编写属性测试：反射控制台路径解析
    - **Property 12: 反射控制台路径解析**
    - FsCheck 生成 `T1.T2.f1.f2...fN` 形式路径，验证 `PathResolver.TryResolve` 在合法时返回 true 且 `member.Name == fN`，非法时返回 false
    - **Validates: Requirements 20.2, 20.3**

  - [x] 9.6 编写属性测试：写入类型转换矩阵
    - **Property 13: 写入类型转换矩阵**
    - 构造 §Property 13 表中所有 (T, 输入) 组合，验证 `ReflectionConsole.Write` 成败一致
    - **Validates: Requirements 20.3**

- [x] 10. Field 状态业务模块（玩家与养成）
  - [x] 10.1 实现 PlayerModule
    - 创建 `Cheat/Modules/PlayerModule.cs`，Id = `player`，AvailableIn = Field ∪ Combat ∪ Minigame，ReadOnlyIn = Combat，TickIntervalMs = 200
    - 实现 op：`one-key-recover` `set-hp/mp/jingli/tili` `toggle-effect-override` `set-effect-value`
    - LockHp/Mp/JingLi 每 200ms 检查；LockTiLi 每秒检查
    - 9 个 EffectId 覆盖：Atk/Def/Crt/Eva/Move/Speed/HitRate/Damage/HealPer
    - 钳制：默认 [0, 999999]；解除上限时 [0, Int32.MaxValue]
    - SaveData == null 时静默跳过本次 tick（不抛异常、不写日志）
    - _Requirements: 2.1-2.9_

  - [x] 10.2 实现 TeamModule
    - 创建 `Cheat/Modules/TeamModule.cs`，Id = `team`，AvailableIn = Field ∪ Minigame，ReadOnlyIn = Combat，TickIntervalMs = 1000（仅 LockAllHp 开时）
    - 实现 op：`list` `heal-one` `heal-all` `lock-all-hp` `recruit-one` `recruit-all` `reset-team`
    - `reset-team` 二次确认 + 自动备份存档
    - 战斗中 UI 列表只读
    - _Requirements: 3.1-3.8_

  - [x] 10.3 实现 InventoryModule
    - 创建 `Cheat/Modules/InventoryModule.cs`，Id = `inventory`，AvailableIn = Field ∪ Minigame，ReadOnlyIn = Combat
    - 实现 op：`search` `give` `give-all`（BatchOperation）`clear-bag` `infinite-use-toggle` `mark-all-collected` `lookup-source`
    - search：复用 `DBLoadCatalog.ItemEntries` 线性筛选，限 500 条
    - InfiniteUse 优先订阅 `EventManager.UseItem`，失败回退每帧 diff `m_itemDic`
    - clear-bag：白名单从 `ConfigStore.Inventory.PreservedTypes` 读，操作前自动备份
    - 视图开关四个：按品质 / 按类型 / 仅持有 / 仅未持有，过滤在 IPC 层完成
    - _Requirements: 5.1-5.8_

  - [x] 10.4 实现 EquipmentModule
    - 创建 `Cheat/Modules/EquipmentModule.cs`，Id = `equipment`，AvailableIn = Field ∪ Minigame，ReadOnlyIn = Combat
    - 实现 op：`list` `unlock-all` `wear-best` `equip` `unload` `set-effect-mul` `refresh-effect` `give-all-equips`
    - wear-best：按 EquipType 分桶后每桶按 m_quality 降序取首个
    - 倍率撤销：记录 Δ 到 `Originals["effectMul." + effectId]`，关闭时反向调用
    - refresh-effect：`EventManager.Send("EquipChange")`
    - _Requirements: 6.1-6.7_

  - [x] 10.5 实现 WuXueModule
    - 创建 `Cheat/Modules/WuXueModule.cs`，Id = `wuxue`，AvailableIn = Field ∪ Minigame，ReadOnlyIn = Combat
    - 实现 op：`list` `unlock-all`（Batch）`set-exp` `max-learned` `unlock-actives` `unlock-passives` `equip-active` `equip-passive` `read-all-secrets`
    - equip-active 路由：先读 `DBLoad.WuXue.Get(id).m_type`(WuXueType) → 调 `SaveData.EquipActive(id)`
    - 满栏由游戏方法自身报错，捕获后 toast 反馈
    - 已读全部秘籍：遍历 WuXue/DanFang/DaZao 各表
    - _Requirements: 4.1-4.9_

  - [x] 10.6 实现 RecipeModule
    - 创建 `Cheat/Modules/RecipeModule.cs`，Id = `recipe`，AvailableIn = Field ∪ Minigame
    - 实现 op：`unlock-danfang` `unlock-dazao` `unlock-recipe` `active-ganwu` `read-all-books` `test-synth`
    - test-synth：`UIManager.OpenUI("LianDanWindow", danFangId)`
    - 四个分组统计：catalog Dic.Count vs SaveData 集合 Count
    - _Requirements: 7.1-7.7_

  - [x] 10.7 实现 HuntingModule
    - 创建 `Cheat/Modules/HuntingModule.cs`，Id = `hunting`，AvailableIn = Field ∪ Minigame
    - 实现 op：`unlock-fish` `unlock-hunt` `fish-must-catch-toggle` `hunt-must-hit-toggle` `max-animal-exp` `feed-animal` `set-fish-rod` `set-hunt-bow`
    - 钓鱼必中：在 FishWindow 实例上扫候选字段 `m_fishingState/m_progress/m_result`，写入 `successValueCandidates: [0,1,2,3]` 中第一个生效值
    - 字段定位失败按 R18.8 处理：写日志、禁用对应开关、不影响游戏
    - _Requirements: 8.1-8.7_

  - [x] 10.8 实现 NpcModule
    - 创建 `Cheat/Modules/NpcModule.cs`，Id = `npc`，AvailableIn = Field，ReadOnlyIn = Combat
    - 实现 op：`list`（14 字段） `set-favo-one` `set-favo-all`（Batch 每帧 20）`revive` `set-money` `robe` `set-camp` `show-all-hidden`
    - revive：`m_deaded=false` `m_show=true` + `EventManagerProxy.TrySendAny(["NpcChange","NpcShowChange","NpcRefresh"], npcId)`
    - 钳制：m_money ∈ [0, 9999999]
    - _Requirements: 9.1-9.9_

  - [x] 10.9 实现 FactionModule
    - 创建 `Cheat/Modules/FactionModule.cs`，Id = `faction`，AvailableIn = Field，ReadOnlyIn = Combat
    - 实现 op：`list`（含成员数缓存） `join-one` `leave-one` `join-all` `change-group-favo`
    - leave-one 弹二次确认警告"剧情卡死"
    - 写 m_campHash 统一传装箱 `Enum.ToObject(NpcCamp, intValue)`
    - _Requirements: 10.1-10.6_

  - [x] 10.10 实现 TaskModule
    - 创建 `Cheat/Modules/TaskModule.cs`，Id = `task`，AvailableIn = Field，ReadOnlyIn = Combat
    - 实现 op：`list` `receive` `complete` `fail` `complete-main`（Batch）`complete-side`（Batch）`clear-failed` `unlock-all-dialogs`
    - complete 自动补 Receive 语义
    - 主线/支线 branch 判定：`OnRegisterCore` 时按 m_branch 分组按计数排序，少的一组为主线候选；用户可在 UI 切换映射
    - _Requirements: 11.1-11.9_

  - [x] 10.11 实现 ShopModule
    - 创建 `Cheat/Modules/ShopModule.cs`，Id = `shop`，AvailableIn = Field，ReadOnlyIn = Combat，TickIntervalMs = 1000（仅 InfiniteShopStock 开时）
    - 实现 op：`refresh-all` `refresh-one` `infinite-stock-toggle`
    - InfiniteShopStock：每秒遍历 m_npcDic 全部 NPC，每帧分批 20 个，<99 则补到 99
    - _Requirements: 12.1, 12.2, 12.6_

  - [x] 10.12 实现 EconomyModule
    - 创建 `Cheat/Modules/EconomyModule.cs`，Id = `economy`，AvailableIn = Field，ReadOnlyIn = Combat
    - 实现 op：`set-currency` `add-npc-money` `claim-all-post`
    - 货币 ID 来自 `ConfigStore.CurrencyIds`，最多 5 个；id 不存在于 DBLoad.Item.Dic 时降级为空
    - _Requirements: 12.3, 12.4, 12.5, 12.7_

  - [x] 10.13 实现 TimeModule
    - 创建 `Cheat/Modules/TimeModule.cs`，Id = `time`，AvailableIn = Field，ReadOnlyIn = Combat，TickIntervalMs = 1000（FreezeTime/SkipBehaviorCost 时收紧到 16ms）
    - 实现 op：`freeze-toggle` `add-hour` `add-day` `add-minute` `set-turn` `infinite-tili-toggle` `clear-delay-events` `skip-behavior-cost-toggle` `subscribe-time-tick`
    - FreezeTime：OnEnter 拍快照 → 每帧写回 `m_gameTime/m_realTime/m_turn`
    - InfiniteTiLi：每秒写 `m_tiLi=999`
    - clear-delay-events：清空 6 个延迟字典
    - time-tick 事件 1Hz 推送，关闭面板停推
    - _Requirements: 13.1-13.7_

  - [x] 10.14 实现 MapModule
    - 创建 `Cheat/Modules/MapModule.cs`，Id = `map`，AvailableIn = Field，ReadOnlyIn = Combat
    - 实现 op：`list-scenes` `teleport` `show-all-res` `show-all-monsters` `open-all-treasures`（Batch）`unlock-all-scenes` `bookmark-add/remove/list`
    - teleport：`SceneMgr.LoadScene(sceneEnum, callback, false)`，回调中写 `m_pos`；战斗中拒绝并提示"战斗中无法传送"
    - bookmarks 持久化到 `ConfigStore.MapBookmarks`，上限 20，超限拒绝
    - _Requirements: 14.1-14.8_

  - [x] 10.15 实现 AchievementModule
    - 创建 `Cheat/Modules/AchievementModule.cs`，Id = `achievement`，AvailableIn = Field ∪ Menu
    - 实现 op：`unlock-all-achieve`（Batch）`collect-items` `collect-props` `collect-mats` `collect-fish-hunt` `read-all-books` `unlock-guides` `set-point` `refresh-steam`
    - CompleteAchieve 前先 `AchieveCompleted(id)` 检查，避免重复触发 Steam API
    - 不可逆操作前 toast 提示"该操作不可撤销"
    - _Requirements: 19.1-19.9_

- [x] 11. Combat 状态业务模块
  - [x] 11.1 实现 CombatModule（基础控制）
    - 创建 `Cheat/Modules/CombatModule.cs`，Id = `combat`，AvailableIn = Combat，TickIntervalMs = 16
    - 实现 op：`heal-all` `enemy-one-hp` `kill-enemy` `move-role` `instant-win` `instant-lose` `skip-enemy` `restart` `cancel`
    - 实现开关：`PlayerInvincible` `EnemyOneShot` `InfiniteMp` `NoCooldown` `InfiniteMove` `GuaranteedCrit` `GuaranteedEva` `NoActionCost` `ShowCombatLog`
    - PlayerInvincible：每帧把友方 Role 的 m_curHp 重置为 m_maxHp，m_shield 维持配置值
    - EnemyOneShot：监听 m_actionRole 变化，行动开始时设 m_damage=999999，结束时恢复
    - 行动开始/结束检测：缓存上一帧 m_actionRole 引用做 diff
    - 战斗结束 OnSessionExit(Combat) 自动 Revert
    - _Requirements: 15.1-15.10, 17.1-17.9_

  - [x] 11.2 实现 Combat 实时数据帧推送
    - 在 CombatModule.Tick 中每 200ms 推 `combat-tick` 事件
    - payload 含 actionRoleId/turn/roles[]，每个 role 含 id/name/camp/curHp/maxHp/curMp/maxMp/buffCount/flags
    - 单帧 ≤ 64 个 role，超过标 `truncated: true`
    - _Requirements: 17.7_

  - [x] 11.3 实现 Combat 战斗日志
    - ShowCombatLog 开启时优先订阅 `Role.OnAddBuff/OnRemoveBuff/AttackToRole`（FieldInfo + Delegate.Combine）
    - 兜底：每帧 diff 每个 role 的 m_buffs，差集生成 combat-log 条目
    - 50ms 合批一次推送
    - _Requirements: 17.6_

  - [x] 11.4 实现 CombatBuffModule
    - 创建 `Cheat/Modules/CombatBuffModule.cs`，Id = `combat-buff`，AvailableIn = Combat，TickIntervalMs = 16（仅 ImmuneAllDebuff 开时）
    - 实现 op：`list-buffs` `add-buff` `clear-debuffs` `clear-buffs` `clear-control` `add-all-control` `add-buffs-batch`
    - clear-control 清 6 个 bool 字段；add-all-control 设 5 个 + 调 AddBuff（buff 缺失时跳过）
    - ImmuneAllDebuff：每帧扫我方 m_buffs 移除 `Type==BuffType.De*` 的 BuffInfo
    - _Requirements: 16.1-16.8_

- [x] 12. Minigame 状态业务模块
  - [x] 12.1 实现 MinigameModule
    - 创建 `Cheat/Modules/MinigameModule.cs`，Id = `minigame`，AvailableIn = Minigame，TickIntervalMs = 100
    - 实现开关：`LianDanBestQuality` `DaZaoBestQuality` `EatNoCost` `XiuLianFinish` `ChessAutoWin` `FishHuntMaxReward`
    - 每个窗口在 OnEnter 时通过 `UIManagerProxy.GetWindow` 拿实例，扫候选字段表（`m_quality/m_score/m_progress/m_result` 等），匹配第一个写入"最高"常量
    - EatNoCost：订阅 EatWindow 物品消耗事件，失败兜底 diff `m_itemDic` 回填
    - 字段定位失败按 R18.8 处理：写日志、禁用对应开关、不影响游戏
    - 每 100ms 扫描 7 个窗口，推送 `active-minigame` 事件给 UI
    - _Requirements: 18.1-18.8_

- [x] 13. Web UI 端 IPC 适配与 Panel 集成
  - [x] 13.1 实现 Web UI 端的 CheatControlBlock 客户端
    - 在 jingu-cheat-overlay 已交付的 Web UI 渲染层基础上新增 `Web/cheat-ipc.js` 客户端
    - 实现 ring buffer 读写：通过 Browser ↔ Native bridge 把 8MB MMF 段映射到 ArrayBuffer
    - 实现请求 / 响应配对（correlationId）、事件订阅 dispatcher
    - _Requirements: 23.1, 23.5_

  - [x] 13.2 接入 22 个模块面板的 IPC 调用
    - 为每个模块 Id 实现一个 JS 模块（`Web/panels/player.js` `Web/panels/inventory.js` 等）
    - 复用 jingu-cheat-overlay 已交付的 TRICKER 浮窗框架渲染面板控件（开关 / 滑条 / 按钮 / 列表）
    - 模块面板按 SessionState 自动启用 / 禁用（监听 `session-changed` 事件）
    - _Requirements: 1.1, 1.2, 1.3, 1.4, 1.5_

  - [x] 13.3 实现进度条 / Toast / Banner / 健康降级 UI
    - 顶部 banner 区接收 `health-changed` `bannerLevel=Warning` 等事件
    - 进度条接收 `batch-progress`，含取消按钮调 `Batch.Cancel(batchId)`
    - Toast 队列按级别（Info/Warning/Error）渲染，3s/5s/8s 自动消失
    - _Requirements: 1.7, 24.3, 24.4, 24.6_

  - [x] 13.4 实现热键录制 UI 与冲突处理
    - 热键面板接收 `hotkey-conflict` 事件弹"是否替换"对话框
    - QuickBar 长按 1 秒接收 `quickbar-edit` 事件弹"修改/清除"菜单
    - _Requirements: 22.2, 22.6_

  - [x] 13.5 实现 Profile 切换 UI
    - 配置面板下拉框列出 default + Profile1..Profile5
    - 切换调 `config.switch-profile`，监听 `profile-changed` 事件刷新所有面板（panel-binder 自动 read-back）
    - 导入 / 导出按钮调 `config.import` `config.export`
    - 启动时拉每个出现过的模块 `get-state` 把后端 config 字段回填到 UI（data-ipc-state-key）
    - _Requirements: 23.4, 23.5, 23.6_

- [x] 14. 集成与端到端验证
  - [x] 14.1 实现钳制不溢出与配置一致性属性测试
    - **Property 10: 输入钳制不溢出**
    - FsCheck 生成 v ∈ Int32 全域，验证：m_hp ∈ [0,999999] 或 [0,Int32.Max]、NpcInfo.m_money ∈ [0,9999999]、m_wuXueExpDic[id] ∈ [0,999999]，钳制后不溢出目标类型
    - 实现：`tests/JinguCheat.Overlay.Tests/BoundaryClampPropertyTests.cs`
    - **Validates: Requirements 2.6, 4.3, 9.5, 12.5**

  - [x] 14.2 集成测试：完整 Field 流程
    - 在 `tests/JinguCheat.Overlay.Tests/IntegrationFlowTests.cs` 中实现 IntegrationFakeSaveManager / IntegrationFakeFightGamePlay / IntegrationFakeSceneMgr fake 单例
    - 验证 Boot → Field 切换全过程：模块 OnSessionEnter 快照 → 写操作 → Revert 正确还原
    - 覆盖 R1.2、R1.7、R1.8
    - _Requirements: 1.2, 1.7, 1.8_

  - [x] 14.3 集成测试：Combat 进入与退出
    - 模拟 `Fight.GamePlay.Instance` 由 null 变非 null 触发 SessionState.Combat
    - 验证 Field+Combat 双可用模块在切换时不被 Exit/Enter（R1.3 只读保留）；仅 Combat 模块 OnSessionEnter 拍快照
    - 战斗结束（m_actionRole=null）回到 Field、Dispose 时所有模块 Revert
    - 覆盖 R1.3、R15-R17
    - _Requirements: 1.3, 15.1-15.10, 16.1-16.8, 17.1-17.9_

  - [x] 14.4 集成测试：Profile 切换 round-trip
    - 模拟 22 个模块全部启用 + 任意配置 → SwitchProfile → 验证全部模块 Snapshot/Restore 完成且无信息丢失
    - PerformanceBudgetTests 验证耗时 < 500ms（预算 100ms × 5 余量）
    - 覆盖 R23.6
    - _Requirements: 23.6_

  - [x] 14.5 集成测试：紧急关闭
    - 启用 5 个模块 + 触发 EmergencyDisable
    - 验证全部模块 Revert 完成，emergencyFlag 共享标志位置 1
    - 覆盖 R24.7
    - _Requirements: 24.7_

  - [x] 14.6 集成测试：Assembly hash 不匹配
    - 在 `KnownAssemblyHashes` 为空时启动，验证 Banner 推送（AssemblyCompatibilityCheckTests）+ 全部模块依旧可启用（IntegrationFlowTests.AssemblyHashMismatch_DoesNotBlockModuleRegistration）
    - 覆盖 R24.1
    - _Requirements: 24.1_

  - [x] 14.7 端到端冒烟脚本（手动）
    - 在 `docs/CheatFeaturesSmokeTest.md` 编写 11 步冒烟脚本（按 design §Testing Strategy）
    - 每个里程碑发版前完整跑一轮，覆盖 Boot→Menu / Field 模块启用 / 玩家锁血 / 物品发放 / 任务完成 / Combat 无敌 / 战斗结束回滚 / 炼丹最高品质 / Profile 切换 / 紧急关闭 / 退出干净
    - _Requirements: 1.1-1.8, 2.1-2.5, 5.2, 11.3, 15.1, 18.1, 23.6, 24.7_

  - [x] 14.8 性能预算验证
    - 实现 `tests/JinguCheat.Overlay.Tests/PerformanceBudgetTests.cs`：
      - Profile 切换 22 模块 < 500ms（预算 100ms × 5 余量）
      - ConfigStore.Flush < 250ms（预算 50ms × 5 余量）
      - ModuleBase.Tick 平均 < 0.5ms（预算 0.1ms × 5 余量）
      - 5 次 Profile 切换 round-trip < 1s
    - Combat 满载 Tick / IPC 搜索 500 条 / 批量 4000 个 id 由真机冒烟 + 现有 BatchOperationRunnerTests / ItemSearchIndexTests 间接覆盖
    - _Requirements: 23.6, 24.6, 24.7, 24.8_

- [x] 15. Checkpoint - 业务功能层最终联调
  - [x] 全部 975 个单元 / 集成 / 属性测试通过（dotnet test）
  - [x] 修复 FrameRateLimiter / EnumParser 两处既有回归（30fps 阈值 + numeric 串 trim）
  - [x] task 1-14 全部子项已勾完（87/87，含 13.5 read-back / 14.x 集成测试）
  - [~] 在真实游戏内完整跑一遍 §14.7 端到端冒烟脚本（依赖游戏环境，需用户手动）



## Task Dependency Graph

```mermaid
graph TD
  T1[1. 项目骨架与核心接口] --> T2[2. Game_Bridge 反射层]
  T2 --> T3[3. SaveManagerWrapper 与 DBLoadCatalog]
  T1 --> T4[4. IPC 控制块与帧协议]
  T1 --> T5[5. 配置存储与 Profile 管理]
  T2 --> T6[6. CheatModuleBase 与会话状态机]
  T3 --> T6
  T4 --> T6
  T5 --> T6
  T6 --> T7[7. BatchOperationRunner 与紧急关闭]
  T6 --> T8[8. HotkeyProfile 与快捷栏]
  T5 --> T8
  T6 --> T9[9. 全局可用模块 Menu ∪ All]
  T7 --> T9
  T6 --> T10[10. Field 状态业务模块]
  T7 --> T10
  T3 --> T10
  T6 --> T11[11. Combat 状态业务模块]
  T7 --> T11
  T6 --> T12[12. Minigame 状态业务模块]
  T4 --> T13[13. Web UI 端 IPC 适配与 Panel 集成]
  T9 --> T13
  T10 --> T13
  T11 --> T13
  T12 --> T13
  T8 --> T13
  T9 --> T14[14. 集成与端到端验证]
  T10 --> T14
  T11 --> T14
  T12 --> T14
  T13 --> T14
  T14 --> T15[15. Checkpoint 联调]
```

关键依赖路径：
- **T1 → T2 → T3 → T6** 是核心主干。Game_Bridge / SaveManagerWrapper / DBLoadCatalog 不就绪，模块基类无法落地
- **T4（IPC）与 T5（Config）** 可与 T2/T3 并行开发，最终在 T6 汇合到 CheatContext
- **T9/T10/T11/T12** 四组模块互不依赖，可在 T7 完成后按团队规模并行
- **T13（Web UI）** 与每组模块面板 1:1 对应，模块完成后即可对接，不必等全部模块就绪
- **T14（集成验证）** 必须在所有模块与 UI 完成后启动；属性测试（T2.6/2.7、T4.6、T5.5/5.6、T6.8-6.12、T7.4、T9.5/9.6、T14.1）穿插在对应组件之后，不集中堆到末尾

### 并行执行波次

```json
{
  "waves": [
    { "wave": 1, "tasks": ["1"] },
    { "wave": 2, "tasks": ["2", "4", "5"] },
    { "wave": 3, "tasks": ["3"] },
    { "wave": 4, "tasks": ["6"] },
    { "wave": 5, "tasks": ["7", "8"] },
    { "wave": 6, "tasks": ["9", "10", "11", "12"] },
    { "wave": 7, "tasks": ["13"] },
    { "wave": 8, "tasks": ["14"] },
    { "wave": 9, "tasks": ["15"] }
  ]
}
```


## Notes

### 与 jingu-cheat-overlay 的边界

本 spec 不修改 `OverlaySharedBlock` 渲染段，新增独立的 `CheatControlBlock`（`Local\JinguCheat.Cheat.Control`，约 8 MB，含三段 ring buffer：req 2 MB / resp 2 MB / event 4 MB）。`MainThreadDispatcher` `HotkeySystem` `JinguCheatComponent` 三处与现有代码的集成点严格遵循"追加调用、不改签名"原则，保证已交付 M1–M7 的回归不受影响。

### 反射风险与降级路径

游戏更新可能导致 `SaveData.m_hp` 之类字段名漂移。`ReflectionCache._knownMissing` 与 `HealthReport` 共同提供两道防护：
1. 单符号失效 → 该模块依赖率 < 80% → `OnSessionEnter` 拒绝启用 → UI 显示降级标记
2. 单帧 Tick 异常 ≥ 3 次 → 模块永久熔断直到重启 → toast 通知用户

任何反射失败都不能让游戏进程崩溃。任务清单中所有"可缺失"符号（如 `EventManager.NpcChange` `DBLoad.Mat` `DBLoad.GanWu`）均使用候选名重试 + 静默跳过模式实现。

### 跨档不可逆操作

`GlobalData.m_achieveHash` 写入会触发 Steam API 解锁成就，**不可撤销**。AchievementModule 的"一键全成就" `unlock-all-achieve` 必须先弹 toast 警告"该操作不可撤销"且要求用户在 UI 二次确认。集合层快照仅记录"哪些 id 是修改器加进去的"，Revert 时仅移除 id（Steam 那边无法回滚）。

### 主线程派发协议

修改器与游戏的全部交互必须遵守"读可在任意线程，写必须切回 Unity 主线程"。`GameBridge.WriteField/Invoke` 异步入口已封装 `MainThreadDispatcher.Schedule`，调用方按 fire-and-forget 处理。仅在已知主线程栈（Tick / OnSessionEnter / 主线程触发的 Handle）时可调用 `WriteFieldSync/InvokeSync`。

### 测试基础设施

属性测试使用 FsCheck.Xunit，每个 `[Property]` 至少 100 轮迭代。游戏内对象（`SaveData` / `Role`）在测试环境不可用，需在 `tests/JinguCheat.Cheat.Tests/` 维护一组 mock 类型（`FakeSaveData` `FakeRole` `FakeFightGamePlay`），让 `GameBridge` / `SaveManagerWrapper` 跑通全部读写路径。集成测试运行在 .NET Framework 4.7.2 环境下，IPC 用 in-memory ring buffer 替代真实 MMF。

### 命名与文件组织约束

- 所有 C# 文件命名采用大驼峰（`PlayerModule.cs` `ReflectionCache.cs`）
- 不创建新的 .csproj，全部新代码挂在 `src/JinguCheat.Overlay/JinguCheat.Overlay.csproj` 下
- 复用现有 Newtonsoft.Json 依赖处理 JSON 序列化，禁止引入新 NuGet 包（除非测试项目独立）
- 每次改动后需通过 `Get-Content + Out-File` 的 PowerShell 操作避免乱码（apply patch 优先，禁止用 cmd 重定向写入中文）
