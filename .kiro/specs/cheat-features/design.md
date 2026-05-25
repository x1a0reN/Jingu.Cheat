# Design Document: Cheat Features

## Overview

本设计文档描述"今古群侠传"修改器**业务功能层**的技术实现方案。

本 spec 在 [`jingu-cheat-overlay`](../jingu-cheat-overlay/design.md) 已交付的渲染管线之上构建，UI 管线（winhttp 注入 / Mono Embedding / CefSharp 离屏 / DX11 Hook / IPC / TRICKER 浮窗）直接复用，本文档专注于**用户面板每个开关、滑条、按钮按下去之后到底如何与 `Assembly-CSharp.dll` 内存交互**这一层。

### 设计目标

- **零侵入**：不修改 `Assembly-CSharp.dll`、不替换游戏 DLL、不依赖 Harmony，全部能力来自反射 + 主线程派发
- **高稳定**：任何反射失败、字段名漂移、单模块异常都不能拖垮游戏进程；连续异常自动熔断
- **可回滚**：每个 Cheat_Module 进入启用状态前必须快照原值，关闭或异常时回滚
- **状态感知**：模块按会话状态（Boot / Menu / Field / Combat / Minigame）自动启用 / 禁用，UI 上禁止用户在错误的场景里点危险操作
- **配置可移植**：所有开关、热键、书签、反射快捷路径序列化为单个 JSON 文件，支持 Profile 切换与导入导出
- **与 UI 管线解耦**：业务层只通过 IPC 与 Web_UI 交互，业务模块不持有 CEF / DX11 / 共享内存渲染区任何引用

### 与 jingu-cheat-overlay 的边界

| 维度 | jingu-cheat-overlay（已交付） | cheat-features（本 spec） |
|------|------|------|
| 关注点 | UI 怎么显示、怎么吃输入 | 用户操作如何落到游戏内存 |
| 主要组件 | OverlayManager / WebRenderEngine / SharedMemoryBridge / NativeOverlay / HotkeySystem / InputRouter | Cheat_Manager / Cheat_Module / Game_Bridge / DBLoad_Catalog / Save_Manager_Wrapper / Config_Store |
| 共享内存使用 | 帧像素双缓冲（OverlaySharedBlock） | 业务请求 / 响应控制帧（新增 CheatControlBlock） |
| 主线程派发 | Camera.onPreCull / SceneManager.sceneLoaded / RenderPipelineManager.beginCameraRendering | 复用 MainThreadDispatcher.Schedule |
| 热键 | Home 键 toggle Overlay | 复用 HotkeySystem，注册新功能 ID |


## Architecture

### 系统分层

```mermaid
graph TB
    subgraph "Web UI 层（CefSharp 离屏，由 jingu-cheat-overlay 提供）"
        WUI[Web Panels<br/>玩家/队友/物品/装备/...]
    end

    subgraph "IPC 层"
        SMB[SharedMemoryBridge<br/>jingu-cheat-overlay 现有]
        CCB[CheatControlBlock<br/>本 spec 新增]
    end

    subgraph "业务功能层（cheat-features，本 spec）"
        CM[Cheat_Manager<br/>会话状态机 + 调度器]

        subgraph "基础设施"
            GB[Game_Bridge<br/>反射缓存 + 主线程派发包装]
            DBC[DBLoad_Catalog<br/>静态表只读快照]
            SMW[Save_Manager_Wrapper]
            CS[Config_Store<br/>JinguCheat.Cheats.json]
            HP[Hotkey_Profile<br/>复用 HotkeySystem]
        end

        subgraph "Cheat Modules（每个 Requirement 至少一个）"
            PM[Player_Module]
            TM[Team_Module]
            IM[Inventory_Module]
            EM[Equipment_Module]
            WM[WuXue_Module]
            RM[Recipe_Module]
            HM[Hunting_Module]
            NM[NPC_Module]
            FM[Faction_Module]
            TKM[Task_Module]
            SM[Shop_Module]
            ECM[Economy_Module]
            TIM[Time_Module]
            MM[Map_Module]
            CBM[Combat_Module]
            CBFM[Combat_Buff_Module]
            MGM[Minigame_Module]
            AM[Achievement_Module]
            GMC[GM_Console]
            RFC[Reflection_Console]
        end
    end

    subgraph "Unity 主线程"
        MTD[MainThreadDispatcher<br/>jingu-cheat-overlay 现有]
    end

    subgraph "游戏（Assembly-CSharp.dll）"
        SAVE[SaveManager / SaveData / GlobalData]
        FIGHT[Fight.GamePlay / Role / BuffManager]
        SCENE[SceneMgr / UIManager / EventManager]
        DB[DBLoad.* 静态数据表]
    end

    WUI <-->|JS bridge| CCB
    CCB <-->|读写| SMB
    SMB <--> CM
    CM --> PM & TM & IM & EM & WM & RM & HM & NM & FM & TKM & SM & ECM & TIM & MM & CBM & CBFM & MGM & AM & GMC & RFC
    PM & TM & IM & EM & WM & RM & HM & NM & FM & TKM & SM & ECM & TIM & MM & CBM & CBFM & MGM & AM & GMC & RFC --> GB
    PM & TM & IM & EM & WM & RM & HM & NM & FM & TKM & SM & ECM & TIM & MM & CBM & CBFM & MGM & AM & GMC & RFC --> DBC
    SMW --> GB
    CM --> CS
    CM --> HP
    GB -->|反射| SAVE & FIGHT & SCENE & DB
    GB -->|写操作| MTD
    MTD -->|主线程回调| SAVE & FIGHT & SCENE
```

### 关键集成点（与 jingu-cheat-overlay 对接）

| 现有组件 | 本 spec 接入方式 |
|----------|------------------|
| `JinguCheatComponent.Awake` | 在 `OverlayManager.Initialize` 完成后追加 `Cheat_Manager.Initialize`，作为最后一个子系统 |
| `JinguCheatComponent.Update` | 在 `OverlayManager.UpdateFrame` 之后调用 `Cheat_Manager.Tick`，每帧驱动会话状态机和模块 Tick |
| `JinguCheatComponent.OnDestroy` | 先于 `OverlayManager.Dispose` 调用 `Cheat_Manager.Dispose`，确保业务回滚发生在 UI 关闭前 |
| `MainThreadDispatcher.Schedule` | `Game_Bridge` 内所有写操作必须经此派发，禁止直接在 IPC 回调线程改 `SaveData` |
| `SharedMemoryBridge` | 新增独立的 `CheatControlBlock` 共享段（与渲染帧段并列，互不干扰），承载请求/响应/事件流 |
| `HotkeySystem` | 业务层通过 `Hotkey_Profile.RegisterAction(actionId, defaultKey, handler)` 把功能注册进去；不重写一套 |
| `InputRouter` | 业务层不直接读输入；快捷条按键由 `HotkeySystem` 派发到对应 `Cheat_Module` |
| `PluginPaths.PluginRoot` | 配置文件 `JinguCheat.Cheats.json` 与日志位于此目录下 |

### 目录结构（src/JinguCheat.Overlay/）

```
Cheat/                           ← 本 spec 新增根目录
├── CheatManager.cs              Cheat_Manager 主实现
├── CheatModuleBase.cs           Cheat_Module 抽象基类
├── SessionState.cs              会话状态枚举与判定
├── ICheatModule.cs              模块接口
├── ModuleHealthCheck.cs         健康检查与熔断
├── GameBridge/
│   ├── GameBridge.cs            反射缓存核心
│   ├── ReflectionCache.cs       Type/Field/Method 缓存
│   ├── SaveManagerWrapper.cs    SaveManager / SaveData / GlobalData 强类型代理
│   ├── DBLoadCatalog.cs         50+ 静态表只读快照
│   ├── DBLoadAccessor.cs        反射读取 DBLoad.*.Dic 的统一入口
│   └── EventManagerProxy.cs     EventManager.Send 包装
├── Modules/
│   ├── PlayerModule.cs
│   ├── TeamModule.cs
│   ├── InventoryModule.cs
│   ├── EquipmentModule.cs
│   ├── WuXueModule.cs
│   ├── RecipeModule.cs
│   ├── HuntingModule.cs
│   ├── NpcModule.cs
│   ├── FactionModule.cs
│   ├── TaskModule.cs
│   ├── ShopModule.cs
│   ├── EconomyModule.cs
│   ├── TimeModule.cs
│   ├── MapModule.cs
│   ├── CombatModule.cs
│   ├── CombatBuffModule.cs
│   ├── MinigameModule.cs
│   ├── AchievementModule.cs
│   ├── GmConsoleModule.cs
│   └── ReflectionConsoleModule.cs
├── Ipc/
│   ├── CheatControlBlock.cs     共享内存控制帧布局
│   ├── CheatIpcServer.cs        请求/响应 router
│   ├── CheatRequest.cs          请求帧定义
│   ├── CheatResponse.cs         响应帧定义
│   └── CheatEventStream.cs      事件流（200ms 战场推送 / LiveWatch / 进度条）
├── Config/
│   ├── ConfigStore.cs           JinguCheat.Cheats.json 持久化
│   ├── CheatConfigSchema.cs     schema 定义
│   ├── ProfileManager.cs        Profile1..5 切换
│   └── ConfigMigrator.cs        schemaVersion 迁移
├── Hotkey/
│   ├── HotkeyProfile.cs         功能 ID → KeyCode 映射
│   └── QuickBar.cs              战斗快捷条
└── BatchOp/
    ├── BatchOperation.cs        批量操作抽象（分帧执行 + 进度回调）
    └── EmergencyDisable.cs      Shift+Home 紧急关闭
```


## Components and Interfaces

### 1. SessionState（会话状态机）

会话状态决定每个 `Cheat_Module` 的 UI 是启用、只读还是禁用。状态由 `Cheat_Manager` 在 `Tick` 中按以下优先级判定，每帧最多变更一次：

```csharp
public enum SessionState
{
    Boot,      // SaveManager.Instance 为 null，所有写操作禁止
    Menu,      // 在主菜单：仅存档管理 / 配置 / 反射控制台 / GM 可用
    Field,     // 进入存档（地图、养成场景非小游戏窗口）
    Combat,    // Fight.GamePlay.Instance != null && m_actionRole != null
    Minigame   // LianDanWindow / DaZaoWindow / EatWindow / ... 任一打开
}
```

判定流程（伪代码）：

```csharp
private SessionState Detect()
{
    if (!GameBridge.IsSingletonReady<SaveManager>()) return SessionState.Boot;

    var fight = GameBridge.GetSingletonOrNull<Fight.GamePlay>();
    if (fight != null && GameBridge.ReadField<Role>(fight, "m_actionRole") != null)
        return SessionState.Combat;

    if (UIManagerProxy.AnyMinigameWindowOpened()) return SessionState.Minigame;

    if (SaveManagerWrapper.SaveData != null) return SessionState.Field;

    return SessionState.Menu;
}
```

优先级 `Combat > Minigame > Field > Menu > Boot`。Combat 优先于 Minigame，是因为某些剧情会同时打开小游戏窗口和战斗结算流程。

每个 Cheat_Module 用位掩码 `SessionMask` 声明自己需要哪些状态：

```csharp
[Flags]
public enum SessionMask
{
    None     = 0,
    Boot     = 1 << 0,
    Menu     = 1 << 1,
    Field    = 1 << 2,
    Combat   = 1 << 3,
    Minigame = 1 << 4,
    All      = Menu | Field | Combat | Minigame,   // 不含 Boot
    NotBoot  = All
}
```

### 2. ICheatModule（模块接口）

```csharp
public interface ICheatModule
{
    string Id { get; }                       // 稳定 ID，用于配置、IPC、热键
    string DisplayName { get; }
    SessionMask AvailableIn { get; }         // 模块在哪些状态可用
    SessionMask ReadOnlyIn { get; }          // 模块在哪些状态只读（仅查询不写）
    int TickIntervalMs { get; }              // 0 表示不需要定时 Tick
    IReadOnlyList<string> RequiredSymbols { get; }  // 反射依赖清单，用于 health-check

    void OnRegister(CheatContext ctx);       // 仅一次：注册热键、订阅事件
    void OnSessionEnter(SessionState s);     // 进入可用状态时调用（执行快照）
    void OnSessionExit(SessionState s);      // 离开可用状态时调用（视情况回滚）
    void Tick(long nowMs);                   // TickIntervalMs > 0 时由调度器周期调用
    void Revert();                           // 紧急关闭 / 异常熔断时调用
    HealthReport GetHealth();                // 反射符号可用率
    CheatResponse Handle(CheatRequest req);  // IPC 请求入口（同步返回；耗时操作转 BatchOperation）
    JObject Snapshot();                      // 持久化到 Config_Store
    void Restore(JObject state);             // 从 Config_Store 恢复
}
```

