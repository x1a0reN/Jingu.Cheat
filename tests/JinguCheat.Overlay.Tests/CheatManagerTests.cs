using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

// 命名空间 GameBridge 与类型 GameBridge 同名,直接全限定会触发 CS0426。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// CheatManager 单元测试。覆盖 design.md §4 + tasks.md 6.4 的全部约束。
    /// </summary>
    /// <remarks>
    /// 覆盖目标:
    /// <list type="bullet">
    /// <item><description>Initialize 装配 Context 与共享段;失败路径返回 false 不抛。</description></item>
    /// <item><description>RegisterModule:必传校验 / 重复 Id 拒绝 / OnRegister 注入 Context。</description></item>
    /// <item><description>RegisterModule 同步把模块挂到 CheatIpcServer router(IPC 帧 module 字段可命中)。</description></item>
    /// <item><description>Tick:同状态不重复调 Enter / Exit;按 TickIntervalMs 节流;
    ///     SessionDetector 检测到切换时自动 TransitionTo。</description></item>
    /// <item><description>TransitionTo:按 AvailableIn 集合差判定 Enter / Exit;
    ///     仍可用的模块不重复 Enter(R1.3 只读保留语义);推送 session-changed 事件。</description></item>
    /// <item><description>Dispose:对所有模块调 Revert,幂等可多次调用。</description></item>
    /// </list>
    /// </remarks>
    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class CheatManagerTests : IDisposable
    {
        // ---- 测试夹具用的事件 ring fixture ---------------------------------

        private const long EventRingOffset = 0;
        private const uint EventCapacity = 16 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;
        private readonly RingBufferReader _reqReader;
        private readonly RingBufferWriter _respWriter;

        // 请求 / 响应 ring 在另一段 mmf 上,避免和事件 ring 串扰
        private readonly MemoryMappedFile _ipcMmf;
        private readonly MemoryMappedViewAccessor _ipcAccessor;
        private const long ReqRingOffset = 0;
        private const uint ReqCapacity = 16 * 1024;
        private const long RespRingOffset = CheatControlConstants.RingHeaderSize + ReqCapacity;
        private const uint RespCapacity = 16 * 1024;
        private const long IpcTotalSize =
            CheatControlConstants.RingHeaderSize + ReqCapacity +
            CheatControlConstants.RingHeaderSize + RespCapacity;

        private readonly string _tempConfigPath;

        public CheatManagerTests()
        {
            // 事件 ring
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            // 请求 + 响应 ring(同一段 mmf 上两个 ring header)
            _ipcMmf = MemoryMappedFile.CreateNew(null, IpcTotalSize);
            _ipcAccessor = _ipcMmf.CreateViewAccessor(0, IpcTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_ipcAccessor, ReqRingOffset, ReqCapacity);
            RingBufferLayout.WriteHeader(_ipcAccessor, RespRingOffset, RespCapacity);
            _reqReader = new RingBufferReader(_ipcAccessor, ReqRingOffset, ReqCapacity);
            _respWriter = new RingBufferWriter(_ipcAccessor, RespRingOffset, RespCapacity);

            _tempConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_CheatManager_" + Guid.NewGuid().ToString("N") + ".json");
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { _ipcAccessor?.Dispose(); } catch { /* ignore */ }
            try { _ipcMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tempConfigPath)) File.Delete(_tempConfigPath); } catch { /* ignore */ }
        }

        // ---- 测试用模块 ----------------------------------------------------

        /// <summary>
        /// 把 CheatModuleBase 的钩子全部记录下来的"白盒"模块,
        /// 通过构造参数配置 Id / DisplayName / AvailableIn / TickIntervalMs。
        /// </summary>
        private sealed class RecordingModule : CheatModuleBase
        {
            private readonly string _id;
            private readonly SessionMask _avail;
            private readonly int _tickInterval;

            public RecordingModule(string id, SessionMask avail, int tickInterval = 0)
            {
                _id = id;
                _avail = avail;
                _tickInterval = tickInterval;
            }

            public override string Id => _id;
            public override string DisplayName => _id;
            public override SessionMask AvailableIn => _avail;
            public override int TickIntervalMs => _tickInterval;

            public List<string> Calls { get; } = new List<string>();
            public bool RegisterReceivedCtx { get; private set; }

            public override CheatResponse Handle(CheatRequest req)
            {
                Calls.Add("Handle:" + req.Op);
                return CheatResponse.Ok();
            }

            protected override void OnRegisterCore()
            {
                Calls.Add("OnRegister");
                RegisterReceivedCtx = Ctx != null;
            }

            protected override void TakeSnapshot()
            {
                Calls.Add("TakeSnapshot");
                Originals[_id + ".tag"] = 1;
            }

            protected override void OnEnter(SessionState state) => Calls.Add("OnEnter:" + state);
            protected override void OnExit(SessionState state) => Calls.Add("OnExit:" + state);
            protected override void OnTick(long nowMs) => Calls.Add("Tick:" + nowMs);
            protected override void OnRevert() => Calls.Add("OnRevert");
        }

        // ---- Fake 单例 fixture(SessionDetector 用) ------------------------

        /// <summary>
        /// 模拟 SaveManager 单例:与 SessionDetectorTests 中的 FakeSessionSaveManager 等价,
        /// 但用独立类型避免静态字段串扰。
        /// </summary>
        public sealed class FakeManagerSaveManager
        {
            public static FakeManagerSaveManager Instance;
            public object m_saveData;
            public object m_globalData;
        }

        public sealed class FakeManagerSaveData { }

        public sealed class FakeManagerFightGamePlay
        {
            public static FakeManagerFightGamePlay Instance;
            public object m_actionRole;
        }

        public sealed class FakeManagerSceneMgr
        {
            public static FakeManagerSceneMgr Instance;
            public FakeManagerSceneEnum m_curScene = FakeManagerSceneEnum.None;
        }

        public enum FakeManagerSceneEnum { None, Login, Field, Combat }

        // ---- 工厂 ----------------------------------------------------------

        private CheatContext BuildContext(out GameBridgeImpl bridge, out SaveManagerWrapper save)
        {
            // 主线程派发器同步执行,避免 xUnit 没有主线程信标
            bridge = new GameBridgeImpl(action => action(), null);
            save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeManagerSaveManager).FullName,
                recoverTypeName: typeof(FakeRecoverType).FullName,
                effectIdTypeName: typeof(FakeEffectId).FullName,
                saveEnumTypeName: typeof(FakeSaveEnum).FullName);

            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tempConfigPath);
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_reqReader, _respWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("CheatManagerTests");
            return new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);
        }

        private SessionDetector BuildDetector(GameBridgeImpl bridge, SaveManagerWrapper save)
        {
            return new SessionDetector(
                bridge,
                save,
                ui: null,
                fightTypeName: typeof(FakeManagerFightGamePlay).FullName,
                fightActionRoleField: "m_actionRole",
                sceneMgrTypeName: typeof(FakeManagerSceneMgr).FullName,
                sceneMgrCurSceneField: "m_curScene",
                sceneEnumTypeName: typeof(FakeManagerSceneEnum).FullName,
                sceneEnumLoginMember: "Login");
        }

        private CheatManager BuildManager(out CheatContext ctx)
        {
            ctx = BuildContext(out var bridge, out var save);
            var detector = BuildDetector(bridge, save);
            return new CheatManager(ctx, detector);
        }

        private string DequeueEventJson()
        {
            Assert.True(_eventReader.TryDequeue(out var frame), "期望事件 ring 中有一帧");
            uint length = BitConverter.ToUInt32(frame, 0);
            int bodyLen = (int)(length - CheatControlConstants.FrameHeaderSize);
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }

        private void DrainEventQueue()
        {
            while (_eventReader.TryDequeue(out _)) { /* discard */ }
        }

        private static void ResetFakeSingletons()
        {
            FakeManagerSaveManager.Instance = null;
            FakeManagerFightGamePlay.Instance = null;
            FakeManagerSceneMgr.Instance = null;
        }

        // =====================================================================
        // Initialize
        // =====================================================================

        [Fact]
        public void Initialize_NullPluginRoot_Throws()
        {
            using (var mgr = new CheatManager())
            {
                Assert.Throws<ArgumentNullException>(() => mgr.Initialize(null));
                Assert.Throws<ArgumentNullException>(() => mgr.Initialize(""));
            }
        }

        [Fact]
        public void Initialize_BuildsContextAndSegment_AllDependenciesNonNull()
        {
            // 真实装配走一次,验证 Context 上的全部 9 个依赖均非空。
            // 共享段在系统命名空间下创建,Dispose 时释放;同测试在并发场景需要避让命名冲突,
            // 这里使用默认段名 + 测试结束立即 Dispose 即可保证段被回收。
            string root = Path.Combine(Path.GetTempPath(), "JinguCheatTest_Init_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                using (var mgr = new CheatManager())
                {
                    bool ok = mgr.Initialize(root);
                    Assert.True(ok, "Initialize 必须返回 true");
                    Assert.True(mgr.IsInitialized);
                    Assert.NotNull(mgr.Context);
                    Assert.NotNull(mgr.Context.Bridge);
                    Assert.NotNull(mgr.Context.Save);
                    Assert.NotNull(mgr.Context.Catalog);
                    Assert.NotNull(mgr.Context.Config);
                    Assert.NotNull(mgr.Context.Hotkeys);
                    Assert.NotNull(mgr.Context.Ipc);
                    Assert.NotNull(mgr.Context.Events);
                    Assert.NotNull(mgr.Context.Batch);
                    Assert.NotNull(mgr.Context.Log);
                    Assert.Equal(SessionState.Boot, mgr.CurrentState);
                    Assert.Empty(mgr.Modules);
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { /* ignore */ }
            }
        }

        [Fact]
        public void Initialize_Twice_IsIdempotent()
        {
            string root = Path.Combine(Path.GetTempPath(), "JinguCheatTest_InitTwice_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                using (var mgr = new CheatManager())
                {
                    Assert.True(mgr.Initialize(root));
                    var ctxFirst = mgr.Context;

                    // 第二次调用应直接返回 true,不重新装配 Context。
                    Assert.True(mgr.Initialize(root));
                    Assert.Same(ctxFirst, mgr.Context);
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { /* ignore */ }
            }
        }

        // =====================================================================
        // RegisterModule
        // =====================================================================

        [Fact]
        public void RegisterModule_NullModule_Throws()
        {
            using (var mgr = BuildManager(out _))
            {
                Assert.Throws<ArgumentNullException>(() => mgr.RegisterModule(null));
            }
        }

        [Fact]
        public void RegisterModule_BeforeInitialize_Throws()
        {
            using (var mgr = new CheatManager())
            {
                var module = new RecordingModule("test", SessionMask.All);
                Assert.Throws<InvalidOperationException>(() => mgr.RegisterModule(module));
            }
        }

        [Fact]
        public void RegisterModule_AddsModuleAndInjectsContext()
        {
            using (var mgr = BuildManager(out var ctx))
            {
                var module = new RecordingModule("player", SessionMask.Field);

                mgr.RegisterModule(module);

                Assert.Single(mgr.Modules);
                Assert.Same(module, mgr.Modules[0]);
                Assert.Contains("OnRegister", module.Calls);
                Assert.True(module.RegisterReceivedCtx, "OnRegister 必须收到非 null Context");
            }
        }

        [Fact]
        public void RegisterModule_AlsoRegistersInIpcRouter()
        {
            // 注册到 router 后,Pump 收到 module 字段相同的请求帧应路由到本模块的 Handle。
            using (var mgr = BuildManager(out var ctx))
            {
                var module = new RecordingModule("inventory", SessionMask.All);
                mgr.RegisterModule(module);

                Assert.Same(module, ctx.Ipc.GetModule("inventory"));
            }
        }

        [Fact]
        public void RegisterModule_DuplicateId_Throws()
        {
            using (var mgr = BuildManager(out _))
            {
                mgr.RegisterModule(new RecordingModule("dup", SessionMask.All));
                Assert.Throws<ArgumentException>(
                    () => mgr.RegisterModule(new RecordingModule("dup", SessionMask.All)));
            }
        }

        [Fact]
        public void RegisterModule_EmptyId_Throws()
        {
            using (var mgr = BuildManager(out _))
            {
                Assert.Throws<ArgumentException>(
                    () => mgr.RegisterModule(new RecordingModule("", SessionMask.All)));
            }
        }

        // =====================================================================
        // Tick:同状态不重复调 Enter / Exit
        // =====================================================================

        [Fact]
        public void Tick_NoStateChange_DoesNotInvokeEnterOrExit()
        {
            ResetFakeSingletons();
            try
            {
                using (var mgr = BuildManager(out _))
                {
                    var fieldOnly = new RecordingModule("player", SessionMask.Field);
                    mgr.RegisterModule(fieldOnly);
                    fieldOnly.Calls.Clear();

                    // 没有任何 fake 单例就绪 → SessionDetector.Detect == Boot,
                    // 而 _state 默认就是 Boot,于是不应触发 TransitionTo
                    mgr.Tick(0);
                    mgr.Tick(150);

                    Assert.DoesNotContain(fieldOnly.Calls, c => c.StartsWith("OnEnter"));
                    Assert.DoesNotContain(fieldOnly.Calls, c => c.StartsWith("OnExit"));
                    Assert.Equal(SessionState.Boot, mgr.CurrentState);
                }
            }
            finally { ResetFakeSingletons(); }
        }

        [Fact]
        public void Tick_DetectsStateChange_AndCallsTransitionTo()
        {
            ResetFakeSingletons();
            try
            {
                using (var mgr = BuildManager(out _))
                {
                    var fieldModule = new RecordingModule("inv", SessionMask.Field);
                    mgr.RegisterModule(fieldModule);
                    fieldModule.Calls.Clear();
                    DrainEventQueue();

                    // 让 SessionDetector 在第一次 Detect 时返回 Field
                    FakeManagerSaveManager.Instance = new FakeManagerSaveManager
                    {
                        m_saveData = new FakeManagerSaveData()
                    };

                    mgr.Tick(0);

                    Assert.Equal(SessionState.Field, mgr.CurrentState);
                    Assert.Contains("TakeSnapshot", fieldModule.Calls);
                    Assert.Contains("OnEnter:Field", fieldModule.Calls);

                    // 事件流上必有一帧 session-changed
                    string json = DequeueEventJson();
                    Assert.Contains("\"topic\":\"" + CheatEventStream.TopicSessionChanged + "\"", json);
                    Assert.Contains("\"from\":\"Boot\"", json);
                    Assert.Contains("\"to\":\"Field\"", json);
                }
            }
            finally { ResetFakeSingletons(); }
        }

        [Fact]
        public void Tick_DetectInterval_OnlyDetectsOnceWithin100Ms()
        {
            ResetFakeSingletons();
            try
            {
                using (var mgr = BuildManager(out _))
                {
                    var fieldModule = new RecordingModule("inv", SessionMask.Field);
                    mgr.RegisterModule(fieldModule);
                    fieldModule.Calls.Clear();
                    DrainEventQueue();

                    // 第一次 Detect:状态为 Boot
                    mgr.Tick(0);
                    Assert.Equal(SessionState.Boot, mgr.CurrentState);

                    // 中间把 SaveData 装上;但仅过去 50ms,不应再次 Detect → 仍为 Boot
                    FakeManagerSaveManager.Instance = new FakeManagerSaveManager
                    {
                        m_saveData = new FakeManagerSaveData()
                    };
                    mgr.Tick(50);
                    Assert.Equal(SessionState.Boot, mgr.CurrentState);

                    // 100ms 后再 Detect → 切到 Field
                    mgr.Tick(100);
                    Assert.Equal(SessionState.Field, mgr.CurrentState);
                }
            }
            finally { ResetFakeSingletons(); }
        }

        // =====================================================================
        // TransitionTo
        // =====================================================================

        [Fact]
        public void TransitionTo_SameState_IsNoop()
        {
            using (var mgr = BuildManager(out _))
            {
                var module = new RecordingModule("player", SessionMask.Boot);
                mgr.RegisterModule(module);
                module.Calls.Clear();
                DrainEventQueue();

                mgr.TransitionTo(SessionState.Boot);

                Assert.Empty(module.Calls);
                Assert.False(_eventReader.TryDequeue(out _),
                    "同状态切换不应推送 session-changed");
            }
        }

        [Fact]
        public void TransitionTo_FieldToCombat_CallsOnSessionExitOnFieldOnlyModules()
        {
            using (var mgr = BuildManager(out _))
            {
                // 仅 Field 可用(战斗时需被 Exit)
                var fieldOnly = new RecordingModule("npc", SessionMask.Field);
                // Field + Combat 都可用(战斗时保留只读,不应再次 Enter)
                var both = new RecordingModule("player", SessionMask.Field | SessionMask.Combat);
                // 仅 Combat 可用(应被 Enter)
                var combatOnly = new RecordingModule("combat", SessionMask.Combat);

                mgr.RegisterModule(fieldOnly);
                mgr.RegisterModule(both);
                mgr.RegisterModule(combatOnly);

                // 先到 Field:fieldOnly + both 都被 Enter,combatOnly 不动
                mgr.TransitionTo(SessionState.Field);

                fieldOnly.Calls.Clear();
                both.Calls.Clear();
                combatOnly.Calls.Clear();
                DrainEventQueue();

                // Field → Combat
                mgr.TransitionTo(SessionState.Combat);

                Assert.Contains("OnExit:Field", fieldOnly.Calls);
                Assert.DoesNotContain("OnEnter:Combat", fieldOnly.Calls);

                // 同时可用的模块应保持沉默(R1.3 只读保留)
                Assert.DoesNotContain(both.Calls, c => c.StartsWith("OnExit"));
                Assert.DoesNotContain(both.Calls, c => c.StartsWith("OnEnter"));

                Assert.Contains("OnEnter:Combat", combatOnly.Calls);
                Assert.DoesNotContain("OnExit:Combat", combatOnly.Calls);

                // 切换事件:from=Field, to=Combat
                string json = DequeueEventJson();
                Assert.Contains("\"from\":\"Field\"", json);
                Assert.Contains("\"to\":\"Combat\"", json);
            }
        }

        [Fact]
        public void TransitionTo_BootToField_OnlyEnters()
        {
            using (var mgr = BuildManager(out _))
            {
                var fieldModule = new RecordingModule("inv", SessionMask.Field);
                mgr.RegisterModule(fieldModule);
                fieldModule.Calls.Clear();
                DrainEventQueue();

                mgr.TransitionTo(SessionState.Field);

                Assert.Equal(SessionState.Field, mgr.CurrentState);
                Assert.DoesNotContain(fieldModule.Calls, c => c.StartsWith("OnExit"));
                Assert.Contains("TakeSnapshot", fieldModule.Calls);
                Assert.Contains("OnEnter:Field", fieldModule.Calls);
            }
        }

        [Fact]
        public void TransitionTo_PushesSessionChangedEventWithFromAndTo()
        {
            using (var mgr = BuildManager(out _))
            {
                DrainEventQueue();
                mgr.TransitionTo(SessionState.Menu);

                string json = DequeueEventJson();
                Assert.Contains("\"topic\":\"" + CheatEventStream.TopicSessionChanged + "\"", json);
                Assert.Contains("\"from\":\"Boot\"", json);
                Assert.Contains("\"to\":\"Menu\"", json);
            }
        }

        // =====================================================================
        // Tick:TickIntervalMs 节流
        // =====================================================================

        [Fact]
        public void Tick_RespectsTickIntervalMs()
        {
            ResetFakeSingletons();
            try
            {
                using (var mgr = BuildManager(out _))
                {
                    // TickIntervalMs = 200, 在 Field 下可用
                    var module = new RecordingModule("player", SessionMask.Field, tickInterval: 200);
                    mgr.RegisterModule(module);

                    // 进入 Field
                    FakeManagerSaveManager.Instance = new FakeManagerSaveManager
                    {
                        m_saveData = new FakeManagerSaveData()
                    };
                    mgr.Tick(0);
                    Assert.Equal(SessionState.Field, mgr.CurrentState);

                    int tickCountAfterEnter = CountCalls(module.Calls, "Tick:");
                    // 首次 Tick 应立即触发一次(避免长间隔模块开机后还要等整个周期)
                    Assert.Equal(1, tickCountAfterEnter);

                    // 100ms 后(< 200) → 不应再次 Tick;但 Detect 仍每 100ms 一次,所以 nowMs 必须跨 100ms
                    mgr.Tick(100);
                    Assert.Equal(1, CountCalls(module.Calls, "Tick:"));

                    // 200ms 后 → 应再触发
                    mgr.Tick(200);
                    Assert.Equal(2, CountCalls(module.Calls, "Tick:"));

                    // 300ms 后(< 400) → 不应触发
                    mgr.Tick(300);
                    Assert.Equal(2, CountCalls(module.Calls, "Tick:"));

                    // 400ms 后 → 触发第三次
                    mgr.Tick(400);
                    Assert.Equal(3, CountCalls(module.Calls, "Tick:"));
                }
            }
            finally { ResetFakeSingletons(); }
        }

        [Fact]
        public void Tick_ZeroIntervalModule_NeverTicked()
        {
            ResetFakeSingletons();
            try
            {
                using (var mgr = BuildManager(out _))
                {
                    var module = new RecordingModule("inv", SessionMask.All, tickInterval: 0);
                    mgr.RegisterModule(module);

                    // 强制进入 Field 让 AvailableIn 命中
                    FakeManagerSaveManager.Instance = new FakeManagerSaveManager
                    {
                        m_saveData = new FakeManagerSaveData()
                    };
                    mgr.Tick(0);
                    mgr.Tick(500);
                    mgr.Tick(1000);

                    // TickIntervalMs == 0 表示"不需要周期 Tick",仅响应 IPC / 事件
                    Assert.DoesNotContain(module.Calls, c => c.StartsWith("Tick:"));
                }
            }
            finally { ResetFakeSingletons(); }
        }

        [Fact]
        public void Tick_ModuleNotAvailableInState_IsSkipped()
        {
            ResetFakeSingletons();
            try
            {
                using (var mgr = BuildManager(out _))
                {
                    // Combat-only 模块,Boot 状态下不应 Tick
                    var combat = new RecordingModule("combat", SessionMask.Combat, tickInterval: 16);
                    mgr.RegisterModule(combat);

                    mgr.Tick(0);
                    mgr.Tick(100);
                    mgr.Tick(200);

                    Assert.DoesNotContain(combat.Calls, c => c.StartsWith("Tick:"));
                }
            }
            finally { ResetFakeSingletons(); }
        }

        // =====================================================================
        // Dispose
        // =====================================================================

        [Fact]
        public void Dispose_CallsRevertOnAllModules()
        {
            var mgr = BuildManager(out _);
            var a = new RecordingModule("a", SessionMask.Field);
            var b = new RecordingModule("b", SessionMask.Field);
            mgr.RegisterModule(a);
            mgr.RegisterModule(b);

            // 让两个模块进入可用集合并拍快照,这样 Revert 才会真正调 OnRevert
            mgr.TransitionTo(SessionState.Field);
            a.Calls.Clear();
            b.Calls.Clear();
            DrainEventQueue();

            mgr.Dispose();

            Assert.Contains("OnRevert", a.Calls);
            Assert.Contains("OnRevert", b.Calls);
            Assert.True(mgr.IsDisposed);
        }

        [Fact]
        public void Dispose_IsIdempotent()
        {
            var mgr = BuildManager(out _);
            var module = new RecordingModule("a", SessionMask.Field);
            mgr.RegisterModule(module);
            mgr.TransitionTo(SessionState.Field);

            mgr.Dispose();
            int countAfterFirst = CountCalls(module.Calls, "OnRevert");

            // 二次调用不应再次触发 Revert
            mgr.Dispose();
            int countAfterSecond = CountCalls(module.Calls, "OnRevert");

            Assert.Equal(countAfterFirst, countAfterSecond);
        }

        [Fact]
        public void Dispose_AfterDispose_TickIsNoop()
        {
            var mgr = BuildManager(out _);
            var module = new RecordingModule("a", SessionMask.All, tickInterval: 16);
            mgr.RegisterModule(module);
            mgr.Dispose();

            module.Calls.Clear();

            // Tick 不应再调任何模块钩子
            mgr.Tick(100);

            Assert.Empty(module.Calls);
        }

        [Fact]
        public void RegisterModule_AfterDispose_Throws()
        {
            var mgr = BuildManager(out _);
            mgr.Dispose();

            Assert.Throws<ObjectDisposedException>(
                () => mgr.RegisterModule(new RecordingModule("late", SessionMask.All)));
        }

        // ---- 辅助 ----------------------------------------------------------

        private static int CountCalls(List<string> calls, string prefix)
        {
            int n = 0;
            for (int i = 0; i < calls.Count; i++)
            {
                if (calls[i].StartsWith(prefix, StringComparison.Ordinal)) n++;
            }
            return n;
        }
    }
}
