using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

// 命名空间 GameBridge 与类型 GameBridge 同名,直接全限定写法会触发 CS0426。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 冷启动空状态安全属性测试。对应任务 6.12 / Property 11。
    ///
    /// 设计契约（design.md §13 Property 11 / requirements R1.5、R2.9）：
    /// 进程启动到 <c>SaveManager.Instance != null</c> 之间的"冷启动窗口"内，
    /// 所有模块的 <see cref="ICheatModule.Tick"/> 必须满足：
    /// <list type="number">
    /// <item><description>不抛异常 —— Tick 路径上的任何异常都不能向上冒泡到 JinguCheatComponent.Update；</description></item>
    /// <item><description>不触发模块业务逻辑 —— RecordingModule 上的 OnEnter/OnExit/OnTick/TakeSnapshot/OnRevert/Handle
    ///     全部为零，等价于"零反射 / 零写入"（Cheat_Module 在 Boot 状态下保持沉默）；</description></item>
    /// <item><description>不推送任何业务 IPC 帧 —— 事件 ring 在整个测试过程中保持为空。
    ///     design.md §13 Property 11 注脚里允许 session-changed 帧通过，但本测试始终保持 Boot 状态，
    ///     不会发生状态切换，所以这里把"零事件"作为更紧的不变量来断言。</description></item>
    /// </list>
    ///
    /// 实现要点：
    /// <list type="bullet">
    /// <item><description>使用 design.md §5 的 22-module 表注册 22 个 <see cref="RecordingModule"/>；
    ///     <c>config</c> 模块在 Boot 下也可用，但其 <c>TickIntervalMs = 0</c>，CheatManager 因此不会调
    ///     <c>OnTick</c>；其它 21 个模块 <c>TickIntervalMs = 16</c>，但 <c>AvailableIn</c> 不含 Boot
    ///     ⇒ 同样被 <c>CheatManager.Tick</c> 跳过。两条路径合起来覆盖了"为何冷启动什么都不发生"。</description></item>
    /// <item><description>所有 fake 单例（<see cref="FakeColdStartSaveManager"/> /
    ///     <see cref="FakeColdStartFightGamePlay"/> / <see cref="FakeColdStartSceneMgr"/>）保持 null 状态，
    ///     <see cref="SessionDetector.Detect"/> 在每次调用都返回 <see cref="SessionState.Boot"/>，
    ///     与 CheatManager 当前状态一致 ⇒ 不会触发 <see cref="CheatManager.TransitionTo"/>。</description></item>
    /// <item><description>FsCheck 生成 0..200 个步长（每步 0..1000ms），前缀和形成单调非递减的 nowMs 序列；
    ///     总规模 50 iter × 200 tick × 22 module ≈ 22 万次模块裁剪判断，秒级跑完。
    ///     不使用 1000 这个上限是为了让 PBT 在 CI 上保持快速反馈，0..200 已足够触发任何节流 / 边界 bug。</description></item>
    /// </list>
    ///
    /// 静态状态隔离：与 <see cref="TaggedLoggerStaticStateCollection"/> 串行执行，
    /// 避免与其它依赖 <see cref="TaggedLogger"/> 静态目录的测试互相干扰。
    /// 每次 FsCheck 迭代结束在 <see cref="ResetFakeSingletons"/> 中清掉 fake 单例字段。
    /// </summary>
    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class ColdStartPropertyTests : IDisposable
    {
        // ============================================================
        // 共享 ring 段 fixture：和 ModuleAvailabilityPropertyTests / CheatManagerTests 同款。
        // 每次 FsCheck 迭代构造 CheatManager 时复用同一段 ring，迭代结束 DrainEvents 即可。
        // ============================================================

        private const long EventRingOffset = 0;
        private const uint EventCapacity = 16 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private const long ReqRingOffset = 0;
        private const uint ReqCapacity = 8 * 1024;
        private const long RespRingOffset = CheatControlConstants.RingHeaderSize + ReqCapacity;
        private const uint RespCapacity = 8 * 1024;
        private const long IpcTotalSize =
            CheatControlConstants.RingHeaderSize + ReqCapacity +
            CheatControlConstants.RingHeaderSize + RespCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;

        private readonly MemoryMappedFile _ipcMmf;
        private readonly MemoryMappedViewAccessor _ipcAccessor;
        private readonly RingBufferReader _reqReader;
        private readonly RingBufferWriter _respWriter;

        private readonly string _tempConfigPath;

        public ColdStartPropertyTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _ipcMmf = MemoryMappedFile.CreateNew(null, IpcTotalSize);
            _ipcAccessor = _ipcMmf.CreateViewAccessor(0, IpcTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_ipcAccessor, ReqRingOffset, ReqCapacity);
            RingBufferLayout.WriteHeader(_ipcAccessor, RespRingOffset, RespCapacity);
            _reqReader = new RingBufferReader(_ipcAccessor, ReqRingOffset, ReqCapacity);
            _respWriter = new RingBufferWriter(_ipcAccessor, RespRingOffset, RespCapacity);

            _tempConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_ColdStart_" + Guid.NewGuid().ToString("N") + ".json");
        }

        public void Dispose()
        {
            ResetFakeSingletons();
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { _ipcAccessor?.Dispose(); } catch { /* ignore */ }
            try { _ipcMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tempConfigPath)) File.Delete(_tempConfigPath); } catch { /* ignore */ }
        }

        // ============================================================
        // **Validates: Requirements 1.5, 2.9**
        // Property 11 — 冷启动空状态安全
        //
        // 在 fake 单例全为 null 的"刚启动尚未读档"窗口内，对 CheatManager 重复调用 Tick
        // 不应导致任何模块业务钩子被触发，也不应有任何业务事件被推到 IPC 事件 ring。
        // ============================================================

        [Property(MaxTest = 50, Arbitrary = new[] { typeof(ColdStartScenarioArbitrary) })]
        public Property Tick_InColdStartBootState_NoModuleCallsAndNoEvents(ColdStartScenario scenario)
        {
            return new Func<bool>(() =>
            {
                if (scenario == null || scenario.StepDeltas == null) return false;
                ResetFakeSingletons();
                try
                {
                    using (var fixture = BuildFixture())
                    {
                        // 注册阶段 RecordingModule.OnRegisterCore 会写一条 "OnRegister"，
                        // 与"冷启动 Tick 不应触发任何业务钩子"的命题无关，先清掉。
                        fixture.ClearAllCalls();
                        fixture.DrainEvents();

                        // 1) Tick：所有调用必须不抛异常
                        long nowMs = 0;
                        foreach (var delta in scenario.StepDeltas)
                        {
                            // 单调非递减：模拟 JinguCheatComponent.Update 提供的单调时间戳
                            nowMs += Math.Max(0, delta);
                            try
                            {
                                fixture.Manager.Tick(nowMs);
                            }
                            catch
                            {
                                // 任意一次 Tick 抛出异常都直接判反例（R1.5：高可用主线程）
                                return false;
                            }
                        }

                        // 2) 状态保持 Boot：Detect 在 fakes 全 null 时返回 Boot，
                        //    与 CheatManager 当前 _state 一致 ⇒ 不会触发 TransitionTo
                        if (fixture.Manager.CurrentState != SessionState.Boot) return false;

                        // 3) 22 个模块零业务回调：OnEnter / OnExit / OnTick / TakeSnapshot /
                        //    OnRevert / Handle 全部为零（"零反射调用 / 零写入"的可观察等价表述）
                        for (int i = 0; i < fixture.Modules.Count; i++)
                        {
                            if (fixture.Modules[i].Calls.Count != 0) return false;
                        }

                        // 4) 事件 ring 应保持为空：本属性窗口内既无 session-changed（无状态切换）
                        //    也无业务事件（无模块写入）—— 所有 Push* 通道一律静默
                        if (fixture.EventReader.TryDequeue(out _)) return false;

                        return true;
                    }
                }
                finally
                {
                    ResetFakeSingletons();
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 11: 冷启动 Boot 状态下重复 Tick 不抛异常 / 不触发模块钩子 / 不推任何事件");
        }

        // ============================================================
        // 工厂：构造 22-module fixture
        //
        // 与 ModuleAvailabilityPropertyTests 区别：
        //   * 给非 config 模块的 TickIntervalMs 设成 16，刻意"假如它们可用就会被 Tick"；
        //     但因为 AvailableIn 不含 Boot，CheatManager.Tick 应当裁剪掉它们。
        //   * config 模块 TickIntervalMs = 0，刻意保持与 design.md 一致 —— 它在 Boot 下也可用，
        //     但因为 0 间隔就不应被 Tick。两条裁剪路径合起来才能完整断言"零业务回调"。
        // ============================================================

        private Fixture BuildFixture()
        {
            // 主线程派发器同步执行,避免 xUnit 没有主线程信标
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeColdStartSaveManager).FullName,
                recoverTypeName: typeof(FakeRecoverType).FullName,
                effectIdTypeName: typeof(FakeEffectId).FullName,
                saveEnumTypeName: typeof(FakeSaveEnum).FullName);

            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tempConfigPath);
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_reqReader, _respWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("ColdStartPropertyTests");
            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            // SessionDetector：用本文件内的 fake 类型，确保 ReflectionCache 不会因解析失败抛异常。
            // 所有 fake 单例字段保持 null ⇒ Detect 走完所有分支后返回 Boot。
            var detector = new SessionDetector(
                bridge,
                save,
                ui: null,
                fightTypeName: typeof(FakeColdStartFightGamePlay).FullName,
                fightActionRoleField: "m_actionRole",
                sceneMgrTypeName: typeof(FakeColdStartSceneMgr).FullName,
                sceneMgrCurSceneField: "m_curScene",
                sceneEnumTypeName: typeof(FakeColdStartSceneEnum).FullName,
                sceneEnumLoginMember: "Login");

            var manager = new CheatManager(ctx, detector);

            // 按 design.md §5 的 22 个模块逐个注册。复用 ModuleAvailabilityPropertyTests
            // 已经做过 sanity check 的 22-row 表，避免多处维护。
            var table = ModuleAvailabilityPropertyTests.ModuleTable;
            var modules = new List<RecordingModule>(table.Count);
            for (int i = 0; i < table.Count; i++)
            {
                var spec = table[i];
                // config 是唯一在 Boot 下也可用的模块 —— design.md 规定它没有 TickIntervalMs，
                // 用 0 表达；其它模块给一个非零间隔模拟"如果状态允许就会被 Tick"的真实场景。
                int tickInterval = string.Equals(spec.Id, "config", StringComparison.Ordinal) ? 0 : 16;
                var module = new RecordingModule(spec.Id, spec.AvailableIn, tickInterval);
                modules.Add(module);
                manager.RegisterModule(module);
            }

            return new Fixture(manager, modules, _eventReader);
        }

        private static void ResetFakeSingletons()
        {
            FakeColdStartSaveManager.Instance = null;
            FakeColdStartFightGamePlay.Instance = null;
            FakeColdStartSceneMgr.Instance = null;
        }

        // ============================================================
        // RecordingModule：把 CheatModuleBase 钩子全部记录下来的"白盒"模块。
        // 与 ModuleAvailabilityPropertyTests 内部那个等价，但因为后者是 private 嵌套类
        // 不能跨文件复用，这里独立定义一份。
        // ============================================================

        private sealed class RecordingModule : CheatModuleBase
        {
            private readonly string _id;
            private readonly SessionMask _avail;
            private readonly int _tickInterval;

            public RecordingModule(string id, SessionMask avail, int tickInterval)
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

            public override CheatResponse Handle(CheatRequest req)
            {
                Calls.Add("Handle:" + req.Op);
                return CheatResponse.Ok();
            }

            protected override void OnRegisterCore() => Calls.Add("OnRegister");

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

        private sealed class Fixture : IDisposable
        {
            public CheatManager Manager { get; }
            public IReadOnlyList<RecordingModule> Modules { get; }
            public RingBufferReader EventReader { get; }

            public Fixture(CheatManager manager, IReadOnlyList<RecordingModule> modules, RingBufferReader reader)
            {
                Manager = manager;
                Modules = modules;
                EventReader = reader;
            }

            public void ClearAllCalls()
            {
                for (int i = 0; i < Modules.Count; i++) Modules[i].Calls.Clear();
            }

            public void DrainEvents()
            {
                while (EventReader.TryDequeue(out _)) { /* discard */ }
            }

            public void Dispose()
            {
                try { Manager?.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    #region 输入模型 + Arbitrary

    /// <summary>
    /// 冷启动 Tick 序列输入：StepDeltas 是 0..200 长度的非负 int 数组，
    /// 调用方累加成单调非递减的 nowMs 时间戳序列。
    /// </summary>
    public sealed class ColdStartScenario
    {
        public int[] StepDeltas { get; set; }

        public override string ToString()
        {
            int n = StepDeltas?.Length ?? 0;
            return "ColdStartScenario(steps=" + n + ")";
        }
    }

    /// <summary>
    /// 0..200 步、每步 0..1000ms 的累加序列生成器。
    /// 200 步覆盖 200ms × 200 = 40 秒模拟时间，足以多次跨过 100ms 的 Detect 节流间隔，
    /// 触发 SessionDetector 在 fakes 全 null 时反复返回 Boot 的稳定路径。
    /// </summary>
    public static class ColdStartScenarioArbitrary
    {
        public static Arbitrary<ColdStartScenario> Scenarios()
        {
            var stepGen = Gen.Choose(0, 1000);
            var gen = from count in Gen.Choose(0, 200)
                      from steps in Gen.ArrayOf(count, stepGen)
                      select new ColdStartScenario { StepDeltas = steps };
            return Arb.From(gen);
        }
    }

    #endregion

    #region Fake 反射目标（供 SessionDetector 解析，全部静态字段保持 null）

    /// <summary>占位 SaveManager —— Instance 始终为 null 让 SessionDetector 走 Boot 兜底。</summary>
    public sealed class FakeColdStartSaveManager
    {
        public static FakeColdStartSaveManager Instance;
        public object m_saveData;
        public object m_globalData;
    }

    /// <summary>占位 Fight.GamePlay —— Instance 始终为 null。</summary>
    public sealed class FakeColdStartFightGamePlay
    {
        public static FakeColdStartFightGamePlay Instance;
        public object m_actionRole;
    }

    /// <summary>占位 SceneMgr —— Instance 始终为 null。</summary>
    public sealed class FakeColdStartSceneMgr
    {
        public static FakeColdStartSceneMgr Instance;
        public FakeColdStartSceneEnum m_curScene = FakeColdStartSceneEnum.None;
    }

    /// <summary>占位 SceneEnum，需要 Login 成员能被 EnumValue 解析。</summary>
    public enum FakeColdStartSceneEnum { None, Login, Field, Combat }

    #endregion
}