`CheatContext` 是注入对象，包含模块运行所需的全部依赖：

```csharp
public sealed class CheatContext
{
    public GameBridge Bridge { get; }
    public SaveManagerWrapper Save { get; }
    public DBLoadCatalog Catalog { get; }
    public ConfigStore Config { get; }
    public HotkeyProfile Hotkeys { get; }
    public CheatIpcServer Ipc { get; }
    public CheatEventStream Events { get; }
    public BatchOperationRunner Batch { get; }
    public TaggedLogger Log { get; }
}
```

### 3. CheatModuleBase（默认实现）

绝大多数模块共享相同的样板（健康检查计算、Snapshot/Restore 反射、异常熔断计数），抽象到基类：

```csharp
public abstract class CheatModuleBase : ICheatModule
{
    protected CheatContext Ctx { get; private set; }
    private int _consecutiveFailures;
    private bool _trippedOpen;          // 熔断后永久禁用直到重启或手动重置
    private bool _snapshotTaken;
    protected readonly Dictionary<string, object> Originals = new();  // Revert 快照

    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public virtual SessionMask AvailableIn => SessionMask.Field;
    public virtual SessionMask ReadOnlyIn => SessionMask.None;
    public virtual int TickIntervalMs => 0;
    public abstract IReadOnlyList<string> RequiredSymbols { get; }

    public void OnRegister(CheatContext ctx) { Ctx = ctx; OnRegisterCore(); }
    protected virtual void OnRegisterCore() { }

    public void OnSessionEnter(SessionState s)
    {
        if (_trippedOpen) return;
        if (!_snapshotTaken) { TakeSnapshot(); _snapshotTaken = true; }
        try { OnEnter(s); }
        catch (Exception ex) { Trip(ex, "OnSessionEnter"); }
    }

    public void OnSessionExit(SessionState s)
    {
        try { OnExit(s); }
        catch (Exception ex) { Ctx.Log.Exception("OnSessionExit", ex); }
    }

    public void Tick(long nowMs)
    {
        if (_trippedOpen) return;
        try { OnTick(nowMs); _consecutiveFailures = 0; }
        catch (Exception ex)
        {
            _consecutiveFailures++;
            if (_consecutiveFailures >= 3) Trip(ex, "Tick");
            else Ctx.Log.Exception("Tick (#" + _consecutiveFailures + ")", ex);
        }
    }

    public void Revert()
    {
        if (!_snapshotTaken) return;
        try { OnRevert(); _snapshotTaken = false; Originals.Clear(); }
        catch (Exception ex) { Ctx.Log.Exception("Revert", ex); }
    }

    protected virtual void TakeSnapshot() { }
    protected virtual void OnEnter(SessionState s) { }
    protected virtual void OnExit(SessionState s) { }
    protected virtual void OnTick(long nowMs) { }
    protected virtual void OnRevert() { }

    private void Trip(Exception ex, string where)
    {
        _trippedOpen = true;
        Ctx.Log.Exception(Id + " 已熔断（" + where + "）", ex);
        try { OnRevert(); } catch { }
        Ctx.Ipc.PushToast(Id + " 已自动禁用，请查看日志", ToastLevel.Error);
    }

    // Snapshot / Restore / GetHealth / Handle 由具体子类按需重写
    public abstract CheatResponse Handle(CheatRequest req);
    public virtual JObject Snapshot() => new();
    public virtual void Restore(JObject state) { }
    public virtual HealthReport GetHealth() => Ctx.Bridge.CheckSymbols(RequiredSymbols);
}
```

### 4. Cheat_Manager（主控）

```csharp
public sealed class CheatManager : IDisposable
{
    private readonly List<ICheatModule> _modules = new();
    private readonly CheatContext _ctx;
    private SessionState _state = SessionState.Boot;
    private long _lastDetectMs;
    private const int DetectIntervalMs = 100;     // 100ms 内必须感知状态切换

    public bool Initialize(string pluginRoot) { /* 装配 ctx + 注册全部模块 */ }
    public void Tick(long nowMs)                  // 由 JinguCheatComponent.Update 调用
    {
        if (nowMs - _lastDetectMs >= DetectIntervalMs)
        {
            var detected = SessionDetector.Detect(_ctx.Bridge);
            if (detected != _state) TransitionTo(detected);
            _lastDetectMs = nowMs;
        }
        foreach (var m in _modules)
            if (m.TickIntervalMs > 0 && _state.Allows(m, write: !IsReadOnly(m)))
                m.Tick(nowMs);
    }
    public void Dispose() { foreach (var m in _modules) m.Revert(); _ctx?.Dispose(); }
}
```

`TransitionTo` 调用旧状态下可用模块的 `OnSessionExit`、新状态下可用模块的 `OnSessionEnter`，并通过 `CheatEventStream` 推送 `session-changed` 事件给 Web_UI 重新渲染禁用态。

### 5. 模块装配清单

`Cheat_Manager.Initialize` 内固定注册以下 20 个模块（顺序仅影响 Tick 执行顺序，不构成依赖关系）：

| Id | 类 | AvailableIn | ReadOnlyIn | TickIntervalMs |
|----|----|-------------|------------|----------------|
| `save-manager` | `SaveManagerWrapperModule` | All ∪ Menu | — | 0 |
| `config` | `ConfigStoreModule` | All ∪ Menu ∪ Boot | — | 0 |
| `gm-console` | `GmConsoleModule` | All ∪ Menu | — | 0 |
| `reflection-console` | `ReflectionConsoleModule` | All ∪ Menu | — | 200 |
| `player` | `PlayerModule` | Field ∪ Combat ∪ Minigame | Combat | 200 |
| `team` | `TeamModule` | Field ∪ Minigame | Combat | 1000 |
| `inventory` | `InventoryModule` | Field ∪ Minigame | Combat | 0 |
| `equipment` | `EquipmentModule` | Field ∪ Minigame | Combat | 0 |
| `wuxue` | `WuXueModule` | Field ∪ Minigame | Combat | 0 |
| `recipe` | `RecipeModule` | Field ∪ Minigame | Combat | 0 |
| `hunting` | `HuntingModule` | Field ∪ Minigame | Combat | 0 |
| `npc` | `NpcModule` | Field | Combat | 0 |
| `faction` | `FactionModule` | Field | Combat | 0 |
| `task` | `TaskModule` | Field | Combat | 0 |
| `shop` | `ShopModule` | Field | Combat | 1000 |
| `economy` | `EconomyModule` | Field | Combat | 0 |
| `time` | `TimeModule` | Field | Combat | 1000 |
| `map` | `MapModule` | Field | Combat | 0 |
| `combat` | `CombatModule` | Combat | — | 16 |
| `combat-buff` | `CombatBuffModule` | Combat | — | 16 |
| `minigame` | `MinigameModule` | Minigame | — | 100 |
| `achievement` | `AchievementModule` | Field ∪ Menu | — | 0 |


### 6. Game_Bridge（反射缓存层）

`Game_Bridge` 是修改器与游戏内存之间的唯一通道。它解决三个问题：

1. **反射缓慢**：每次 `Type.GetField` / `Method.Invoke` 都要走 MSIL，密集调用会拖累游戏帧率
2. **字段名漂移**：游戏更新可能改字段名，单点失效要能捕获并降级
3. **线程安全**：写操作必须切回 Unity 主线程，调用方不应每处都写 `MainThreadDispatcher.Schedule`

#### 6.1 ReflectionCache：三层 lazy resolve

```csharp
public sealed class ReflectionCache
{
    private readonly Dictionary<string, Type> _types = new();
    private readonly Dictionary<(Type, string), FieldInfo> _fields = new();
    private readonly Dictionary<(Type, string, int), MethodInfo> _methods = new();   // int = param count
    private readonly HashSet<string> _knownMissing = new();   // 已确认不存在的符号

    public Type ResolveType(string fullName);
    public FieldInfo ResolveField(Type owner, string name);
    public MethodInfo ResolveMethod(Type owner, string name, params Type[] paramTypes);

    public bool IsAvailable(string symbolPath);   // "Namespace.Type.field" / "Namespace.Type.method(int,bool)"
    public void MarkUnavailable(string symbolPath);
    public IReadOnlyCollection<string> KnownMissing => _knownMissing;
}
```

关键约束：
- 任何返回 null 的解析路径都把 `symbolPath` 加入 `_knownMissing`，**后续调用立即短路返回**，不重复反射（满足 R24.2）
- `_types` / `_fields` / `_methods` 的命中查询用 `Dictionary` O(1)，未命中走 `Type.GetType` / `GetField(name, BindingFlags.Public | NonPublic | Instance | Static)`
- 解析使用游戏程序集名 `Assembly-CSharp`；为兼容嵌套类（如 `Fight.GamePlay`），fullName 支持点号 + `+`（CLR 嵌套类分隔符），先按原样查，再尝试把最后一个点替换为 `+` 重试

#### 6.2 GameBridge：强类型读写包装

```csharp
public sealed class GameBridge
{
    private readonly ReflectionCache _cache;
    private readonly MonoSingletonProbe _singletons;

    // —— 读 —— 同步，可在任意线程调用（SaveData 多数字段 PoD，读不会触发 Unity 主线程依赖）
    public T ReadField<T>(object instance, string fieldName);
    public T ReadStaticField<T>(string typeFullName, string fieldName);

    // —— 写 —— 异步切主线程，调用方按 fire-and-forget 处理
    public void WriteField(object instance, string fieldName, object value);
    public void WriteStaticField(string typeFullName, string fieldName, object value);

    // —— 调方法 —— 异步切主线程
    public void Invoke(object instance, string methodName, params object[] args);
    public void InvokeStatic(string typeFullName, string methodName, params object[] args);

    // —— 同步主线程版本 —— 仅在已知主线程调用栈（如 Tick）使用
    public void WriteFieldSync(object instance, string fieldName, object value);
    public T InvokeSync<T>(object instance, string methodName, params object[] args);

    // —— 单例 —— 缓存 MonoSingleton<T>.Instance 的 PropertyInfo
    public T GetSingleton<T>() where T : class;          // 失败返回 null
    public bool IsSingletonReady<T>() where T : class;   // = GetSingleton<T>() != null

    // —— Health Check ——
    public HealthReport CheckSymbols(IReadOnlyList<string> symbols);
}
```

`Write*` 系列内部封装：

```csharp
public void WriteField(object instance, string fieldName, object value)
{
    if (instance == null) return;
    var fi = _cache.ResolveField(instance.GetType(), fieldName);
    if (fi == null) return;   // 静默：依赖 health-check 层暴露不可用
    MainThreadDispatcher.Schedule(() => {
        try { fi.SetValue(instance, ConvertIfNeeded(value, fi.FieldType)); }
        catch (Exception ex) { _log.Exception("WriteField " + fieldName, ex); }
    });
}
```

`ConvertIfNeeded` 处理常见的跨类型赋值（`int` → `float`、字符串 → enum、`long` → 各整数宽度），失败抛 `InvalidCastException` 由上层捕获。

#### 6.3 MonoSingletonProbe：单例探测

游戏所有单例继承 `MonoSingleton<T>`，统一通过静态属性 `Instance` 暴露：

```csharp
public sealed class MonoSingletonProbe
{
    private readonly Dictionary<Type, PropertyInfo> _instanceProps = new();

    public T GetInstance<T>() where T : class
    {
        if (!_instanceProps.TryGetValue(typeof(T), out var pi))
        {
            pi = typeof(T).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
              ?? typeof(T).GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.AsPropertyShim();
            _instanceProps[typeof(T)] = pi;
        }
        return pi == null ? null : pi.GetValue(null) as T;
    }
}
```

