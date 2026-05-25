using System;
using System.Collections.Generic;
using System.IO;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;

// 别名:命名空间 GameBridge 与类型 GameBridge 同名,直接使用全限定写法会触发 CS0426。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// 修改器主控(Cheat_Manager)。详见 design.md §4 / §5 与 requirements.md R1.1–R1.8。
    /// </summary>
    /// <remarks>
    /// 职责:
    /// <list type="number">
    /// <item><description><b>装配</b>:<see cref="Initialize(string)"/> 建 <see cref="CheatSharedSegment"/>、
    ///     反射核心(<see cref="GameBridgeImpl"/> / <see cref="SaveManagerWrapper"/> / <see cref="DBLoadCatalog"/>),
    ///     IPC 三段(请求 reader / 响应 writer / 事件 writer)、<see cref="ConfigStore"/>(并加载配置)、
    ///     <see cref="HotkeyProfile"/> / <see cref="BatchOperationRunner"/> / <see cref="UIManagerProxy"/>,
    ///     最后组装成 <see cref="CheatContext"/> 与 <see cref="SessionDetector"/>。</description></item>
    /// <item><description><b>模块注册</b>:<see cref="RegisterModule(ICheatModule)"/> 把 22 个 Cheat_Module
    ///     按 design.md §5 表逐个加入。本类<b>不</b>把模块清单硬编码,而是开放注册 API,
    ///     由调用方(任务 6.5 的 JinguCheatComponent / 后续任务 9.x–12.x 的具体模块)决定时机,
    ///     这样无论顺序还是数量都不影响主控自身的单元测试。</description></item>
    /// <item><description><b>每帧驱动</b>:<see cref="Tick(long)"/> 串联 IPC pump → ConfigStore debounce →
    ///     每 100ms 调一次 <see cref="SessionDetector.Detect"/> → 状态切换走 <see cref="TransitionTo"/> →
    ///     按 <see cref="ICheatModule.TickIntervalMs"/> 调度模块 Tick。</description></item>
    /// <item><description><b>状态过渡</b>:<see cref="TransitionTo(SessionState)"/> 按 <see cref="ICheatModule.AvailableIn"/>
    ///     做"集合差"判定 —— 仅对从可用→不可用的模块调 <see cref="ICheatModule.OnSessionExit"/>,
    ///     对从不可用→可用的模块调 <see cref="ICheatModule.OnSessionEnter"/>;同时停留在两侧的模块不动,
    ///     这与 R1.3"切到 Combat 时保留 Field 类模块为只读态"的语义一致。</description></item>
    /// <item><description><b>退出回滚</b>:<see cref="Dispose()"/> 对所有已注册模块调 <see cref="ICheatModule.Revert"/>,
    ///     再释放 <see cref="CheatContext"/> 与 <see cref="CheatSharedSegment"/>。
    ///     <c>Application.quitting</c> 监听由任务 6.5 的 <c>JinguCheatComponent.OnDestroy</c> 接管,
    ///     管理器自身不依赖 Unity 生命周期,仍可在 xUnit 进程内端到端验证。</description></item>
    /// </list>
    ///
    /// 异常隔离原则:
    /// <list type="bullet">
    /// <item><description>每帧驱动路径(IPC pump / ConfigStore.Tick / Detect / 模块 Tick)各自 try/catch,
    ///     保证一个模块炸掉不会拖垮其他模块,也不会让主线程 <c>Update</c> 抛到上层。</description></item>
    /// <item><description>真正的熔断逻辑由 <see cref="CheatModuleBase"/> 内部维护(连续 3 次 Tick 异常 → trip),
    ///     主控只负责把异常吃掉并写日志,避免在两层之间重复计数。</description></item>
    /// </list>
    /// </remarks>
    public sealed partial class CheatManager : IDisposable
    {
        // ---- 公共常量 ------------------------------------------------------

        /// <summary>会话状态侦测节流间隔(毫秒)。design.md §4 规定为 100。</summary>
        public const int DetectIntervalMs = 100;

        // ---- 实例字段 ------------------------------------------------------

        private readonly List<ICheatModule> _modules = new List<ICheatModule>();
        private readonly Dictionary<string, long> _lastTickMs =
            new Dictionary<string, long>(StringComparer.Ordinal);

        private CheatContext _ctx;
        private SessionDetector _detector;
        private CheatSharedSegment _segment;
        private bool _ownsSegment;
        private EmergencyDisable _emergency;

        private SessionState _state = SessionState.Boot;
        // 用 long.MinValue 作为"尚未做过侦测"的哨兵值,这样首次 Tick 一定走 Detect 路径,
        // 不会因 nowMs == 0 + _lastDetectMs == 0 → 差为 0 < DetectIntervalMs 而错过初始化。
        private long _lastDetectMs = long.MinValue;

        private bool _initialized;
        private bool _disposed;

        // ---- 公开属性(供测试与诊断使用) ----------------------------------

        /// <summary>装配后的 <see cref="CheatContext"/>;<see cref="Initialize"/> 之前为 null。</summary>
        public CheatContext Context => _ctx;

        /// <summary>当前会话状态(默认 <see cref="SessionState.Boot"/>)。</summary>
        public SessionState CurrentState => _state;

        /// <summary>已注册模块的只读视图,迭代顺序与 Tick 调度顺序一致。</summary>
        public IReadOnlyList<ICheatModule> Modules => _modules;

        /// <summary>紧急关闭执行器(R24.7)。在 <see cref="Initialize"/> 之后才非 null。</summary>
        public EmergencyDisable Emergency => _emergency;

        /// <summary>是否已成功 Initialize。</summary>
        public bool IsInitialized => _initialized;

        /// <summary>是否已 Dispose。</summary>
        public bool IsDisposed => _disposed;

        // ---- 构造 ---------------------------------------------------------

        /// <summary>
        /// 默认构造。需要随后调用 <see cref="Initialize(string)"/> 完成依赖装配。
        /// </summary>
        public CheatManager() { }

        /// <summary>
        /// 测试 / 主控装配用构造:直接注入已构造好的 <see cref="CheatContext"/> 与
        /// <see cref="SessionDetector"/>,跳过 <see cref="Initialize(string)"/> 中的真实装配路径。
        /// </summary>
        /// <remarks>
        /// 单元测试通过此重载注入"用 fake 类型织成的 SessionDetector + 内存 ring 织成的 CheatContext",
        /// 既不依赖 Assembly-CSharp.dll 也不需要操作系统命名共享段,直接覆盖 RegisterModule /
        /// Tick / TransitionTo / Dispose 全部分支。
        /// </remarks>
        internal CheatManager(CheatContext ctx, SessionDetector detector)
        {
            _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
            _detector = detector ?? throw new ArgumentNullException(nameof(detector));
            _initialized = true;
        }

        // ---- 装配 ---------------------------------------------------------

        /// <summary>
        /// 装配主控:建共享段 → 装配反射核心 → 加载配置 → 启动 IPC server。
        /// 模块注册由调用方在 <see cref="Initialize"/> 之后通过 <see cref="RegisterModule(ICheatModule)"/> 完成。
        /// </summary>
        /// <param name="pluginRoot">插件目录绝对路径。<see cref="ConfigStore"/> 与日志输出基于此路径。</param>
        /// <returns>装配成功 true;捕获到任何异常一律记日志后返回 false,不向上抛(R1.9)。</returns>
        public bool Initialize(string pluginRoot)
        {
            // 生产路径:gameRoot 走 Bootstrap.PluginPaths.GameRoot(JinGu.exe 同级目录)。
            // 单元测试通过 internal 重载注入临时目录,避免依赖 AppDomain.BaseDirectory。
            return Initialize(pluginRoot, ResolveDefaultGameRoot());
        }

        /// <summary>
        /// 装配主控的可测试重载。
        /// </summary>
        /// <param name="pluginRoot">插件目录绝对路径。</param>
        /// <param name="gameRoot">
        /// 游戏根目录(JinGu.exe 所在目录)。<see cref="AssemblyCompatibilityCheck"/> 在此目录下
        /// 拼接 <c>JinGu_Data/Managed/Assembly-CSharp.dll</c>。允许传 null:此时不做兼容性自检,
        /// 用于单元测试无文件落盘的场景。
        /// </param>
        /// <returns>装配成功 true。</returns>
        internal bool Initialize(string pluginRoot, string gameRoot)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CheatManager));
            if (_initialized) return true;
            if (string.IsNullOrEmpty(pluginRoot))
                throw new ArgumentNullException(nameof(pluginRoot));

            try
            {
                // 1) Cheat 命名空间日志:静态目录初始化一次即可
                try
                {
                    string logDir = Path.Combine(pluginRoot, "Logs");
                    TaggedLogger.Initialize(logDir);
                }
                catch
                {
                    // 日志目录创建失败不阻塞主流程,所有 Log 调用降级为 no-op
                }

                var cheatLog = new TaggedLogger("CheatManager");

                // 2) 共享段:同名段已存在则附着,首启者写头部
                _segment = new CheatSharedSegment();
                _ownsSegment = true;

                // 3) 反射核心 + 强类型代理。
                //    现有的 GameBridge / SaveManagerWrapper / DBLoadCatalog 等组件在签名上接受
                //    Bootstrap.TaggedLogger,但其方法体在 xUnit 等无 Unity 环境会触发
                //    UnityEngine.CoreModule 加载失败。为保持主控在测试与生产路径上行为一致,
                //    全部传 null 而把 cheat 子系统的日志统一收敛到 Cheat.TaggedLogger;
                //    任务 6.7 会把这些组件迁移到 Cheat.TaggedLogger 后再补充上下文。
                var bridge = new GameBridgeImpl(log: null);
                var save = new SaveManagerWrapper(bridge, log: null);
                var catalog = new DBLoadCatalog(bridge, log: null);
                try { catalog.Initialize(); }
                catch (Exception ex) { cheatLog.Exception("DBLoadCatalog.Initialize", ex); }

                // 4) 配置 + 加载
                string configPath = Path.Combine(pluginRoot, ConfigStore.DefaultFileName);
                var config = new ConfigStore(configPath, log: null);
                config.Load();

                var hotkeys = new HotkeyProfile();

                // 5) IPC 三段 reader / writer。直接用 ViewPointer (Win32SharedMemory 路径)
                //    构造 RingBuffer，避开 Unity China strip 掉的 SafeMemoryMappedFileHandle。
                CheatEventStream events;
                unsafe
                {
                    byte* basePtr = (byte*)_segment.ViewPointer.ToPointer();
                    var reqReader = new RingBufferReader(
                        basePtr,
                        CheatControlConstants.ReqRingOffset,
                        CheatControlConstants.ReqRingSize);
                    var respWriter = new RingBufferWriter(
                        basePtr,
                        CheatControlConstants.RespRingOffset,
                        CheatControlConstants.RespRingSize);
                    var eventWriter = new RingBufferWriter(
                        basePtr,
                        CheatControlConstants.EventRingOffset,
                        CheatControlConstants.EventRingSize);

                    var ipc = new CheatIpcServer(reqReader, respWriter, log: null);
                    events = new CheatEventStream(eventWriter, log: null, segment: _segment);
                    var batch = new BatchOperationRunner();
                    // 任务 7.1: 给 runner 装上事件流 + 共享段联动通道,
                    // 这样 batch-progress / BatchInProgress / BatchPercent / BatchCancelRequested 全部生效。
                    batch.Configure(events, _segment, log: null);

                    // 6) GameBridge 拥塞反馈接到事件流(队列长度 > BusyThreshold 时弹 toast,R24.8)
                    bridge.SetBusyToastSink(text => events.PushToast(text, ToastLevel.Warning));

                    // 7) UI 代理 + SessionDetector
                    var ui = new UIManagerProxy(bridge, log: null);
                    _detector = new SessionDetector(bridge, save, ui);

                    // 8) Context(模块在 OnRegister 时才会拿到此引用)
                    _ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, cheatLog);
                }

                // 8.1) 装配紧急关闭(R24.7 / design.md §14)。
                //      modulesProvider 用 lambda 捕获最新的 _modules 列表,这样 7.2 之后注册的模块
                //      也会被 Trigger 看到——避免"先构造 EmergencyDisable 后注册模块"的顺序耦合。
                _emergency = new EmergencyDisable(
                    modulesProvider: () => _modules,
                    events: events,
                    segment: _segment,
                    log: new TaggedLogger("EmergencyDisable"));

                // 8.2) 在 HotkeyProfile 中登记默认 Shift+Home 动作。
                //      派发逻辑由任务 8.1 完成;这里只把"默认值 + handler"写进表,
                //      让 ConfigStore 能基于此表渲染出 UI 上的"恢复默认"按钮,
                //      也让任务 8.1 实现 TryDispatch 时直接读到 handler 引用。
                hotkeys.RegisterAction(new HotkeyAction(
                    id: EmergencyDisable.ActionId,
                    displayName: "紧急关闭全部模块",
                    defaultKey: "Home",
                    modifiers: "Shift",
                    handler: _emergency.Trigger));

                // 9) Assembly-CSharp.dll 兼容性自检(R24.1, design.md §15.5)
                //    - hash 不匹配:推 Banner(Warning)+ 写日志,但不阻塞模块装配
                //    - 文件读不到:仅写日志(用户可能装在非标准目录,缺失符号会由各模块 HealthReport 单独暴露)
                //    任何异常被 AssemblyCompatibilityCheck 内部吞掉,这里只读 CompatibilityStatus 决定输出。
                try { RunAssemblyCompatibilityCheck(gameRoot, config, events, cheatLog); }
                catch (Exception ex) { cheatLog.Exception("AssemblyCompatibilityCheck", ex); }

                _initialized = true;
                return true;
            }
            catch (Exception ex)
            {
                // 装配失败:释放已建段,避免下次启动时 magic 校验报"已存在但版本不匹配"
                try { _segment?.Dispose(); } catch { /* swallow */ }
                _segment = null;
                _ownsSegment = false;
                _ctx = null;
                _detector = null;

                // 走 Cheat.TaggedLogger 静态记录(若已 Initialize 过则真正落盘,否则 no-op)
                try { new TaggedLogger("CheatManager").Exception("Initialize 失败", ex); }
                catch { /* swallow */ }
                return false;
            }
        }

        // ---- 模块注册 ------------------------------------------------------

        /// <summary>
        /// 注册一个 Cheat_Module:加入内部清单 → 在 IPC router 上挂 Id → 调 <see cref="ICheatModule.OnRegister"/>。
        /// </summary>
        /// <param name="module">待注册模块。</param>
        /// <exception cref="ArgumentNullException"><paramref name="module"/> 为 null。</exception>
        /// <exception cref="ArgumentException">模块 <see cref="ICheatModule.Id"/> 为空,或同 Id 已注册。</exception>
        /// <exception cref="InvalidOperationException">未先 <see cref="Initialize"/>。</exception>
        /// <exception cref="ObjectDisposedException">已 Dispose。</exception>
        public void RegisterModule(ICheatModule module)
        {
            if (module == null) throw new ArgumentNullException(nameof(module));
            if (string.IsNullOrEmpty(module.Id))
                throw new ArgumentException("CheatManager.RegisterModule: module.Id 不能为空。", nameof(module));
            if (_disposed) throw new ObjectDisposedException(nameof(CheatManager));
            if (!_initialized || _ctx == null)
                throw new InvalidOperationException("CheatManager.RegisterModule: 必须先 Initialize。");

            // 拒绝重复 Id:防止 Tick 阶段对同一模块多次驱动,与 IPC router 的"后写覆盖"语义不同。
            for (int i = 0; i < _modules.Count; i++)
            {
                if (string.Equals(_modules[i].Id, module.Id, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        "CheatManager.RegisterModule: module Id '" + module.Id + "' 已被注册。",
                        nameof(module));
                }
            }

            _modules.Add(module);
            _ctx.Ipc.RegisterModule(module);

            try
            {
                module.OnRegister(_ctx);
            }
            catch (Exception ex)
            {
                // OnRegister 内部已由 CheatModuleBase 转 Trip + toast;主控仅再记一笔上下文。
                _ctx?.Log?.Exception("CheatManager.RegisterModule " + module.Id, ex);
            }
        }

        // ---- 主泵 ---------------------------------------------------------

        /// <summary>
        /// 每帧驱动入口。<paramref name="nowMs"/> 单调毫秒时间戳,通常由 JinguCheatComponent 提供。
        /// </summary>
        /// <remarks>
        /// 各步骤独立 try/catch:任意一环抛出仅写日志,不影响其他子步骤。这是"高可用主线程"的硬约束 ——
        /// 哪怕 IPC 帧损坏 / 配置写盘失败 / 检测器遇到反射异常,后续模块的 Tick 仍能照常执行。
        /// </remarks>
        public void Tick(long nowMs)
        {
            if (!_initialized || _disposed || _ctx == null) return;

            // 1) IPC 请求 → 响应:每帧最多消化 64 帧(CheatIpcServer.MaxFramesPerPump)
            try { _ctx.Ipc.Pump(nowMs); }
            catch (Exception ex) { _ctx.Log?.Exception("CheatManager.Tick CheatIpcServer.Pump", ex); }

            // 2) BatchOperationRunner:推进当前活跃批次,推送 batch-progress
            try { _ctx.Batch?.Tick(); }
            catch (Exception ex) { _ctx.Log?.Exception("CheatManager.Tick BatchOperationRunner.Tick", ex); }

            // 3) ConfigStore debounce flush(500ms 未再写则落盘)
            try { _ctx.Config.Tick(nowMs); }
            catch (Exception ex) { _ctx.Log?.Exception("CheatManager.Tick ConfigStore.Tick", ex); }

            // 4) 100ms 节流的会话状态侦测
            if (_detector != null && (_lastDetectMs == long.MinValue || nowMs - _lastDetectMs >= DetectIntervalMs))
            {
                _lastDetectMs = nowMs;
                SessionState detected;
                try { detected = _detector.Detect(); }
                catch (Exception ex)
                {
                    _ctx.Log?.Exception("CheatManager.Tick SessionDetector.Detect", ex);
                    detected = _state;
                }
                if (detected != _state) TransitionTo(detected);
            }

            // 5) 模块 Tick:仅对当前可用 + TickIntervalMs > 0 的模块按各自周期调度
            for (int i = 0; i < _modules.Count; i++)
            {
                var m = _modules[i];
                if (m.TickIntervalMs <= 0) continue;
                if (!m.AvailableIn.Contains(_state)) continue;

                long last;
                bool firstTick = !_lastTickMs.TryGetValue(m.Id, out last);
                // 首次 Tick 立即跑(避免高 TickIntervalMs 模块在 Initialize 后等待整个周期才生效);
                // 之后按 nowMs - last >= interval 节流。
                if (!firstTick && nowMs - last < m.TickIntervalMs) continue;

                try { m.Tick(nowMs); }
                catch (Exception ex)
                {
                    // CheatModuleBase 已自带 try/catch + 熔断计数;这里仅兜底"未走基类的非标准模块"。
                    _ctx.Log?.Exception("CheatManager.Tick " + m.Id, ex);
                }
                _lastTickMs[m.Id] = nowMs;
            }
        }

        // ---- 状态切换 ------------------------------------------------------

        /// <summary>
        /// 把会话状态切换到 <paramref name="newState"/>:
        /// 对从可用→不可用的模块调 <see cref="ICheatModule.OnSessionExit"/>;
        /// 对从不可用→可用的模块调 <see cref="ICheatModule.OnSessionEnter"/>;
        /// 同时仍可用的模块不动(R1.3"保留 Field 类模块为只读态");
        /// 最后通过事件流推送 <c>session-changed</c> 让 Web_UI 重新渲染禁用态(R1.1–R1.4)。
        /// </summary>
        /// <param name="newState">目标会话状态。等于当前状态时本方法 no-op。</param>
        public void TransitionTo(SessionState newState)
        {
            if (_disposed || _ctx == null) return;
            if (newState == _state) return;

            var old = _state;

            // 1) Exit:旧状态可用而新状态不可用的模块下场
            for (int i = 0; i < _modules.Count; i++)
            {
                var m = _modules[i];
                bool oldAvailable = m.AvailableIn.Contains(old);
                bool newAvailable = m.AvailableIn.Contains(newState);
                if (oldAvailable && !newAvailable)
                {
                    try { m.OnSessionExit(old); }
                    catch (Exception ex)
                    {
                        _ctx.Log?.Exception("CheatManager.TransitionTo OnSessionExit " + m.Id, ex);
                    }
                }
            }

            // 2) 提前推进 _state,这样 Enter 钩子能通过 CheatManager.CurrentState 读到目标状态。
            //    Enter 与 Exit 的相对顺序保持"先 Exit 后 Enter",避免同一帧内两个互斥模块同时持有 SaveData 写权限。
            _state = newState;

            // 3) Enter:旧状态不可用而新状态可用的模块上场
            for (int i = 0; i < _modules.Count; i++)
            {
                var m = _modules[i];
                bool oldAvailable = m.AvailableIn.Contains(old);
                bool newAvailable = m.AvailableIn.Contains(newState);
                if (!oldAvailable && newAvailable)
                {
                    try { m.OnSessionEnter(newState); }
                    catch (Exception ex)
                    {
                        _ctx.Log?.Exception("CheatManager.TransitionTo OnSessionEnter " + m.Id, ex);
                    }
                }
            }

            // 3.5) Menu→Field 边沿:派发 IMenuToFieldHook 给关心该过渡的模块(R1.6)。
            //      之所以不复用 OnSessionEnter:save-manager 模块 AvailableIn = All ∪ Menu,
            //      Menu→Field 切换里两侧都"可用",上面的差集判定不会触发它的 OnEnter,
            //      只能靠这条专用边沿钩子驱动"读档完成自动备份"。
            //      单模块异常独立 try/catch,不影响其他模块。
            if (old == SessionState.Menu && newState == SessionState.Field)
            {
                for (int i = 0; i < _modules.Count; i++)
                {
                    if (_modules[i] is IMenuToFieldHook hook)
                    {
                        try { hook.OnMenuToField(); }
                        catch (Exception ex)
                        {
                            _ctx.Log?.Exception("CheatManager.TransitionTo MenuToFieldHook " + _modules[i].Id, ex);
                        }
                    }
                }
            }

            // 4) 通知 UI 重渲染。事件 ring 满 / 节流命中都不会向上抛,这里不需要包 try/catch;
            //    PushSessionChanged 内部已对所有失败路径做了软丢弃。
            try { _ctx.Events.PushSessionChanged(old, newState); }
            catch (Exception ex)
            {
                _ctx.Log?.Exception("CheatManager.TransitionTo PushSessionChanged", ex);
            }
        }

        // ---- 释放 ---------------------------------------------------------

        /// <summary>
        /// 释放主控:对所有已注册模块逐个调 <see cref="ICheatModule.Revert"/> →
        /// 释放 <see cref="CheatContext"/>(进而释放其持有的 IDisposable 子组件) → 释放共享段。
        /// </summary>
        /// <remarks>
        /// 3 秒超时(R1.8)由 <c>JinguCheatComponent.OnDestroy</c> 在调用本方法时通过
        /// <c>Task.Run + Wait(timeout)</c> 实现,本类自身不限制单步耗时,仅保证逐项 try/catch 不抛出。
        /// </remarks>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // 1) Revert:游戏退出前必须把 SaveData 字段恢复到修改器加载前的快照(R1.8)
            for (int i = 0; i < _modules.Count; i++)
            {
                var m = _modules[i];
                try { m.Revert(); }
                catch (Exception ex)
                {
                    _ctx?.Log?.Exception("CheatManager.Dispose Revert " + m.Id, ex);
                }
            }

            // 2) 释放 Context 持有的子组件(目前 CheatContext.Dispose 是 placeholder,
            //    但一旦其内部加上 IPC / Config / Events 的 Dispose 调用,本路径自动生效)。
            try { _ctx?.Dispose(); } catch { /* swallow */ }
            try { _ctx?.Config?.Dispose(); } catch { /* swallow */ }

            // 3) 释放共享段(仅当本管理器是首启者时;测试通过 internal 构造注入的段不归我们管)
            if (_ownsSegment)
            {
                try { _segment?.Dispose(); } catch { /* swallow */ }
            }

            _segment = null;
            _ctx = null;
            _detector = null;
        }

        // ---- 内部辅助 ------------------------------------------------------

        /// <summary>
        /// 推导生产环境的游戏根目录,封装为单独方法以便单元测试通过 internal 重载绕过。
        /// </summary>
        /// <remarks>
        /// 当前实现直接读 <see cref="Bootstrap.PluginPaths.GameRoot"/>;后者在游戏内由 Mono 嵌入加载时
        /// 会回落到 <c>AppDomain.BaseDirectory</c>(即 <c>JinGu.exe</c> 所在目录),与 design.md §15.5
        /// 描述的 <c>&lt;GameRoot&gt;/JinGu_Data/Managed/Assembly-CSharp.dll</c> 路径一致。
        /// xUnit 进程内 <see cref="AppDomain.BaseDirectory"/> 通常是 testhost 目录,所以单元测试
        /// 应通过 <see cref="Initialize(string,string)"/> 重载注入临时目录,而不是依赖此方法。
        /// </remarks>
        private static string ResolveDefaultGameRoot()
        {
            try { return Bootstrap.PluginPaths.GameRoot; }
            catch { return null; }
        }

        /// <summary>
        /// 执行 Assembly-CSharp.dll 兼容性自检并按结果上报。任务 6.6 / R24.1 / design.md §15.5。
        /// </summary>
        /// <remarks>
        /// 三种走向:
        /// <list type="bullet">
        /// <item><description><see cref="AssemblyCompatibilityCheck.CompatibilityStatus.Match"/>:
        ///   仅写一条 Info 日志,不通知 UI。</description></item>
        /// <item><description><see cref="AssemblyCompatibilityCheck.CompatibilityStatus.Mismatch"/>:
        ///   推 Banner(Warning)告知"游戏版本可能不兼容",同时写 Warning 日志记录 hash。
        ///   横幅不阻塞,模块装配继续走;真正缺失的反射符号会由各模块 <c>HealthReport</c> 单独暴露。</description></item>
        /// <item><description><see cref="AssemblyCompatibilityCheck.CompatibilityStatus.Unknown"/>:
        ///   读不到文件 / 计算失败,仅写一条 Warning 日志,不弹 Banner——避免对"插件部署在非标准位置"的
        ///   合法用例误报警。</description></item>
        /// </list>
        /// 该方法对外暴露为 <c>internal</c>,允许单元测试直接驱动而不必经过完整的
        /// <see cref="CheatManager.Initialize(string)"/> 路径。
        /// </remarks>
        internal static void RunAssemblyCompatibilityCheck(
            string gameRoot,
            ConfigStore config,
            CheatEventStream events,
            TaggedLogger log)
        {
            if (string.IsNullOrEmpty(gameRoot))
            {
                log?.Warning("AssemblyCompatibilityCheck 跳过:无法解析 GameRoot");
                return;
            }

            string assemblyPath = AssemblyCompatibilityCheck.ResolveAssemblyPath(gameRoot);
            var known = config?.Current?.KnownAssemblyHashes;
            var result = AssemblyCompatibilityCheck.Check(assemblyPath, known);

            switch (result.Status)
            {
                case AssemblyCompatibilityCheck.CompatibilityStatus.Match:
                    log?.Info("Assembly-CSharp.dll 兼容性自检通过 hash=" + result.Hash);
                    break;

                case AssemblyCompatibilityCheck.CompatibilityStatus.Mismatch:
                    {
                        // 短 hash 用于 UI 文案,完整 hash 写日志让用户能精确加入 KnownAssemblyHashes。
                        string shortHash = result.Hash != null && result.Hash.Length >= 8
                            ? result.Hash.Substring(0, 8)
                            : (result.Hash ?? string.Empty);
                        events?.PushBanner(
                            "游戏版本可能不兼容(hash=" + shortHash + "...),部分功能可能失效",
                            BannerLevel.Warning);
                        log?.Warning("Assembly-CSharp.dll hash " + result.Hash + " 不在 KnownAssemblyHashes 列表中");
                        break;
                    }

                case AssemblyCompatibilityCheck.CompatibilityStatus.Unknown:
                    log?.Warning("Assembly-CSharp.dll 自检失败:无法读取 " + assemblyPath);
                    break;
            }
        }
    }
}
