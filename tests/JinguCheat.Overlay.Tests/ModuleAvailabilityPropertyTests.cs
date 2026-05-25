using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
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
    /// 模块可用性裁剪属性测试。对应任务 6.9 / Property 2。
    ///
    /// 设计契约（design.md §5 22-module 表 + R1.1–R1.5 + R1.7）：
    /// 对 22 个 Cheat_Module × 5 种 <see cref="SessionState"/> 做笛卡尔积,
    /// CheatManager 必须满足:
    /// <list type="number">
    /// <item><description><b>可用性映射唯一性</b>:某个模块在状态 <c>s</c> 下"可用"当且仅当
    ///     <c>module.AvailableIn.Contains(s)</c>。这一映射不依赖任何外部信号(SaveData、Fight 等),
    ///     仅由模块声明决定。</description></item>
    /// <item><description><b>状态切换触发的 Enter/Exit 集合差</b>:
    ///     <c>TransitionTo(s_old) → TransitionTo(s_new)</c> 之后,
    ///     <list type="bullet">
    ///       <item><c>Avail(s_old) ∧ ¬Avail(s_new)</c> 的模块收到一次 <c>OnSessionExit(s_old)</c>;</item>
    ///       <item><c>¬Avail(s_old) ∧ Avail(s_new)</c> 的模块收到一次 <c>OnSessionEnter(s_new)</c>;</item>
    ///       <item>双侧均可用 / 双侧均不可用的模块不收到任何 Enter/Exit(R1.3 只读保留语义)。</item>
    ///     </list></description></item>
    /// <item><description><b>session-changed 事件 100ms 内推送</b>:
    ///     <see cref="CheatManager.TransitionTo"/> 同步调用 <see cref="CheatEventStream.PushSessionChanged"/>,
    ///     事件帧落入 ring 后通过 <see cref="RingBufferReader.TryDequeue"/> 立刻可读,
    ///     单次切换 stopwatch 远小于 100ms。</description></item>
    /// </list>
    ///
    /// 本测试不直接断言 IPC 是否在 100ms 内"到达 UI 进程",而是断言"主控同步把帧写入事件 ring"
    /// —— UI 端 ring 读取由 jingu-cheat-overlay 层负责,在另一组测试中覆盖。
    /// 同步写入 + ring 单生产者契约 ⇒ 任何后续读端按约定 ≤ 100ms 轮询都能拿到事件。
    ///
    /// 静态状态隔离:测试通过 <see cref="TaggedLoggerStaticStateCollection"/> 与其它依赖
    /// <see cref="TaggedLogger"/> 静态目录的测试串行执行。
    /// </summary>
    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class ModuleAvailabilityPropertyTests : IDisposable
    {
        // ============================================================
        // design.md §5 的 22-module 表逐字搬运。
        // 用 (Id, AvailableIn, ReadOnlyIn) 三元组表示;TickIntervalMs 与本属性无关故省略。
        // SessionMask.All = Menu | Field | Combat | Minigame, 所以"All ∪ Menu"等价于 All;
        // 这里仍逐项写出以便和 design.md §5 表对照阅读。
        // ============================================================

        public static readonly IReadOnlyList<ModuleSpec> ModuleTable = new[]
        {
            new ModuleSpec("save-manager",       SessionMask.All  | SessionMask.Menu,                                  SessionMask.None),
            new ModuleSpec("config",             SessionMask.All  | SessionMask.Menu | SessionMask.Boot,               SessionMask.None),
            new ModuleSpec("gm-console",         SessionMask.All  | SessionMask.Menu,                                  SessionMask.None),
            new ModuleSpec("reflection-console", SessionMask.All  | SessionMask.Menu,                                  SessionMask.None),
            new ModuleSpec("player",             SessionMask.Field | SessionMask.Combat | SessionMask.Minigame,        SessionMask.Combat),
            new ModuleSpec("team",               SessionMask.Field | SessionMask.Minigame,                             SessionMask.Combat),
            new ModuleSpec("inventory",          SessionMask.Field | SessionMask.Minigame,                             SessionMask.Combat),
            new ModuleSpec("equipment",          SessionMask.Field | SessionMask.Minigame,                             SessionMask.Combat),
            new ModuleSpec("wuxue",              SessionMask.Field | SessionMask.Minigame,                             SessionMask.Combat),
            new ModuleSpec("recipe",             SessionMask.Field | SessionMask.Minigame,                             SessionMask.None),
            new ModuleSpec("hunting",            SessionMask.Field | SessionMask.Minigame,                             SessionMask.None),
            new ModuleSpec("npc",                SessionMask.Field,                                                    SessionMask.Combat),
            new ModuleSpec("faction",            SessionMask.Field,                                                    SessionMask.Combat),
            new ModuleSpec("task",               SessionMask.Field,                                                    SessionMask.Combat),
            new ModuleSpec("shop",               SessionMask.Field,                                                    SessionMask.Combat),
            new ModuleSpec("economy",            SessionMask.Field,                                                    SessionMask.Combat),
            new ModuleSpec("time",               SessionMask.Field,                                                    SessionMask.Combat),
            new ModuleSpec("map",                SessionMask.Field,                                                    SessionMask.Combat),
            new ModuleSpec("combat",             SessionMask.Combat,                                                   SessionMask.None),
            new ModuleSpec("combat-buff",        SessionMask.Combat,                                                   SessionMask.None),
            new ModuleSpec("minigame",           SessionMask.Minigame,                                                 SessionMask.None),
            new ModuleSpec("achievement",        SessionMask.Field | SessionMask.Menu,                                 SessionMask.None),
        };

        /// <summary>本属性依赖的"22 个模块"事实在表层做一次 sanity check。</summary>
        [Fact]
        public void ModuleTable_Has22Entries_MatchingDesignSection5()
        {
            Assert.Equal(22, ModuleTable.Count);
            // Id 全局唯一(避免 design.md §5 表里出现重复行)
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var spec in ModuleTable)
            {
                Assert.True(ids.Add(spec.Id), "重复的模块 Id: " + spec.Id);
                Assert.False(string.IsNullOrEmpty(spec.Id), "模块 Id 不能为空");
            }
        }

        // ============================================================
        // 共享 ring 段 fixture:每个测试方法实例独立持有,FsCheck MaxTest 次迭代复用。
        // 每次迭代结束 DrainEventQueue 把残留事件吃掉,避免下一轮串扰。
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

        public ModuleAvailabilityPropertyTests()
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
                "JinguCheatTest_ModuleAvail_" + Guid.NewGuid().ToString("N") + ".json");
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { _ipcAccessor?.Dispose(); } catch { /* ignore */ }
            try { _ipcMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tempConfigPath)) File.Delete(_tempConfigPath); } catch { /* ignore */ }
        }

        // ============================================================
        // **Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5**
        // Property 2.A — IsModuleEnabled 与 AvailableIn 一致(笛卡尔积)
        //
        // 对 22 个模块 × 5 种状态做笛卡尔积:
        // CheatManager 初始状态为 Boot,TransitionTo(target) 之后:
        //   * 若模块 oldAvail = AvailableIn.Contains(Boot), newAvail = AvailableIn.Contains(target),
        //     则 OnSessionEnter(target) 被调用一次当且仅当 !oldAvail ∧ newAvail。
        //   * 同理 OnSessionExit(Boot) 被调用一次当且仅当 oldAvail ∧ !newAvail。
        //
        // 直观解释:
        //   * 大多数模块 AvailableIn.Contains(Boot)=false,因此 Boot→target 时 Enter 当且仅当
        //     模块在 target 下可用 —— 这就是 "IsModuleEnabled(s) ⇔ AvailableIn ∋ s" 的契约;
        //   * config 是唯一在 Boot 下也可用的模块(AvailableIn = All|Menu|Boot),因此从 Boot 切到任何
        //     状态时都"双侧可用" → 不触发 Enter/Exit,保持已就位状态;
        //   * target == Boot 时 TransitionTo 退化为 no-op(同状态),22 个模块均不触发任何钩子。
        //
        // 共 22 × 5 = 110 条不变量/迭代。
        // ============================================================

        [Property(MaxTest = 50, Arbitrary = new[] { typeof(SessionStateArbitrary) })]
        public Property TransitionTo_FromBoot_FiresEnterExitBySetDifference(SessionState target)
        {
            return new Func<bool>(() =>
            {
                using (var fixture = BuildFixture())
                {
                    fixture.DrainEvents();

                    fixture.Manager.TransitionTo(target);

                    for (int i = 0; i < ModuleTable.Count; i++)
                    {
                        var spec = ModuleTable[i];
                        var module = fixture.Modules[i];
                        bool oldAvail = spec.AvailableIn.Contains(SessionState.Boot);
                        bool newAvail = spec.AvailableIn.Contains(target);

                        // target == Boot:与初始状态相同,TransitionTo 退化为 no-op,任何模块都无钩子触发
                        bool isNoop = (target == SessionState.Boot);
                        bool shouldEnter = !isNoop && !oldAvail && newAvail;
                        bool shouldExit = !isNoop && oldAvail && !newAvail;

                        int enterCount = module.Calls.Count(c => c == "OnEnter:" + target);
                        int exitCount = module.Calls.Count(c => c == "OnExit:" + SessionState.Boot);

                        if (shouldEnter ? enterCount != 1 : enterCount != 0) return false;
                        if (shouldExit ? exitCount != 1 : exitCount != 0) return false;

                        // 双侧均可用 / 双侧均不可用 / 同状态切换:不应出现任何 Enter/Exit 调用
                        if (!shouldEnter && !shouldExit)
                        {
                            bool anyTransitionCall = module.Calls.Any(c =>
                                c.StartsWith("OnEnter:", StringComparison.Ordinal) ||
                                c.StartsWith("OnExit:", StringComparison.Ordinal));
                            if (anyTransitionCall) return false;
                        }
                    }
                    return true;
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 2.A: 22 模块 × 5 状态笛卡尔积下 Enter/Exit 严格按 AvailableIn 集合差触发");
        }

        // ============================================================
        // **Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5, 1.7**
        // Property 2.B — 状态切换触发的 Enter/Exit 集合差
        //
        // CheatManager.TransitionTo(s_old) → TransitionTo(s_new) 之后:
        //   * Avail(s_old) ∧ ¬Avail(s_new) → 收到一次 OnSessionExit(s_old)
        //   * ¬Avail(s_old) ∧ Avail(s_new) → 收到一次 OnSessionEnter(s_new)
        //   * 其余两种(双侧都可用 / 双侧都不可用)无 Enter/Exit
        //
        // 之所以单独覆盖"非 Boot → 非 Boot"的切换:实战中切到 Combat 时,
        // Field 类模块要做精确的"卸场"动作(R1.3 只读保留),Property 2.A 不能单独验证这一点。
        // ============================================================

        [Property(MaxTest = 50, Arbitrary = new[] { typeof(SessionStatePairArbitrary) })]
        public Property TransitionTo_PairwiseTransition_FiresEnterExitBySetDifference(SessionStatePair pair)
        {
            return new Func<bool>(() =>
            {
                using (var fixture = BuildFixture())
                {
                    // 先切到 s_old(从 Boot 出发)。这是"setup 阶段",随后清空记录与事件 ring。
                    fixture.Manager.TransitionTo(pair.From);
                    fixture.ClearAllCalls();
                    fixture.DrainEvents();

                    // 真正的属性观测点:s_old → s_new
                    fixture.Manager.TransitionTo(pair.To);

                    for (int i = 0; i < ModuleTable.Count; i++)
                    {
                        var spec = ModuleTable[i];
                        var module = fixture.Modules[i];
                        bool oldAvail = spec.AvailableIn.Contains(pair.From);
                        bool newAvail = spec.AvailableIn.Contains(pair.To);

                        bool shouldExit = oldAvail && !newAvail;
                        bool shouldEnter = !oldAvail && newAvail;

                        int exitCount = module.Calls.Count(c => c == "OnExit:" + pair.From);
                        int enterCount = module.Calls.Count(c => c == "OnEnter:" + pair.To);

                        if (shouldExit ? exitCount != 1 : exitCount != 0) return false;
                        if (shouldEnter ? enterCount != 1 : enterCount != 0) return false;

                        // 同状态切换或双侧均可用/不可用的模块:本轮 Calls 中不应出现任何
                        // 与 pair.From/pair.To 相关的 OnEnter/OnExit
                        if (!shouldExit && !shouldEnter)
                        {
                            bool anyTransitionCall = module.Calls.Any(c =>
                                c.StartsWith("OnEnter:", StringComparison.Ordinal) ||
                                c.StartsWith("OnExit:", StringComparison.Ordinal));
                            if (anyTransitionCall) return false;
                        }
                    }
                    return true;
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 2.B: TransitionTo(s_old)→TransitionTo(s_new) 按 AvailableIn 差集触发 Enter/Exit");
        }

        // ============================================================
        // **Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5**
        // Property 2.C — session-changed 事件同步推送(100ms IPC 上限)
        //
        // R1.1–R1.4 要求"在 100ms 内通过 IPC 通知 Web_UI"。
        // CheatManager.TransitionTo 同步调用 CheatEventStream.PushSessionChanged
        // (见 CheatManager.cs §TransitionTo 第 4 步),且 ring 写入是同步的,
        // 因此事件帧在 TransitionTo 返回后立即可读。
        // 实测耗时远小于 100ms(典型 < 1ms),这里用 stopwatch 验证上限。
        //
        // 同状态切换是 no-op,不推事件 —— 这种 case 由 SessionStateChangePairArbitrary 排除,
        // 仅生成 from != to 的对。
        // ============================================================

        [Property(MaxTest = 50, Arbitrary = new[] { typeof(SessionStateChangePairArbitrary) })]
        public Property TransitionTo_PushesSessionChangedSynchronously_WithinIpcBudget(SessionStatePair pair)
        {
            return new Func<bool>(() =>
            {
                using (var fixture = BuildFixture())
                {
                    fixture.Manager.TransitionTo(pair.From);
                    fixture.ClearAllCalls();
                    fixture.DrainEvents();

                    var sw = Stopwatch.StartNew();
                    fixture.Manager.TransitionTo(pair.To);
                    sw.Stop();

                    // 1) 同步性:事件帧已落 ring,首次 TryDequeue 必返回 true
                    if (!fixture.EventReader.TryDequeue(out var frame)) return false;

                    // 2) 帧内容:topic = session-changed,from / to 字段正确
                    string json = DecodeFrameBody(frame);
                    if (!json.Contains("\"topic\":\"" + CheatEventStream.TopicSessionChanged + "\"")) return false;
                    if (!json.Contains("\"from\":\"" + pair.From + "\"")) return false;
                    if (!json.Contains("\"to\":\"" + pair.To + "\"")) return false;

                    // 3) 后续不应再有第二帧 session-changed(本轮单次切换 ⇒ 单帧)
                    if (fixture.EventReader.TryDequeue(out _)) return false;

                    // 4) 时间预算:R1.1–R1.4 要求 100ms 内完成。
                    //    PushSessionChanged 是同步内存写,典型 < 1ms;留 100ms 余量足以覆盖
                    //    GC 抖动 / xUnit 调度延迟,即使 CI 慢机也不会假阳。
                    if (sw.ElapsedMilliseconds >= 100) return false;

                    return true;
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 2.C: TransitionTo 同步推送 session-changed 帧, 耗时 < 100ms");
        }

        // ============================================================
        // 辅助:fixture 构造 + RecordingModule 模型
        // ============================================================

        private Fixture BuildFixture()
        {
            // 主线程派发器同步执行,避免 xUnit 没有主线程信标
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeAvailSaveManager).FullName,
                recoverTypeName: typeof(FakeRecoverType).FullName,
                effectIdTypeName: typeof(FakeEffectId).FullName,
                saveEnumTypeName: typeof(FakeSaveEnum).FullName);

            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tempConfigPath);
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_reqReader, _respWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("ModuleAvailabilityPropertyTests");
            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            // SessionDetector 必须传非 null,但本测试不通过 Detect 路径,直接 TransitionTo。
            // 类型名指向本文件内的 fake,确保 ReflectionCache 不会因解析失败抛异常。
            var detector = new SessionDetector(
                bridge,
                save,
                ui: null,
                fightTypeName: typeof(FakeAvailFightGamePlay).FullName,
                fightActionRoleField: "m_actionRole",
                sceneMgrTypeName: typeof(FakeAvailSceneMgr).FullName,
                sceneMgrCurSceneField: "m_curScene",
                sceneEnumTypeName: typeof(FakeAvailSceneEnum).FullName,
                sceneEnumLoginMember: "Login");

            var manager = new CheatManager(ctx, detector);

            // 按 design.md §5 的顺序注册 22 个 RecordingModule
            var modules = new List<RecordingModule>(ModuleTable.Count);
            for (int i = 0; i < ModuleTable.Count; i++)
            {
                var spec = ModuleTable[i];
                var module = new RecordingModule(spec.Id, spec.AvailableIn, spec.ReadOnlyIn);
                modules.Add(module);
                manager.RegisterModule(module);
            }

            return new Fixture(manager, modules, _eventReader);
        }

        private static string DecodeFrameBody(byte[] frame)
        {
            uint length = BitConverter.ToUInt32(frame, 0);
            int bodyLen = (int)(length - CheatControlConstants.FrameHeaderSize);
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }

        // ============================================================
        // RecordingModule:把 CheatModuleBase 钩子全部记录下来的"白盒"模块。
        // 与 CheatManagerTests.RecordingModule 等价,但因为后者是 nested 类不能跨文件 new,
        // 这里独立复制一份 —— 保留语义但去掉无关的 IPC Handle 计数。
        // ============================================================

        private sealed class RecordingModule : CheatModuleBase
        {
            private readonly string _id;
            private readonly SessionMask _avail;
            private readonly SessionMask _readonly;

            public RecordingModule(string id, SessionMask avail, SessionMask readOnly)
            {
                _id = id;
                _avail = avail;
                _readonly = readOnly;
            }

            public override string Id => _id;
            public override string DisplayName => _id;
            public override SessionMask AvailableIn => _avail;
            public override SessionMask ReadOnlyIn => _readonly;
            public override int TickIntervalMs => 0;

            public List<string> Calls { get; } = new List<string>();

            public override CheatResponse Handle(CheatRequest req)
            {
                Calls.Add("Handle:" + req.Op);
                return CheatResponse.Ok();
            }

            protected override void TakeSnapshot()
            {
                Calls.Add("TakeSnapshot");
                Originals[_id + ".tag"] = 1;
            }

            protected override void OnEnter(SessionState state) => Calls.Add("OnEnter:" + state);
            protected override void OnExit(SessionState state) => Calls.Add("OnExit:" + state);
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

    /// <summary>22-module 表的单行。</summary>
    public sealed class ModuleSpec
    {
        public string Id { get; }
        public SessionMask AvailableIn { get; }
        public SessionMask ReadOnlyIn { get; }

        public ModuleSpec(string id, SessionMask availableIn, SessionMask readOnlyIn)
        {
            Id = id;
            AvailableIn = availableIn;
            ReadOnlyIn = readOnlyIn;
        }
    }

    /// <summary>(s_old, s_new) 状态对。</summary>
    public sealed class SessionStatePair
    {
        public SessionState From { get; set; }
        public SessionState To { get; set; }
        public override string ToString() => $"({From} → {To})";
    }

    /// <summary>5 种 SessionState 均匀采样。</summary>
    public static class SessionStateArbitrary
    {
        public static Arbitrary<SessionState> States()
        {
            return Arb.From(Gen.Elements(
                SessionState.Boot,
                SessionState.Menu,
                SessionState.Field,
                SessionState.Combat,
                SessionState.Minigame));
        }
    }

    /// <summary>所有 5×5 = 25 种状态对(含 from == to)。</summary>
    public static class SessionStatePairArbitrary
    {
        public static Arbitrary<SessionStatePair> Pairs()
        {
            var stateGen = Gen.Elements(
                SessionState.Boot,
                SessionState.Menu,
                SessionState.Field,
                SessionState.Combat,
                SessionState.Minigame);
            var gen = from f in stateGen
                      from t in stateGen
                      select new SessionStatePair { From = f, To = t };
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// from != to 的状态对:用于事件推送测试。
    /// 同状态切换是 no-op,不推 session-changed,不在本属性的覆盖目标内。
    /// </summary>
    public static class SessionStateChangePairArbitrary
    {
        public static Arbitrary<SessionStatePair> Pairs()
        {
            var stateGen = Gen.Elements(
                SessionState.Boot,
                SessionState.Menu,
                SessionState.Field,
                SessionState.Combat,
                SessionState.Minigame);
            var gen = from f in stateGen
                      from t in stateGen.Where(s => s != f)
                      select new SessionStatePair { From = f, To = t };
            return Arb.From(gen);
        }
    }

    #endregion

    #region Fake 反射目标(供 SessionDetector 解析,不在 TransitionTo 路径上调用)

    /// <summary>SessionDetector 反射要求一个 SaveManager 类型存在;本测试不依赖其字段值。</summary>
    public sealed class FakeAvailSaveManager
    {
        public static FakeAvailSaveManager Instance;
        public object m_saveData;
        public object m_globalData;
    }

    /// <summary>占位 Fight.GamePlay。</summary>
    public sealed class FakeAvailFightGamePlay
    {
        public static FakeAvailFightGamePlay Instance;
        public object m_actionRole;
    }

    /// <summary>占位 SceneMgr。</summary>
    public sealed class FakeAvailSceneMgr
    {
        public static FakeAvailSceneMgr Instance;
        public FakeAvailSceneEnum m_curScene = FakeAvailSceneEnum.None;
    }

    /// <summary>占位 SceneEnum,需要 Login 成员能被 EnumValue 解析。</summary>
    public enum FakeAvailSceneEnum { None, Login, Field, Combat }

    #endregion
}