注意 `Fight.GamePlay` / `BuffManager` / `DamageManager` 这些 `Fight` 命名空间下的单例，在静态字段层级和实例属性层级都可能暴露 `Instance`，探针对两者都做兼容。

#### 6.4 HealthReport 与符号格式

每个模块在 `RequiredSymbols` 中声明依赖，格式遵循下面的语法（受 `Reflection_Console` 路径语法启发，但更严格）：

| 形式 | 示例 | 含义 |
|------|------|------|
| `Type` | `SaveManager` | 仅检查类型存在 |
| `Type.field` | `SaveData.m_hp` | 检查类型 + 字段 |
| `Type.method(arity)` | `SaveData.RecoverPercent(2)` | 检查类型 + 方法 + 形参个数（无重载冲突时即可） |
| `Type.method(T1,T2)` | `SaveData.ChangeItem(int,int,bool)` | 精确签名 |

```csharp
public sealed class HealthReport
{
    public string ModuleId { get; }
    public int Total { get; }
    public int Available { get; }
    public IReadOnlyList<string> Missing { get; }
    public double Rate => Total == 0 ? 1.0 : (double)Available / Total;
}
```

`Cheat_Manager` 在 `OnSessionEnter` 派发前会先读 `HealthReport`：若 `Rate < 0.8` 则不调用模块的 `OnEnter`，直接禁用并通过 IPC 推送 toast（满足 R24.3）。

### 7. SaveManagerWrapper（强类型存档代理）

`SaveData` 字段非常多（见 `.savedata.txt`，60+ 字段、80+ 方法），全部用反射调用太啰嗦。`SaveManagerWrapper` 把高频路径打成强类型 API，低频路径仍走 `GameBridge.ReadField`。

```csharp
public sealed class SaveManagerWrapper
{
    private readonly GameBridge _b;
    public bool IsReady => _b.IsSingletonReady<SaveManager>() && SaveData != null;

    public object SaveDataObj => _b.GetSingleton<SaveManager>() is { } sm
        ? _b.ReadField<object>(sm, "m_saveData") : null;
    public object GlobalDataObj => _b.GetSingleton<SaveManager>() is { } sm
        ? _b.ReadField<object>(sm, "m_globalData") : null;

    // —— 玩家本体（高频）——
    public float Hp { get => Read<float>("m_hp"); set => Write("m_hp", value); }
    public float Mp { get => Read<float>("m_mp"); set => Write("m_mp", value); }
    public float JingLi { get => Read<float>("m_jingLi"); set => Write("m_jingLi", value); }
    public int TiLi { get => Read<int>("m_tiLi"); set => Write("m_tiLi", value); }
    public int Turn { get => Read<int>("m_turn"); set => Write("m_turn", value); }
    public int GameTime { get => Read<int>("m_gameTime"); set => Write("m_gameTime", value); }
    public int RealTime { get => Read<int>("m_realTime"); set => Write("m_realTime", value); }
    public int LeaderId { get => Read<int>("LeaderId"); /* 只读属性 */ }

    // —— 高频集合直访（强类型 IDictionary / IEnumerable<int>）——
    public IDictionary ItemDic => Read<IDictionary>("m_itemDic");
    public IDictionary NpcDic => Read<IDictionary>("m_npcDic");
    public IDictionary CharacterDic => Read<IDictionary>("m_characterDic");
    public IDictionary WuXueExpDic => Read<IDictionary>("m_wuXueExpDic");
    public ICollection CampHash => Read<ICollection>("m_campHash");

    // —— 高频方法 ——
    public void ChangeItem(int id, int delta, bool show = true)
        => _b.Invoke(SaveDataObj, "ChangeItem", id, delta, show);
    public void RecoverPercent(string recoverType, int percent)
        => _b.Invoke(SaveDataObj, "RecoverPercent", EnumValue("RecoverType", recoverType), percent);
    public void AddEffectValue(string effectId, float delta, bool relative)
        => _b.Invoke(SaveDataObj, "AddEffectValue", EnumValue("DBLoad.EffectId", effectId), delta, relative);
    public void Equip(int id) => _b.Invoke(SaveDataObj, "Equip", id);
    public void Unload(int id) => _b.Invoke(SaveDataObj, "Unload", id);
    public void ReceiveTask(int id, bool show = true) => _b.Invoke(SaveDataObj, "ReceiveTask", id, show);
    public void CompleteTask(int id, bool show = true) => _b.Invoke(SaveDataObj, "CompleteTask", id, show);
    public void FailTask(int id, bool show = true) => _b.Invoke(SaveDataObj, "FailTask", id, show);
    public void OpenTreasure(int id) => _b.Invoke(SaveDataObj, "OpenTreasure", id);
    public void AddHour(int hours) => _b.Invoke(SaveDataObj, "AddHour", hours);
    public void RefreshTurn(int delta) => _b.Invoke(SaveDataObj, "RefreshTurn", delta);
    public void SetCharacterInfo(int id, float hpPer, float mpPer)
        => _b.Invoke(SaveDataObj, "SetCharacterInfo", id, hpPer, mpPer);
    public void SetFriendLv(int npcId, int lv) => _b.Invoke(SaveDataObj, "SetFriendLv", npcId, lv);

    // —— SaveManager 自身 ——
    public void QuickSave() => _b.Invoke(_b.GetSingleton<SaveManager>(), "QuickSave");
    public void FixedSave(string name, int slot)
        => _b.Invoke(_b.GetSingleton<SaveManager>(), "FiexedSave", name, slot);
    public IList GetSaves(string saveEnumName)
        => _b.InvokeSync<IList>(_b.GetSingleton<SaveManager>(), "GetSaves", EnumValue("SaveEnum", saveEnumName));
}
```

注意点：
- `EnumValue("DBLoad.EffectId", "Crt")` 通过 `ReflectionCache.ResolveType` + `Enum.Parse` 实现，缓存命中后零开销
- 高频集合返回 `IDictionary` / `ICollection` 而非泛型，避免泛型反射的 `MakeGenericType` 开销；模块自己按 `int` 强转 key 即可
- 所有返回值都接受 `null`（`SaveData == null` 时），调用方负责短路（满足 R2.9 等"SaveData 不可用时不抛异常"约束）

### 8. DBLoad_Catalog（静态表只读快照）

游戏内 50+ 张 `DBLoad.*` 静态表是 `Dictionary<int, *Data>`，Web_UI 需要频繁查询全量来填充下拉、做关键字搜索、做出处反查。每次 IPC 都重新走反射会爆。`DBLoad_Catalog` 在首次访问某张表时反射读出 `m_dic`，原样持有引用并保持只读，后续查询直接走该引用。

```csharp
public sealed class DBLoadCatalog
{
    private readonly Dictionary<string, IDictionary> _tables = new();   // tableName → m_dic
    private readonly GameBridge _b;

    public IDictionary Get(string tableName)   // tableName 如 "DBLoad.Item" / "DBLoad.WuXue"
    {
        if (_tables.TryGetValue(tableName, out var d)) return d;
        var t = _b.Cache.ResolveType(tableName);
        if (t == null) { _tables[tableName] = null; return null; }
        var fi = t.GetField("m_dic", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        var dic = fi?.GetValue(null) as IDictionary;
        _tables[tableName] = dic;
        return dic;
    }

    public IEnumerable<int> Keys(string tableName)
    {
        var d = Get(tableName);
        if (d == null) yield break;
        foreach (var k in d.Keys) yield return (int)k;
    }

    public TData Lookup<TData>(string tableName, int id) where TData : class
        => Get(tableName)?[id] as TData;
}
```

固化的预注册表（启动时探测一次，缺失项写日志但不阻塞）：

```
DBLoad.Item / DBLoad.Equip / DBLoad.WuXue / DBLoad.Skill / DBLoad.Passive
DBLoad.DanFang / DBLoad.DaZao / DBLoad.Recipe / DBLoad.Buff / DBLoad.Task
DBLoad.Dialog / DBLoad.WanderDialog / DBLoad.Book / DBLoad.Achieve / DBLoad.Guide
DBLoad.Prop / DBLoad.Mat / DBLoad.Fish / DBLoad.Hunt / DBLoad.Animal
DBLoad.AnimalFood / DBLoad.Npc / DBLoad.Monster / DBLoad.Character / DBLoad.Scene
DBLoad.Reward / DBLoad.PointAttribute / DBLoad.PointLv / DBLoad.GanWu
DBLoad.GiftType / DBLoad.GiftId / DBLoad.Level / DBLoad.BaoXiang ...
```

`DBLoadAccessor` 在 `Inventory_Module` 等需要"按名称模糊搜索"的场景上层封装：把 `ItemData.m_name` 抽出来构建 `(id, lowerName, quality, type)` 元组列表，缓存于内存，搜索按 `Contains` 线性扫描即可（数据量 4 位数，单次 < 5ms）。

#### Catalog 与 SaveData 字典共享内存模型

非常重要：`m_dic` 引用是游戏自己的 `Dictionary<int,*Data>`，**修改器不能写**。所有写操作必须走 `SaveData.*` 字段，不要往 `DBLoad.*.m_dic` 里塞东西，否则会把游戏静态表污染到下次重启之前。


### 9. IPC 协议（CheatControlBlock + 帧结构）

#### 9.1 与现有 OverlaySharedBlock 的关系

`jingu-cheat-overlay` 的 `OverlaySharedBlock` 占用了一段共享内存承载像素帧双缓冲。本 spec **不复用那段内存**，而是新分配一段独立的 `CheatControlBlock`，避免业务请求的小帧打断像素帧的双缓冲切换。

```
┌─ OverlaySharedBlock ─────────────────────┐  ← jingu-cheat-overlay
│ header(64) + control(64) + bgra*2(15.8MB)│
└──────────────────────────────────────────┘

┌─ CheatControlBlock ──────────────────────┐  ← cheat-features 新增
│ header(64) + reqRing(2MB) + respRing(2MB)│
│            + eventRing(4MB)              │
└──────────────────────────────────────────┘
```

为什么用 ring buffer 而不是 OverlaySharedBlock 那种双缓冲：业务消息**频率低、长度可变、对实时性要求弱**（200ms 量级足够），ring buffer 更适合多请求堆积、无丢失。像素帧那种"上一帧的画面无所谓被覆盖"才适合双缓冲。

#### 9.2 共享段布局

```cpp
#pragma pack(push, 1)
struct CheatControlHeader {
    uint32_t magic;           // 'JCCB' = 0x42434A43
    uint32_t version;         // = 1
    uint32_t totalSize;
    uint32_t reqRingOffset;
    uint32_t reqRingSize;     // = 2 * 1024 * 1024
    uint32_t respRingOffset;
    uint32_t respRingSize;    // = 2 * 1024 * 1024
    uint32_t eventRingOffset;
    uint32_t eventRingSize;   // = 4 * 1024 * 1024

    // 进度条与紧急标志
    volatile uint32_t batchInProgress;   // 0/1
    volatile uint32_t batchPercent;      // 0..100
    volatile uint32_t batchCancelRequested;
    volatile uint32_t emergencyDisable;  // 写 1 触发紧急关闭

    uint32_t reserved[6];
};

struct RingHeader {
    volatile uint64_t writeSeq;
    volatile uint64_t readSeq;
    uint32_t capacity;
    uint32_t reserved;
    // payload 跟在 header 之后
};
#pragma pack(pop)
```

`writeSeq` / `readSeq` 都是无界单调自增计数器，物理 offset = `seq % capacity`。读端通过比较 `readSeq < writeSeq` 判断有新帧；写端不做覆盖检测（业务帧很小，2MB ring 足以容纳数百帧未读积压，正常用法不会溢出）。

#### 9.3 帧格式（统一头）

每个请求 / 响应 / 事件帧都以下面的统一头开始，body 是 UTF-8 JSON：

```cpp
struct CheatFrameHeader {
    uint32_t length;        // 包含 header + body 的总字节数
    uint32_t kind;           // 0=Request, 1=Response, 2=Event
    uint32_t correlationId;  // 请求/响应配对（事件为 0）
    uint32_t reserved;
};
// body: UTF-8 JSON, length = header.length - 16
```

JSON 帧体格式：

```json
// Request
{ "module": "inventory", "op": "search", "args": { "keyword": "丹", "max": 200 } }

// Response
{ "ok": true, "data": [...], "meta": { "elapsedMs": 12 } }
{ "ok": false, "error": { "code": "REFLECTION_MISSING", "message": "..." } }

// Event
{ "topic": "session-changed", "payload": { "from": "Field", "to": "Combat" } }
{ "topic": "batch-progress",  "payload": { "id": "give-all-items", "percent": 47, "current": 234, "total": 500 } }
{ "topic": "live-watch",      "payload": { "paths": [{ "path": "...", "value": "..." }] } }
{ "topic": "combat-tick",     "payload": { "roles": [...] } }
{ "topic": "toast",           "payload": { "level": "error", "text": "..." } }
```

#### 9.4 事件流速率控制

| 事件 topic | 发送条件 | 频率上限 |
|------------|----------|----------|
| `session-changed` | 状态切换瞬间 | 事件驱动 |
| `batch-progress` | 批量操作运行中 | 每帧最多一次（≈60Hz） |
| `live-watch` | Reflection_Console.LiveWatch 开 | 每 200ms 一次（R20.5） |
| `combat-tick` | Combat_Module 启用且 Combat 状态 | 每 200ms 一次（R17.7） |
| `combat-log` | Combat_Module.ShowCombatLog 开 | 事件驱动，每 50ms 合批一次 |
| `time-tick` | Time_Module 面板打开 | 每 1000ms 一次（R13.7） |
| `health-changed` | 模块健康状态变化 | 事件驱动 |
| `toast` | 异常 / 用户操作反馈 | 事件驱动 |

`CheatEventStream` 内部维护一个 `Dictionary<string, long>` 记录每个 topic 的最近发送时间，按 topic 节流。

#### 9.5 请求处理 router

```csharp
public sealed class CheatIpcServer
{
    private readonly Dictionary<string, ICheatModule> _byId;
    private readonly RingBufferReader _reqRing;
    private readonly RingBufferWriter _respRing;

    public void Pump(long nowMs)   // 由 Cheat_Manager.Tick 调用
    {
        while (_reqRing.TryDequeue(out var frame))
        {
            var req = CheatRequest.Parse(frame);
            if (!_byId.TryGetValue(req.Module, out var m))
            { Reply(req, CheatResponse.Error("MODULE_NOT_FOUND", req.Module)); continue; }

            try
            {
                var resp = m.Handle(req);
                Reply(req, resp);
            }
            catch (Exception ex) { Reply(req, CheatResponse.FromException(ex)); }
        }
    }
}
```

模块 `Handle` 必须**短小同步**：耗时操作（如"全部物品满"）通过 `BatchOperationRunner` 派发为后台批次，立即返回 `{ ok: true, data: { batchId } }`，进度通过 `batch-progress` 事件流增量推送。


### 10. BatchOperationRunner（分帧批量操作）

R5.3、R6.7、R9.3 等 6 个 requirement 都涉及"遍历 DBLoad 全部 key 执行写入"，单帧执行会卡顿。`BatchOperationRunner` 把一个批次拆成每帧 N 个 item（默认 50，可配置），同时上报进度。

```csharp
public sealed class BatchOperation
{
    public string Id { get; }                  // 唯一 ID，用于事件流去重
    public string DisplayName { get; }
    public IEnumerator<int> Steps { get; }     // 每次 MoveNext 推进一个 item
    public int Total { get; }
    public bool Cancellable { get; } = true;
}

public sealed class BatchOperationRunner
{
    private readonly Queue<BatchOperation> _queue = new();
    private BatchOperation _current;
    private int _processedThisFrame;
    private const int DefaultPerFrame = 50;

    public string Submit(BatchOperation op);   // 返回 batchId
    public bool Cancel(string batchId);

    public void Tick()                          // 由 Cheat_Manager.Tick 调用
    {
        if (_current == null && _queue.Count > 0) _current = _queue.Dequeue();
        if (_current == null) return;

        int budget = DefaultPerFrame;
        int processed = 0;
        while (budget-- > 0 && _current.Steps.MoveNext())
        {
            processed++;
            if (CheckCancelled()) { _current = null; return; }
        }
        if (processed == 0) { Complete(_current); _current = null; }
        else PushProgress(_current, processed);
    }
}
```

调用方式（以 Inventory_Module 为例）：

```csharp
public CheatResponse Handle(CheatRequest req)
{
    if (req.Op == "give-all-items")
    {
        var ids = Ctx.Catalog.Keys("DBLoad.Item").ToList();
        var op = new BatchOperation(
            id: "give-all-items-" + Guid.NewGuid().ToString("N"),
            displayName: "发放全部物品",
            steps: GiveAllSteps(ids, req.Args["limit"].ToObject<int>()),
            total: ids.Count);
        var batchId = Ctx.Batch.Submit(op);
        return CheatResponse.Ok(new { batchId });
    }
    // ...
}

private IEnumerator<int> GiveAllSteps(List<int> ids, int limit)
{
    foreach (var id in ids)
    {
        var have = Ctx.Save.GetItemNum(id);
        var delta = limit - have;
        if (delta > 0) Ctx.Save.ChangeItem(id, delta, false);
        yield return id;
    }
}
```

`MainThreadDispatcher` 队列长度超过 200 时（R24.8），`Submit` 直接返回 `Error("BUSY")`。

### 11. Revert 快照协议

`CheatModuleBase.Originals` 是一个 `Dictionary<string, object>`，键是字段路径或语义键，值是首次启用前的原值。模块约定如下使用：

```csharp
// 玩家模块例：开启 LockHp 前快照
protected override void TakeSnapshot()
{
    Originals["m_hp"]      = Ctx.Save.Hp;
    Originals["m_mp"]      = Ctx.Save.Mp;
    Originals["m_jingLi"]  = Ctx.Save.JingLi;
    Originals["m_tiLi"]    = Ctx.Save.TiLi;
    Originals["m_effect.Crt"] = Ctx.Save.GetEffectValue("Crt");
    // ...
}

protected override void OnRevert()
{
    if (Originals.TryGetValue("m_hp", out var v))     Ctx.Save.Hp = (float)v;
    if (Originals.TryGetValue("m_mp", out var v2))    Ctx.Save.Mp = (float)v2;
    // ...
}
```

特殊情况：
- **集合类字段**（如 `m_completeHash`）的快照保存 `HashSet<int>` 的 shallow copy，Revert 时把游戏侧集合 clear 后重新 union；这样能撤销"批量完成所有任务"
- **战斗内 Role 字段**（如 `m_curHp`）由 `Combat_Module` 在 `OnSessionEnter(Combat)` 时为每个 friendly Role 单独快照（`Dictionary<int, RoleSnapshot>`），战斗结束 `OnSessionExit(Combat)` 自动 Revert
- **跨档 GlobalData**（如 `m_achieveHash`）一旦写入难以撤销（Steam API 已经触发），快照仅记录"哪些是修改器加进去的"，Revert 时仅移除这些 id；Steam 那边的成就解锁不可逆，前置在 R19.1 警告用户

### 12. ConfigStore（JinguCheat.Cheats.json）

#### 12.1 文件位置与格式

- 路径：`<PluginPaths.PluginRoot>/JinguCheat.Cheats.json`
- 编码：UTF-8 **无 BOM**（满足 R1.9）
- 写入策略：500ms debounce（R23.2）
- 失败容错：解析失败时使用默认值并写日志，不阻塞启动（R1.9 / R23.3）

#### 12.2 Schema

```json
{
  "schemaVersion": 1,
  "activeProfile": "default",
  "profiles": {
    "default": {
      "modules": {
        "player": {
          "lockHp": false, "lockMp": false, "lockJingLi": false, "lockTiLi": false,
          "hpTargetPercent": 1.0, "mpTargetPercent": 1.0, "jingLiTargetPercent": 1.0, "tiLiTarget": 999,
          "removeUpperBound": false,
          "effectOverrides": { "Crt": null, "Atk": null, "Def": null, ... }
        },
        "inventory": { "infiniteUse": false, "giveAllLimit": 999, "currencyWhitelist": [], ... },
        "time":      { "freezeTime": false, "infiniteTiLi": false, "skipBehaviorCost": false },
        "combat":    { "playerInvincible": false, "infiniteMp": false, "noCooldown": false, ... },
        ...
      },
      "hotkeys": {
        "actions": [
          { "id": "player.toggleLockHp",   "key": "F1" },
          { "id": "combat.toggleInvincible", "key": "F2" },
          { "id": "global.emergencyDisable", "key": "Shift+Home" },
          ...
        ],
        "quickBar": [
          { "slot": 1, "actionId": "player.toggleLockHp" },
          { "slot": 2, "actionId": "combat.healAll" },
          ...
        ]
      },
      "mapBookmarks": [
        { "name": "杭州城南门", "scene": "HangZhou", "pos": [12.5, 8.0], "desc": "..." }
      ],
      "reflectionShortcuts": [
        { "name": "我的血量", "path": "SaveManager.Instance.m_saveData.m_hp" }
      ],
      "watchList": [
        "Fight.GamePlay.Instance.m_actionRole.m_curHp",
        "SaveManager.Instance.m_saveData.m_turn"
      ],
      "currencyIds": [40001, 40002]
    },
    "Profile1": { /* 同上 */ },
    "Profile2": { /* 同上 */ },
    "Profile3": { /* 同上 */ },
    "Profile4": { /* 同上 */ },
    "Profile5": { /* 同上 */ }
  },
  "knownAssemblyHashes": [
    "<sha256-of-known-good-Assembly-CSharp.dll>"
  ]
}
```

#### 12.3 ConfigStore API

```csharp
public sealed class ConfigStore
{
    private CheatConfig _config;
    private DebouncedWriter _writer;
    private readonly string _path;

    public string ActiveProfileName { get; private set; }
    public ProfileConfig ActiveProfile => _config.Profiles[ActiveProfileName];

    public bool Load();                              // 启动时调一次
    public void MarkDirty();                         // 任意 module Snapshot 变化后调用，500ms 内 flush
    public void Flush();                             // 立即 flush

    public bool SwitchProfile(string name);          // 100ms 内将所有模块 Restore
    public bool Import(string path);                 // schema 校验 → Load → 通知所有模块
    public bool Export(string path);
    public void ResetAll();                          // 二次确认后由 Cheat_Manager 触发
}
```

#### 12.4 schemaVersion 迁移

```csharp
public static class ConfigMigrator
{
    public static CheatConfig Migrate(JObject raw)
    {
        var v = raw["schemaVersion"]?.Value<int>() ?? 0;
        while (v < CheatConfig.CurrentSchemaVersion)
        {
            switch (v)
            {
                case 0: MigrateV0ToV1(raw); break;
                // case 1: MigrateV1ToV2(raw); break;
            }
            v++;
        }
        raw["schemaVersion"] = CheatConfig.CurrentSchemaVersion;
        return raw.ToObject<CheatConfig>();
    }
}
```

迁移失败 → 写备份 `JinguCheat.Cheats.<时间戳>.bak.json` → 使用默认配置启动（R23.7）。

### 13. HotkeyProfile 与 QuickBar

#### 13.1 与 jingu-cheat-overlay HotkeySystem 的对接

`HotkeySystem`（jingu-cheat-overlay 已交付）当前只跟踪一个 `ToggleKey`（默认 Home）。本 spec 不重写它，而是扩展一个 `HotkeyProfile` 包装类，把功能 ID 注册成更细粒度的"动作"，由它自己拉 InputSystem / OnGUI 的按键事件做派发。

```csharp
public sealed class HotkeyAction
{
    public string Id { get; }                  // 如 "player.toggleLockHp"
    public string DisplayName { get; }
    public KeyCode DefaultKey { get; }
    public ModifierKey Modifiers { get; }       // None / Shift / Ctrl / Alt
    public Action Handler { get; }
}

public sealed class HotkeyProfile
{
    private readonly Dictionary<string, HotkeyAction> _actions = new();
    private readonly Dictionary<(KeyCode, ModifierKey), string> _binding = new();
    private readonly HotkeySystem _baseSystem;   // 复用现有

    public void Register(HotkeyAction action);
    public void Rebind(string actionId, KeyCode key, ModifierKey mods);
    public bool TryDispatch(KeyCode key, ModifierKey mods);   // 由 HotkeySystem 转发命中
}
```

集成点：`HotkeySystem.Poll` 内已经在拉键盘事件，本 spec 在那里追加一行 `HotkeyProfile.TryDispatch(key, mods)`，命中即调用 handler 并返回 true（吃掉事件），未命中按原逻辑走（仅 ToggleKey 走 base 路径）。

#### 13.2 录制热键

UI 切到"录制中"状态后，`HotkeyProfile` 进入 `RecordMode`：5 秒内的下一个非 ToggleKey 按键即视为绑定目标；冲突时通过 IPC 向 UI 推送 `hotkey-conflict` 事件，UI 弹"是否替换"对话框，确认后调用 `Rebind`。

#### 13.3 QuickBar 与 1-9 / 0 / - / =

`QuickBar` 是战斗会话下渲染的 12 槽快捷条。每槽存 `actionId`，内部把 `Alpha1..Alpha0`、`Minus`、`Equals` 这 12 个 KeyCode 注册为"虚拟动作 quickbar.slotN"，handler 根据当前槽配置查表派发。长按 1 秒触发 IPC 事件让 UI 弹"修改 / 清除"菜单（R22.6）。

#### 13.4 前台窗口检查

`HotkeyProfile.TryDispatch` 入口先调用 `GetForegroundWindow()` + `GetWindowThreadProcessId`，与当前进程 PID 不同时直接返回 `false`，与 jingu-cheat-overlay R8.3 行为对齐（R22.8）。

### 14. EmergencyDisable（全模块紧急关闭）

按下 `Shift + Home`（默认）触发：

```csharp
public void EmergencyDisable()
{
    Ctx.Log.Warning("EmergencyDisable triggered");
    foreach (var m in _modules)
    {
        try { m.Revert(); } catch (Exception ex) { Ctx.Log.Exception(m.Id, ex); }
    }
    Ctx.Ipc.PushToast("已紧急关闭全部模块", ToastLevel.Warning);
    Ctx.Ipc.SetEmergencyFlag(true);   // 共享段 emergencyDisable = 1，UI 把所有开关归零
}
```

`EmergencyDisable` 必须能在 1 秒内完成（R24.7），因此 `Revert` 实现要避免 IO 阻塞、避免长循环。集合类回滚通过引用替换（一次性赋整个集合）而非逐元素。

### 15. 兼容性自检（Assembly-CSharp.dll hash）

启动期 `Cheat_Manager.Initialize` 早期：

```csharp
var dllPath = Path.Combine(PluginPaths.GameRoot, "JinGu_Data/Managed/Assembly-CSharp.dll");
var hash = Sha256OfFile(dllPath);
if (!_config.KnownAssemblyHashes.Contains(hash))
    Ctx.Ipc.PushBanner("游戏版本可能不兼容，部分功能或将失效", BannerLevel.Warning);
```

横幅是非阻塞的（R24.1），用户可以选择继续使用，缺失符号会通过 `HealthReport` 在每个模块单独显示。


## Module Implementation Details

每个模块按统一表格说明：依赖符号、关键路径、与会话状态的耦合、回滚策略、风险点。

### M1. Player_Module（R2）

| 项 | 内容 |
|----|------|
| 依赖符号 | `SaveData.m_hp` `m_mp` `m_jingLi` `m_tiLi` `m_effectDic` `RecoverPercent(2)` `AddEffectValue(3)` `DBLoad.RecoverType` `DBLoad.EffectId` |
| AvailableIn | Field ∪ Combat ∪ Minigame |
| ReadOnlyIn | Combat（战斗中的写改走 Combat_Module，避免协程冲突） |
| TickIntervalMs | 200 |
| 快照 | `Originals[m_hp]` `Originals[m_mp]` `Originals[m_jingLi]` `Originals[m_tiLi]` + `Originals[m_effect.<EffectId>]` × 9 |

关键 Tick 逻辑：

```csharp
protected override void OnTick(long nowMs)
{
    var save = Ctx.Save;
    if (!save.IsReady) return;     // R2.9：SaveData 不可用，静默跳过

    var cfg = Ctx.Config.ActiveProfile.Modules.Player;
    if (cfg.LockHp)     EnsureGreaterEqual(save, "m_hp",     cfg.HpTargetPercent     * GetMaxHp());
    if (cfg.LockMp)     EnsureGreaterEqual(save, "m_mp",     cfg.MpTargetPercent     * GetMaxMp());
    if (cfg.LockJingLi) EnsureGreaterEqual(save, "m_jingLi", cfg.JingLiTargetPercent * GetMaxJingLi());

    if (nowMs - _lastSecondTick >= 1000)
    {
        if (cfg.LockTiLi) EnsureGreaterEqual(save, "m_tiLi", cfg.TiLiTarget);
        _lastSecondTick = nowMs;
    }
}
```

风险：游戏 `m_hp` 是 `float`，但部分代码把它当百分比，部分当点数。设计里所有 Lock 都基于"用户配置的目标百分比 × 当前 max 上限"，而不是直接写绝对值，这样不依赖对原游戏数值含义的进一步反编译。

### M2. Team_Module（R3）

| 项 | 内容 |
|----|------|
| 依赖符号 | `SaveData.m_characterDic` `SetCharacterInfo(3)` `LeaderId` `DBLoad.Character` |
| AvailableIn | Field ∪ Minigame |
| ReadOnlyIn | Combat |
| TickIntervalMs | 1000（仅在 LockAllHp 开启时实际执行） |

关键路径：
- 列表查询：直接遍历 `m_characterDic`，每条目通过 `DBLoadCatalog.Lookup<CharacterData>("DBLoad.Character", id)` 取名字与品质
- 重置队友列表：备份存档（调用 `SaveManagerWrapper.QuickSave` 后由 `Save_Manager_Wrapper` 复制 .save 到 SaveBackup）→ 调用 `IDictionary.Clear()` → 重新 `SetCharacterInfo(LeaderId, 1, 1)`，全程主线程

回滚：未保存"重置队友"前的队友字典快照，关闭模块时不还原（一次性破坏性操作）；用户必须在二次确认对话框点确认才能执行。

### M3. WuXue_Module（R4）

| 项 | 内容 |
|----|------|
| 依赖符号 | `SaveData.m_wuXueExpDic` `m_quanActives` ... `m_passives` `AddWuXueExp(3)` `EquipActive(1)` `EquipPassive(2)` `UnlockActive(1)` `UnlockPassive(1)` `ReadWuXue(1)` `DBLoad.WuXue` `DBLoad.Skill` `DBLoad.Passive` `GlobalData.AddWuXueHash(1)` `EventManager.Send` |
| AvailableIn | Field ∪ Minigame |
| ReadOnlyIn | Combat |
| TickIntervalMs | 0 |

实现要点：
- "解锁全部武学"：BatchOperation，每帧 50 个 id 调 `AddWuXueExp + AddWuXueHash`，遍历完成发送 `EventManager.Send(WuXueChange)`（事件枚举值通过 `ReflectionCache.ResolveType("EventEnum") + Enum.Parse("WuXueChange", ignoreCase: true)`，找不到时不发送）
- "装备主动" 路由：先调 `DBLoad.WuXue.Get(id).m_type`（`WuXueType` 枚举）→ 选择对应数组（`m_quanActives` 等）→ 调 `EquipActive`；满栏由游戏方法返回值或抛异常告知，捕获后通过 toast 反馈
- 回滚：模块关闭时不回滚（已发放的武学保留是用户预期）

### M4. Inventory_Module（R5）

| 项 | 内容 |
|----|------|
| 依赖符号 | `SaveData.m_itemDic` `ChangeItem(3)` `GetItemNum(1)` `GotItem(1)` `DBLoad.Item` `EventManager.UseItem`（订阅，可缺失） |
| AvailableIn | Field ∪ Minigame |
| ReadOnlyIn | Combat |

搜索缓存：模块在 `OnRegisterCore` 时遍历 `DBLoadCatalog.Get("DBLoad.Item")`，构建 `List<ItemSearchEntry>`：

```csharp
public sealed class ItemSearchEntry
{
    public int Id; public string LowerName; public int Quality;
    public int Type; public int Type2; public string Description;
}
```

`Handle("search")` 直接对该列表线性筛选，限制返回 500 条（R5.1）。搜索是查询不动写，可在 IPC 线程同步执行。

`InfiniteUse` 实现：
- 优先方案：订阅 `EventManager` 上 `UseItem` 事件，事件回调里读 `(itemId, count)` 后通过 `ChangeItem(itemId, count, false)` 立即回填
- 兜底方案（事件名不匹配时）：`OnEnter` 时给 `m_itemDic` 拍快照（key → count 的浅拷贝），`Tick` 每帧 diff，被减少的条目立即回填差值

`Type2` 等"剧情类"白名单从 `ConfigStore.ActiveProfile.Modules.Inventory.PreservedTypes` 读取，默认包含 ItemData.m_type 中标记为剧情/特殊货币的 type id（首次启用时由用户在 UI 中勾选）。

### M5. Equipment_Module（R6）

| 项 | 内容 |
|----|------|
| 依赖符号 | `SaveData.m_equips` `Equip(1)` `Unload(1)` `AddEffectValue(3)` `m_effectDic` `GlobalData.m_equipHash` `DBLoad.Equip` `DBLoad.Item` `EventManager.Send(EquipChange)` |
| AvailableIn | Field ∪ Minigame |
| ReadOnlyIn | Combat |

"一键穿戴最高品质"：
1. 拿 `DBLoad.Equip.Dic` 全部 key
2. 通过 `DBLoad.Item.Get(id).m_type` 分桶（武器 / 衣服 / 头饰 / 鞋 / 配饰，type 值由 EquipType 枚举确定）
3. 每桶按 `m_quality` 降序取首个 id
4. 顺序调用 `Equip(id)` —— 内部会自动 Unload 同槽

效果倍率（R6.5）：
- `OnEnter` 时不读 `m_effectDic`（懒读）
- 用户开启某 EffectId 倍率时：先 `Δ = (target - 1.0) × current`，调 `AddEffectValue(EffectId, Δ, true)`，把 `Δ` 记进 `Originals["effectMul." + effectId]`
- 关闭时反向调用 `AddEffectValue(EffectId, -Originals["effectMul." + effectId], true)`

### M6. Recipe_Module（R7）

| 项 | 内容 |
|----|------|
| 依赖符号 | `ReadDanFang(1)` `ReadDaZao(1)` `ActiveGanWu(1)` `AddFavoBook(1)` `GlobalData.AddDanFangHash(1)` `AddDaZaoHash(1)` `DBLoad.DanFang` `DBLoad.DaZao` `DBLoad.Item` `DBLoad.Book` `DBLoad.GanWu`（可缺失） |
| AvailableIn | Field ∪ Minigame |

四个分组的统计直接从 catalog 拿 `Dic.Count`，已解锁数从 `SaveData` 对应集合 `Count` 拿。

"测试合成"调用 `UIManager.OpenUI("LianDanWindow", danFangId)`，参数走 `params object[]`，`UIManager.OpenUI` 接受 `WindowType` 枚举 + 任意参数；通过 `EnumValue("WindowType", "LianDanWindow")` 拿到枚举值，再用 `params` 传 id。

### M7. Hunting_Module（R8）

| 项 | 内容 |
|----|------|
| 依赖符号 | `SaveData.m_fishGotHash` `m_animalExpDic` `AnimalEat(3)` `m_fishRob` `m_huntBow` `GlobalData.AddFishHash(1)` `AddHuntHash(1)` `DBLoad.Fish` `DBLoad.Hunt` `DBLoad.Animal` `DBLoad.AnimalFood` `FishWindow` `HuntWindow`（反射类型存在性） |

`FishMustCatch` / `HuntMustHit`：通过反射在 `FishWindow` / `HuntWindow` 实例（`UIManager.GetWindow`）上找名为 `m_fishingState` / `m_progress` / `m_result` 等候选字段，找到第一个匹配类型（int / bool）的字段后写入"成功"常量。具体常量值通过观察游戏代码记录在配置项 `successValueCandidates: [0, 1, 2, 3]`，从前到后依次尝试，触发胜利分支后停止。

字段名漂移兜底：找不到任何候选字段时模块按 R18.8 处理 —— 写日志、禁用对应开关、不影响游戏。

### M8. Npc_Module（R9）

| 项 | 内容 |
|----|------|
| 依赖符号 | `SaveData.m_npcDic` `SetFriendLv(2)` `m_delayShowDic` `NpcInfo` 类型 + 字段（`m_show` `m_deaded` `m_favo` `m_money` `m_camp` `m_robed` `Robe()` `Robed()` `m_itemDic`） `DBLoad.NpcCamp` `DBLoad.Npc` `DBLoad.Character` `EventManager.NpcChange`（可缺失） |

NPC 列表由 IPC 在请求时按需序列化，单次返回完整列表（NPC 通常 < 1000 个，单帧序列化可接受）。每条目包含 14 个字段，通过 `GameBridge.ReadField<T>(npcInfo, "...")` 拉取。

"全部 NPC 好感度满"通过 BatchOperation，每帧 20 个 NPC（R9.3）。

复活后调用 `EventManager.Send("NpcChange", npcId)`，事件枚举名按 catalog 探测：先尝试 `NpcChange`，再 `NpcShowChange`、`NpcRefresh`，三个都不存在则不发送（不影响数据修改本身）。

### M9. Faction_Module（R10）

| 项 | 内容 |
|----|------|
| 依赖符号 | `SaveData.m_campHash` `ChangeGroupFavo(2)` `DBLoad.NpcCamp`（枚举） `DBLoad.Npc` |

`m_campHash` 是 `SerializedHashSet<NpcCamp>`。写操作通过 `IDictionary` / `ICollection` 的非泛型接口完成 —— `Add(object)` / `Remove(object)` 内部由 `SerializedHashSet` 转发到底层 `HashSet<NpcCamp>`，`object` 实参可以是 `int` 也可以是装箱后的 enum；为安全起见统一传装箱 enum 值（`Enum.ToObject(npcCampType, intValue)`）。

每个阵营成员数量缓存于模块内（注册时遍历 `DBLoad.Npc.Dic` 按 `m_group` 分组计数）。


### M10. Task_Module（R11）

| 项 | 内容 |
|----|------|
| 依赖符号 | `m_receiveHash` `m_completeHash` `m_failHash` `m_dialogHash` `m_wanderHash` `m_weiTuoLockHash` `ReceiveTask(2)` `CompleteTask(2)` `FailTask(2)` `UnlockDialog(1)` `UnlockWander(1)` `UnlockWeiTuo(1)` `DBLoad.Task` `DBLoad.Dialog` `DBLoad.WanderDialog` |

主线 / 支线判定：`TaskData.m_branch` 是 int，0/1 哪个代表主线由游戏决定。模块在 `OnRegisterCore` 时把 `DBLoad.Task.Dic` 按 `m_branch` 分组并按计数排序，取较少的一组作为"主线"候选；用户也可以在 UI 中手动切换 branch 值映射。

"完成单个任务"实现 R11.3 的"自动补 Receive"语义：检查 `m_receiveHash.Contains(id)`，若不在则先 `ReceiveTask(id, false)` 再 `CompleteTask(id, true)`。

### M11. Shop_Module（R12.1-2、R12.6）

| 项 | 内容 |
|----|------|
| 依赖符号 | `m_storeDic` `AddStoreRefresh(1)` |
| TickIntervalMs | 1000（仅 InfiniteShopStock 开启时实际执行） |

`InfiniteShopStock`：每秒遍历 `m_npcDic` 全部 NPC，对每个 `NpcInfo.m_itemDic`（`Dictionary<int,int>`）扫描 value < 99 的条目并写回 99。这是个写入很多的扫描，按 NPC 数量分批执行（每帧 20 个 NPC）。

### M12. Economy_Module（R12.3-5、R12.7）

| 项 | 内容 |
|----|------|
| 依赖符号 | `ChangeItem(3)` `GetItemNum(1)` `m_postDic` `GetPost(1)` `NpcInfo.m_money` |

货币 ID 列表来自 `ConfigStore.ActiveProfile.CurrencyIds`（默认包含游戏内"银两"对应物品 id，启动时如果该 id 不存在于 `DBLoad.Item.Dic` 则降级为空，让用户在 UI 中手动配置）。

### M13. Time_Module（R13）

| 项 | 内容 |
|----|------|
| 依赖符号 | `m_gameTime` `m_realTime` `m_turn` `m_tiLi` `AddHour(1)` `RefreshTurn(1)` `m_delayShowDic` `m_delayHideDic` `m_delayDotDic` `m_delayCancelDotDic` `m_monsterShowDic` `m_resShowDic` `CostAction(1)` |
| TickIntervalMs | 1000（FreezeTime / SkipBehaviorCost 时收紧到 16ms） |

`FreezeTime` 必须每帧检查（`TickIntervalMs = 16`），实现：
- `OnEnter` 把当前 `m_gameTime` `m_realTime` `m_turn` 拍快照
- 每帧把快照写回字段（不调用 `AddHour` 这类带副作用的方法）
- 注意：游戏内可能有多处加时间，单纯重置容易被覆盖。先尝试每帧重置；若仍漂移，方案二是把 `Time.Instance` 单例上时间相关字段也一起锁定（按需通过 health-check 暴露）

`InfiniteTiLi` 的"订阅 CostAction 调用前后差值"涉及方法 hook（不在 Harmony 限制下不可行），所以采用 R13.4 给的备选 —— 每秒重置 `m_tiLi = 999`，副作用是用户主动消耗体力的瞬间会被立即补满，这是可以接受的。

### M14. Map_Module（R14）

| 项 | 内容 |
|----|------|
| 依赖符号 | `m_scene` `m_pos` `m_resDic` `m_monsterDic` `m_treasureDic` `m_treasureHash` `OpenTreasure(1)` `SceneMgr.LoadScene(3)` `EventManager.Send` `SceneEnum`（枚举类型） |

传送实现：

```csharp
public CheatResponse Teleport(string sceneEnumName, Vector2 pos)
{
    if (Ctx.SessionState == SessionState.Combat)
        return CheatResponse.Error("COMBAT_FORBIDDEN", "战斗中无法传送");

    var sceneEnum = Ctx.Bridge.EnumValue("SceneEnum", sceneEnumName);
    var sceneMgr = Ctx.Bridge.GetSingleton<SceneMgr>();
    Action onLoaded = () =>
    {
        Ctx.Bridge.WriteField(Ctx.Save.SaveDataObj, "m_pos", pos);
        Ctx.Bridge.Invoke(Ctx.Bridge.GetSingleton<EventManager>(), "Send", "MapPosChange");
    };
    Ctx.Bridge.Invoke(sceneMgr, "LoadScene", sceneEnum, onLoaded, false);
    return CheatResponse.Ok();
}
```

地图坐标书签存储在 `ConfigStore.ActiveProfile.MapBookmarks`，最多 20 条（R14.8）；模块对超过 20 条的写入直接拒绝。

### M15. Combat_Module（R15、R17）

| 项 | 内容 |
|----|------|
| 依赖符号 | `Fight.GamePlay.Instance` `m_actionRole` `m_camp` `m_curHp` `m_maxHp` `m_curMp` `m_maxMp` `m_shield` `m_damage` `m_actives` `m_passives` `m_leftMove` `m_maxMove` `m_tmpCrt` `m_tmpEva` `m_canAct` `HealHp(1)` `HealMp(1)` `Dead()` `SkipAction()` `Restart()` `Cancle()` `Move(1)` `m_win` `m_fail` `CheckWin()` `CheckFail()` `DamageManager.Instance` `NormalDamage` |
| AvailableIn | Combat |
| TickIntervalMs | 16（每帧执行） |

`m_camp == CampType.Friend` 的判定：`CampType` 是枚举，通过 `EnumValue("CampType", "Friend")` 比较 int 值。

`EnemyOneShot` 的"行动开始"检测：每帧记录 `Fight.GamePlay.Instance.m_actionRole` 的引用，与上一帧不同且新值是友方 Role 时视为"行动开始"，记录其 `m_damage` 原值并设置 999999；下一次切换或行动结束时恢复。

`一键战斗胜利`/`失败` 走 R17.1 / R17.2 的混合方案：先尝试调用私有协程 `FightWin`（通过 `MethodInfo.Invoke` 启动协程），失败则直接写 `m_win = true` + 调用 `CheckWin()`。胜利时不弹二次确认，失败时弹（R17.2）。

`combat-tick` 事件流：每 200ms 推送一次（R17.7），payload 体积控制在 16KB 内 —— 单 Role 元数据约 100 字节，64 个 Role 是上限，超过后只取前 64。

`combat-log`：通过订阅 `Role.OnAddBuff` 等事件实现需要委托加法（`Action<...>` 字段），用 `FieldInfo.GetValue` 拿到现有委托后 `Combine` 一个新 lambda。失败兜底是"每帧 diff `m_buffs`"：模块自己缓存上一帧每个 Role 的 buff id list，比较差集生成日志条目。

### M16. Combat_Buff_Module（R16）

| 项 | 内容 |
|----|------|
| 依赖符号 | `Role.AddBuff(2)` `RemoveBuff(1)` `RemoveDeBuffs()` `AddBuffs(3)` `m_buffs` `m_chaos` `m_sleep` `m_dizziness` `m_silence` `m_seal` `m_moveBreak` `BuffInfo.Type` `DBLoad.Buff` `DBLoad.BuffType` |
| AvailableIn | Combat |
| TickIntervalMs | 16（仅 ImmuneAllDebuff 开时） |

"施加全控制"对敌方写入 6 个 bool 字段后，尝试调 `Role.AddBuff` 添加视觉反馈用 buff（R16.6）。如果 catalog 中找不到对应 buff id，则跳过 buff 添加但保留状态字段写入，由游戏自行处理视觉。

### M17. Minigame_Module（R18）

| 项 | 内容 |
|----|------|
| 依赖符号 | `LianDanWindow` `DaZaoWindow` `EatWindow` `XiuLianWindow` `ChessWindow` `FishWindow` `HuntWindow` 各自的内部字段（`m_quality` `m_score` `m_progress` `m_result` 等候选） |
| AvailableIn | Minigame |
| TickIntervalMs | 100 |

每个小游戏窗口的"最高品质"开关在 `OnEnter(Minigame)` 时通过 `UIManagerProxy.GetWindow(windowType)` 拿到实例，然后扫一遍候选字段表（每个窗口有自己的字段名清单 + 类型预期），找到匹配的就开始 Tick 内每 100ms 写一次。匹配失败按 R18.8 的方式记日志、禁用、不影响游戏。

UI 当前活动窗口名称的获取：每 100ms 扫描 7 个窗口类型，找出第一个 `Opened == true` 的，作为"当前活动小游戏"通过事件流推送给 UI。

### M18. Achievement_Module（R19）

| 项 | 内容 |
|----|------|
| 依赖符号 | `GlobalData.CompleteAchieve(1)` `AchieveCompleted(1)` `GotItem(1)` `AddPropHash(1)` `AddMatHash(1)` `AddFishHash(1)` `AddHuntHash(1)` `Guide(1)` `RefreshSteam()` `m_achieveHash` `m_propHash` `m_matHash` `m_guideHash` `Point` `m_itemGotHash` `AddFavoBook(1)` `DBLoad.Achieve` `DBLoad.Prop` `DBLoad.Mat`（可缺失） `DBLoad.Fish` `DBLoad.Hunt` `DBLoad.Book` `DBLoad.Guide` |
| AvailableIn | Field ∪ Menu |

所有"一键全收集"都是 BatchOperation。`CompleteAchieve` 前先 `AchieveCompleted(id)` 检查避免重复触发 Steam API（R19.1）。这块**不可逆**，UI 上必须用 toast 提示"该操作不可撤销"。

### M19. GmConsoleModule（R20.1）

仅一个动作：`UIManager.OpenUI(EnumValue("WindowType", "GmWindow"))`。失败（窗口类型不存在）时通过 `Handle` 返回 `Error("WINDOW_NOT_FOUND")`，UI 弹 toast。

### M20. ReflectionConsoleModule（R20.2-8）

| 项 | 内容 |
|----|------|
| 依赖符号 | `EventManager.Send(2)` `EventEnum`（枚举） |
| AvailableIn | All ∪ Menu |
| TickIntervalMs | 200（仅 LiveWatch 开） |

#### 路径解析器

```csharp
public sealed class PathResolver
{
    private readonly ReflectionCache _cache;

    public bool TryResolve(string path, out object owner, out MemberInfo member)
    {
        // path 例: "SaveManager.Instance.m_saveData.m_hp"
        var segments = path.Split('.');
        // 1. 找最长前缀作为 Type 名（贪心）
        Type type = null; int typeEnd = 0;
        for (int i = segments.Length; i > 0; i--)
        {
            var candidate = string.Join(".", segments, 0, i);
            type = _cache.ResolveType(candidate);
            if (type != null) { typeEnd = i; break; }
        }
        if (type == null) { owner = null; member = null; return false; }

        // 2. 剩余段逐级解析为 field/property
        object current = null;   // null 表示静态访问
        for (int i = typeEnd; i < segments.Length; i++)
        {
            var name = segments[i];
            var fi = type.GetField(name, AllFlags);
            if (fi != null)
            {
                if (i == segments.Length - 1) { owner = current; member = fi; return true; }
                current = fi.GetValue(current); type = current?.GetType() ?? fi.FieldType;
            }
            else
            {
                var pi = type.GetProperty(name, AllFlags);
                if (pi == null) { owner = null; member = null; return false; }
                if (i == segments.Length - 1) { owner = current; member = pi; return true; }
                current = pi.GetValue(current); type = current?.GetType() ?? pi.PropertyType;
            }
        }
        owner = null; member = null; return false;
    }
}
```

读：取 `member.GetValue(owner)` 后 `ToString()`，IPC 返回。
写：解析输入字符串 → 目标字段类型 → 转换。支持类型矩阵（R20.3）：

| 目标 | 转换 |
|------|------|
| `Int32` `Int64` `Single` `Double` | `Convert.ChangeType` |
| `Boolean` | 接受 `true`/`false`/`1`/`0` |
| `String` | 直接赋值 |
| 任意 enum | `Enum.Parse` |
| 其他 | 拒绝，返回 `Error("UNSUPPORTED_TYPE")` |

`object dump` 以 BFS 展开（满足深度上限 3、集合 50 上限），用 `Newtonsoft.Json.Linq.JObject` 构建后序列化为字符串。需要白名单某些字段不展开（如 `Texture2D` 等 Unity 资源），避免 1 秒超时（R20.4）。

LiveWatch：每 200ms 重读 watch list 推送 `live-watch` 事件流，最多 16 条（R20.5）。配置存于 `ConfigStore.ActiveProfile.WatchList`。

### M21. SaveManagerWrapperModule（R21）

| 项 | 内容 |
|----|------|
| 依赖符号 | `SaveManager` `GetSaves(1)` `Save()` `Load(1)` `Del(1)` `QuickSave()` `FiexedSave(2)` `SaveEnum`（枚举） |
| AvailableIn | All ∪ Menu |

存档文件操作直接走 `System.IO`（与游戏单例无关）。备份目录：`<GameRoot>/JinguCheat/SaveBackup/`，命名 `<原名>_<yyyyMMdd_HHmmss>.bak`。

存档基础信息编辑器（R21.8）：直接读取存档文件原字节、按游戏存档格式（JSON）反序列化为 `JObject`，修改 `m_leaderName` 等字段后回写。注意游戏可能有 GZip 压缩或加密，**首次实现先按明文 JSON 处理**，遇到 magic 不匹配时回退到只读模式并向用户提示"存档已加密，仅支持文件级备份与还原"。

文件大小校验（R21.6）：导入时检查文件大小 1KB ~ 50MB、首 4 字节是否为预期 magic（默认 `7B 22 6D` ASCII `{"m`，即 JSON 格式起始）。校验失败拒绝写入。

备份目录大小（R21.9）：每次备份后扫描目录 size，超过 500MB 时通过 toast 提示。


## Data Models

本节集中列出本 spec 引入的数据模型与 schema，详细字段含义在前文各组件章节内说明，此处只做导引索引。

### 共享内存（IPC 控制块）

#### CheatControlBlock 头部

定义见 §9.2，关键字段：

```cpp
struct CheatControlHeader {
    uint32_t magic;          // 'JCCB' = 0x42434A43
    uint32_t version;        // = 1
    uint32_t totalSize;
    uint32_t reqRingOffset, reqRingSize;     // 2 MB
    uint32_t respRingOffset, respRingSize;   // 2 MB
    uint32_t eventRingOffset, eventRingSize; // 4 MB
    volatile uint32_t batchInProgress;
    volatile uint32_t batchPercent;
    volatile uint32_t batchCancelRequested;
    volatile uint32_t emergencyDisable;
    uint32_t reserved[6];
};
```

总大小 = 64（header） + 2 × `RingHeader`(16) + 2 MB + 2 MB + 4 MB ≈ 8 MB。这段共享内存独立于 `OverlaySharedBlock`，命名 `Local\JinguCheat.Cheat.Control`。

#### RingHeader / 帧头

```cpp
struct RingHeader { volatile uint64_t writeSeq, readSeq; uint32_t capacity, reserved; };
struct CheatFrameHeader { uint32_t length; uint32_t kind; uint32_t correlationId; uint32_t reserved; };
```

`kind`：`0=Request`，`1=Response`，`2=Event`。`length` 为含 header 的总字节数。

### IPC JSON 帧

#### Request

```json
{ "module": "<moduleId>", "op": "<opName>", "args": { /* op 相关参数 */ } }
```

`module` 必须等于某个 `ICheatModule.Id`。`op` 由各模块自行定义并在该模块文档中列出。

#### Response

成功：`{ "ok": true, "data": <任意 JSON>, "meta": { "elapsedMs": <int> } }`

失败：`{ "ok": false, "error": { "code": "<CODE>", "message": "<人类可读>" } }`

通用错误码：`MODULE_NOT_FOUND` `OP_NOT_FOUND` `BAD_REQUEST` `REFLECTION_MISSING` `UNSUPPORTED_TYPE` `BUSY` `SESSION_FORBIDDEN` `EMERGENCY_DISABLED` `WINDOW_NOT_FOUND` `COMBAT_FORBIDDEN`。

#### Event

```json
{ "topic": "<topic>", "payload": { /* topic 相关 */ } }
```

详见 §9.4 的 topic / 频率上限表。

### 模块依赖描述符（HealthReport 输入）

每个模块在 `RequiredSymbols` 中声明依赖，符号字符串语法：

| 形式 | 示例 |
|------|------|
| `Type` | `SaveManager` |
| `Type.field` | `SaveData.m_hp` |
| `Type.method(arity)` | `SaveData.RecoverPercent(2)` |
| `Type.method(T1,T2,...)` | `SaveData.ChangeItem(int,int,bool)` |

`HealthReport` 输出：

```csharp
public sealed class HealthReport
{
    public string ModuleId;
    public int Total;
    public int Available;
    public IReadOnlyList<string> Missing;
    public double Rate;   // = Available / Total
}
```

### 配置文件 schema

#### JinguCheat.Cheats.json 顶层

```json
{
  "schemaVersion": 1,
  "activeProfile": "default",
  "profiles": {
    "<profileName>": { /* ProfileConfig */ }
  },
  "knownAssemblyHashes": ["<sha256>", ...]
}
```

#### ProfileConfig

```json
{
  "modules": { "<moduleId>": { /* 模块自定义 schema */ } },
  "hotkeys": {
    "actions": [{ "id": "<actionId>", "key": "<KeyCode>", "modifiers": "None|Shift|Ctrl|Alt" }],
    "quickBar": [{ "slot": 1..12, "actionId": "<actionId>" }]
  },
  "mapBookmarks": [{ "name": "<str>", "scene": "<SceneEnum>", "pos": [x, y], "desc": "<str>" }],
  "reflectionShortcuts": [{ "name": "<str>", "path": "<dotted-path>" }],
  "watchList": ["<dotted-path>"],
  "currencyIds": [<int>, ...]
}
```

约束：
- `profiles` 至少包含键 `"default"`
- `mapBookmarks` 长度 ≤ 20
- `reflectionShortcuts` 长度 ≤ 50
- `watchList` 长度 ≤ 16
- `currencyIds` 长度 ≤ 5
- `quickBar` 槽位 1..12 唯一

### 内存对象快照

每个 `CheatModuleBase.Originals` 是 `Dictionary<string, object>`，键为字段路径或语义键，值为：

| 字段类型 | 快照值类型 | 备注 |
|----------|-----------|------|
| 值类型（int / float / bool / enum） | 装箱后的同类型 | 直接深拷贝 |
| `string` | `string` | 引用拷贝 |
| `IDictionary` | shallow copy 为 `Dictionary<int,V>` | Revert 时清空原集合后 union |
| `ICollection`（HashSet） | shallow copy 为 `HashSet<int>` | 同上 |
| 复杂引用对象（`Role`） | 多字段子记录 | 见各模块描述 |

### Combat 实时数据帧（combat-tick）

```json
{
  "topic": "combat-tick",
  "payload": {
    "actionRoleId": <int>,
    "turn": <int>,
    "roles": [
      {
        "id": <int>, "name": "<str>", "camp": "Friend|Enemy|Neutral",
        "curHp": <int>, "maxHp": <int>,
        "curMp": <int>, "maxMp": <int>,
        "buffCount": <int>,
        "flags": { "chaos": <bool>, "sleep": <bool>, "dizziness": <bool>,
                   "silence": <bool>, "seal": <bool>, "moveBreak": <bool> }
      }
    ]
  }
}
```

单帧 ≤ 64 个 Role；超过时只取前 64，metadata 标 `truncated: true`。

## Error Handling

### 错误分级

| 级别 | 描述 | 处理方式 | 示例 |
|------|------|----------|------|
| Fatal | 单模块连续 3 次写入异常 | 模块熔断，调用 Revert，永久禁用直到重启 | 反射类型在内存中变成 null |
| Recoverable | 单次写入失败 | 计数+1，下次 Tick 重试 | 单帧主线程派发队列满 |
| Degraded | 模块依赖符号可用率 < 80% | 模块在 OnSessionEnter 时跳过启用，UI 显示降级标记 | 游戏更新改了字段名 |
| Transient | IPC 帧解析失败 | 返回 `Error("BAD_REQUEST")`，记录日志 | UI 发送了不识别的 op |
| Suppressed | SaveData == null 时的写入 | 静默跳过，不计数、不记录、不熔断 | 切场景过渡期间 |

### Cheat_Manager 异常隔离

```
Cheat_Manager.Tick()
├── try Detect()                       → 捕获后保留旧 state，下帧重试
├── for each module
│   └── try m.Tick(nowMs)               → 由 CheatModuleBase 内部计数熔断
├── try _ipcServer.Pump()               → 单帧异常不影响其他模块
├── try _batchRunner.Tick()             → 批次失败标记并跳到下一个
└── try _hotkeyProfile.PollDispatch()   → 异常仅记录，不影响游戏帧
```

所有 try / catch 块捕获 `Exception` 后写日志（`TaggedLogger`），不重新抛出。Unity 主线程异常一旦冒泡会被 Unity 自身吞掉，但日志失真，所以本层主动捕获。

### 反射失败的级联防护

`ReflectionCache._knownMissing` 一旦标记某符号，所有依赖该符号的模块在下一次 `GetHealth()` 都会显示低可用率。`Cheat_Manager` 在每分钟扫描一次所有模块的 `HealthReport`，新出现的 `Missing` 通过 `health-changed` 事件推送，UI 在对应面板顶部更新降级标记。

### 主线程派发队列保护

`MainThreadDispatcher` 当前没有暴露 `PendingCount` 之外的限流接口，本 spec 在 `GameBridge.WriteField` / `Invoke` 入口前先检查 `MainThreadDispatcher.PendingCount`，超过 200 时直接拒绝（R24.8），通过 IPC 推送 `toast`：

```csharp
if (MainThreadDispatcher.PendingCount > 200)
{
    Ctx.Ipc.PushToast("修改器繁忙，请稍后再试", ToastLevel.Warning);
    return;
}
```

### 冲突功能提示（R24.9）

`Cheat_Manager` 在配置变更时检查冲突表：

```csharp
private static readonly (string, string, string)[] ConflictTable = new[]
{
    ("player.lockHp",        "combat.playerInvincible", "锁血与无敌同时开启会重复"),
    ("player.lockMp",        "combat.infiniteMp",       "锁蓝与无限蓝同时开启会重复"),
    ("time.skipBehaviorCost","time.infiniteTiLi",       "跳过行动力消耗与无限体力作用相同"),
};
```

冲突时通过 `toast` 推送 info 级提示，不强制关闭任意一方。

### 日志切分与清理

- 路径：`<PluginPaths.PluginRoot>/Logs/JinguCheat.Cheats.<yyyyMMdd>.log`
- 切分：按日期，每日新建一个文件
- 保留：启动期扫描 `Logs` 目录，删除 mtime 早于 7 天前的文件（R24.5）
- 单文件大小：超过 50MB 时按 `.1` `.2` 后缀续写

## Correctness Properties

每个 property 命名为 "Property N: 简述"，并在末尾标注它对应到哪些 acceptance criteria。这些 properties 在测试阶段会用 FsCheck（C#）实现并跑至少 100 轮迭代。

### Property 1: 会话状态判定唯一性

For any (`SaveManager.Instance`, `Fight.GamePlay.Instance`, 任一 minigame window 的 `Opened` 状态) 三元组，`SessionDetector.Detect` 返回的状态在 `{Boot, Menu, Field, Combat, Minigame}` 之一，且对相同输入返回相同输出（确定性）。

**Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5**

### Property 2: 模块可用性裁剪

For any 当前会话状态 S 与模块 M，`UI.IsModuleEnabled(M, S) == M.AvailableIn.Contains(S) && !M.ReadOnlyIn.Contains(S)`，且裁剪在状态切换后 100ms 内完成。

**Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5**

### Property 3: Revert 还原原值

For any 模块 M 与字段集合 F，若 M 在 `OnSessionEnter` 时为 F 拍快照、在启用期间对 F 做了任意写入序列，则调用 `M.Revert()` 后 F 中每个字段的值必须等于快照值（除非快照已被显式清除）。

**Validates: Requirements 1.7, 1.8, 24.4, 24.7**

### Property 4: ReflectionCache 命中确定性

For any 符号路径 P 与缓存状态 C，`Cache.Resolve(P)` 在 P 有效时返回非 null 且与首次解析结果引用相等；P 无效时返回 null 且 P ∈ `KnownMissing`，后续调用立即返回 null（不重新反射）。

**Validates: Requirements 24.2**

### Property 5: 主线程派发顺序保留

For any 来自同一模块的写操作序列 [w1, w2, ..., wN]，它们通过 `GameBridge.WriteField` 提交后，在 Unity 主线程的执行顺序与提交顺序一致（FIFO）。

**Validates: Requirements 1.7, 24.4, 24.7**

### Property 6: 配置 round-trip

For any 合法 `CheatConfig` 实例 c1，`ConfigStore.Save(c1)` 后立即 `Load()` 得到 c2，则 c1.Equals(c2) 必须为 true（不失字段、不增字段）。

**Validates: Requirements 23.1, 23.4, 23.5**

### Property 7: schemaVersion 单调迁移

For any 配置文件 raw 与版本号序列 v0 < v1 < ... < currentVersion，`ConfigMigrator.Migrate(raw)` 调用每个 `MigrateVnToVn1` 恰好一次且按版本号递增顺序，迁移后 `raw["schemaVersion"] == currentVersion`。

**Validates: Requirements 23.7**

### Property 8: 批量操作进度单调性

For any 批量操作 op，`batch-progress` 事件流推送的 `percent` 序列单调非递减；最终 `percent == 100` 当且仅当 op 完成；中途 `Cancel(batchId)` 后不再推送进度事件。

**Validates: Requirements 5.3, 6.7, 9.3, 24.6**

### Property 9: 熔断不可恢复（直到重启）

For any 模块 M，若 `Tick` 连续抛出异常 ≥ 3 次，则后续 `OnSessionEnter` / `Tick` / `Handle` 调用必须立即返回（不执行任何写操作），直到进程重启或用户在 UI 中手动 `Reset`。

**Validates: Requirements 1.7, 24.4**

### Property 10: 输入钳制不溢出

For any 用户输入数值 v 与字段类型 T（Int32 / Single），通过模块写入时的钳制满足：
- `m_hp`：v ∈ [0, 999999]，开启"解除上限"时 v ∈ [0, Int32.MaxValue]
- `NpcInfo.m_money`：v ∈ [0, 9999999]
- `m_wuXueExpDic[id]`：v ∈ [0, 999999]

钳制后的值必须在目标 T 的合法范围内，不溢出。

**Validates: Requirements 2.6, 4.3, 9.5, 12.5**

### Property 11: 冷启动空状态安全

For any 进程启动到 `SaveManager.Instance != null` 之间的时间窗口 t，所有模块的 `Tick(t)` 不应抛异常、不应触发反射、不应向 IPC 推送任何业务数据（仅允许 session-changed 事件）。

**Validates: Requirements 1.5, 2.9**

### Property 12: 反射控制台路径解析

For any 路径字符串 P，若 P 形如 `T1.T2.f1.f2...fN` 且 `T1.T2` 是合法类型，每个 `fi` 是其前序 owner 的合法字段或属性，则 `PathResolver.TryResolve(P)` 返回 true 且 `member.Name == fN`；否则返回 false。

**Validates: Requirements 20.2, 20.3**

### Property 13: 写入类型转换矩阵

For any (目标字段类型 T, 用户输入字符串 s)，`ReflectionConsole.Write(P, s)` 的成败必须与下表一致：

| T | 输入 | 期望 |
|---|------|------|
| Int32 | "42" | 成功 |
| Int32 | "abc" | 失败 |
| Single | "3.14" | 成功 |
| Boolean | "true"/"false"/"1"/"0" | 成功 |
| Boolean | "yes" | 失败 |
| Enum E | E 中合法 name | 成功 |
| Enum E | E 中不存在的 name | 失败 |
| `Texture2D` 等 | 任意 | 失败 (`UNSUPPORTED_TYPE`) |

**Validates: Requirements 20.3**

### Property 14: 共享内存 ring buffer 不丢帧

For any 写入序列 [f1, f2, ..., fN]，若 ring buffer capacity 足以容纳所有未读帧（业务消息正常用法），则读端按相同顺序读到 [f1, f2, ..., fN]，无丢失、无重复、无错位。

**Validates: Requirements 23.1, 23.5**

## Testing Strategy

### 测试金字塔

```
┌─────────────────────┐
│  端到端冒烟（少量） │  在真实游戏内手动验证关键路径
├─────────────────────┤
│  集成测试（中等）   │  模拟 SaveData / Fight.GamePlay 对象，验证模块行为
├─────────────────────┤
│  属性测试（FsCheck）│  Property 1-14，每个 ≥ 100 轮迭代
├─────────────────────┤
│  单元测试（最多）   │  纯逻辑组件
└─────────────────────┘
```

### 单元测试覆盖（xUnit）

| 组件 | 关键 case |
|------|-----------|
| `SessionDetector` | 5 种状态各覆盖；优先级 Combat > Minigame > Field |
| `ReflectionCache` | 命中、未命中、KnownMissing 短路、嵌套类型（`Fight.GamePlay`） |
| `PathResolver` | 静态路径、嵌套字段、属性、类型前缀贪心匹配 |
| `BatchOperationRunner` | 分帧执行、Cancel、进度推送、空批次 |
| `ConfigMigrator` | v0 → v1 升级、未知 version 备份、Profile 切换 round-trip |
| `HotkeyProfile` | 注册、冲突检测、绑定/解绑、QuickBar 槽位映射 |
| `RingBuffer` | 写满、追读、跨 capacity 边界 |
| `EnumValue` | 命名空间嵌套 enum、ignoreCase、未知 name 返回 null |

### 属性测试（FsCheck）

每个 property 映射到一个 FsCheck `[Property]` 方法，标签格式 `Feature: cheat-features, Property {N}: {简述}`，至少 100 轮迭代。

由于游戏内对象（`SaveData`、`Role`）在测试环境不可用，编写一组 **mock 类型** 模拟反射目标：

```csharp
public sealed class FakeSaveData
{
    public float m_hp;
    public float m_mp;
    public IDictionary<int, int> m_itemDic = new Dictionary<int, int>();
    public ISet<int> m_completeHash = new HashSet<int>();
    public void ChangeItem(int id, int delta, bool show)
        { if (!m_itemDic.ContainsKey(id)) m_itemDic[id] = 0; m_itemDic[id] = Math.Max(0, m_itemDic[id] + delta); }
    public void CompleteTask(int id, bool show) { m_completeHash.Add(id); }
}
```

这样 `GameBridge` / `SaveManagerWrapper` 可以在测试中跑全套读写路径，验证 Property 3 / 5 / 8 / 10 等。

### 集成测试

集成测试运行在 .NET Framework 4.7.2 环境（与 Unity Mono 兼容），不依赖真实 Unity 进程。每个测试启动一个 `Cheat_Manager` 实例 + `FakeSaveManager`（提供 mock SaveData / GlobalData / Fight.GamePlay），通过同一份 IPC 协议（in-memory 替代共享内存）发送请求验证响应。

| 集成场景 | 覆盖 requirement |
|---------|------------------|
| 完整 Field 流程 | 注册 → OnSessionEnter → 一系列 Handle → Revert | R1.2, R1.7, R1.8 |
| Combat 进入与退出 | OnSessionExit Field 回滚 → OnSessionEnter Combat 快照 → 战斗结束回滚 | R1.3, R15-R17 |
| 配置 Profile 切换 | Snapshot all → SwitchProfile → Restore all | R23.6 |
| 紧急关闭 | Shift+Home → 全模块 Revert ≤ 1s | R24.7 |
| Assembly hash 不匹配 | 启动时显示 banner，所有功能仍可用 | R24.1 |

### 端到端冒烟（手动）

在真实游戏中按以下脚本执行，每个里程碑发版前完整跑一轮：

1. 启动游戏，验证 Boot → Menu 切换、UI 仅 4 个模块可用
2. 新建存档进入 Field，验证所有 Field 模块启用
3. 玩家面板：开 LockHp、扣血验证锁定生效；关闭后扣血正常下降
4. 物品面板：搜索"丹"，发放 99 个"金疮药"，背包数量正确
5. 任务面板：完成单个任务，游戏内显示完成
6. 进入战斗：验证 Combat 模块启用，开 PlayerInvincible，被攻击不掉血
7. 战斗结束：自动回滚战斗内修改
8. 进入炼丹：开 LianDanBestQuality，合成结果为最高品质
9. 配置：切换 Profile，所有开关重置；导出 JSON、导入回来 round-trip
10. 紧急关闭：开多个模块后按 Shift+Home，1 秒内全部归零
11. 关游戏：日志中"模块已 Revert"出现，存档未被污染

### 性能预算

| 场景 | 预算 |
|------|------|
| Cheat_Manager.Tick 单帧（无活动 Tick 模块） | < 0.1ms |
| Cheat_Manager.Tick 单帧（Combat 满 Tick 模块） | < 1.0ms |
| IPC 单请求处理（搜索物品 500 条） | < 10ms |
| 全部物品满批量操作（≈4000 个 id） | < 80 帧（≈1.3s @60fps） |
| 紧急关闭全部模块 Revert | < 1s（R24.7） |
| Profile 切换 | < 100ms（R23.6） |
| 配置文件 flush | < 50ms（debounce 500ms 后） |

### 测试环境要求

- Windows 10/11 x64
- .NET Framework 4.7.2 SDK
- xUnit + FsCheck.Xunit
- 模拟反射目标的 mock 程序集（在 `tests/JinguCheat.Cheat.Tests/` 下随测试代码维护）
- 真机冒烟需要游戏本体 + 已部署的 jingu-cheat-overlay 全部产物
