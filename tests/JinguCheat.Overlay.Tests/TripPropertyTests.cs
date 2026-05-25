using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

// 与 RevertPropertyTests 同款别名：命名空间 GameBridge 与类型 GameBridge 同名，
// 用别名规避 CS0426。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 熔断不可恢复属性测试。对应任务 6.11 / Property 9。
    ///
    /// 设计契约（design.md §3 CheatModuleBase + Requirements 1.7, 24.4）：
    /// 对任意模块 M，若 <c>OnTick</c> 连续抛出异常 ≥ <see cref="CheatModuleBase.FailureThreshold"/>（=3）次，
    /// 则模块进入熔断态（<c>IsTrippedOpen = true</c>），且在进程剩余生命周期内：
    /// <list type="bullet">
    /// <item><description><see cref="ICheatModule.Tick"/> 立即返回，不再调子类 <c>OnTick</c>。</description></item>
    /// <item><description><see cref="ICheatModule.OnSessionEnter"/> 立即返回，不再调子类 <c>OnEnter</c> 或 <c>TakeSnapshot</c>。</description></item>
    /// <item><description><see cref="ICheatModule.OnSessionExit"/> 立即返回，不再调子类 <c>OnExit</c>。</description></item>
    /// </list>
    ///
    /// <para>
    /// 关于任务描述里的 "<c>Handle</c> 全部短路"：当前实现刻意 <b>不</b> 在 Handle 路径上熔断短路，
    /// 这是 design.md §3 的显式决定（IPC router 持有路由权，Handle 行为由模块自身决定），
    /// 也由 <c>CheatModuleBaseTests.AfterTripped_HandleStillRoutesToSubclass</c> 锁定。
    /// 因此本属性按"现状语义"验证：Tick / OnSessionEnter / OnSessionExit 短路，
    /// Handle 仍会路由到子类（子类自行决定要不要在熔断后返回错误）。
    /// 这条偏离任务描述的处理与 6.10 / Revert 属性测试沿用的 "fake module + 现状契约" 风格一致。
    /// </para>
    ///
    /// 两条子性质：
    /// <list type="bullet">
    /// <item><description>9.A：在第 3 次连续 OnTick 异常之后，模块立刻进入 <c>IsTrippedOpen = true</c>。</description></item>
    /// <item><description>9.B：熔断之后任意长度的后续 (Tick, OnSessionEnter, OnSessionExit, Handle) 序列
    /// 都不会再调用 <c>OnTick</c> / <c>OnEnter</c> / <c>OnExit</c> / <c>TakeSnapshot</c>，
    /// <c>IsTrippedOpen</c> 保持 true。</description></item>
    /// </list>
    /// </summary>
    public sealed class TripPropertyTests : IDisposable
    {
        // ============================================================
        // Fixture：进程内匿名 MMF 段 + 一段事件 ring。
        // 熔断本身会写一帧 toast 到事件流，4KB 足够；后续 post-trip 操作不会再写入。
        // ============================================================

        private const long RingOffset = 0;
        private const uint Capacity = 4096;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly RingBufferReader _reader;
        private readonly RingBufferWriter _writer;
        private readonly string _tmpConfigPath;

        public TripPropertyTests()
        {
            _mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            _acc = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_acc, RingOffset, Capacity);
            _reader = new RingBufferReader(_acc, RingOffset, Capacity);
            _writer = new RingBufferWriter(_acc, RingOffset, Capacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_Trip_" + Guid.NewGuid().ToString("N") + ".json");
        }

        public void Dispose()
        {
            try { _acc?.Dispose(); } catch { /* ignore */ }
            try { _mmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
        }

        /// <summary>
        /// 构造一个新鲜的 <see cref="CheatContext"/>。每条样本独立一份，避免事件 ring
        /// 在 100 条样本之间残留旧帧（PushToast 在熔断时会写入）。
        /// </summary>
        private CheatContext CreateContext()
        {
            var bridge = new GameBridgeImpl();
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_reader, _writer);
            var events = new CheatEventStream(_writer);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("TripPropertyTests");
            return new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);
        }

        // ============================================================
        // **Validates: Requirements 1.7, 24.4**
        // Property 9.A — 第 3 次连续 OnTick 异常立刻触发熔断
        //
        // 取任意 K ∈ [3, 10]：
        //   * 模块拍完快照后，连续 K 次抛异常 Tick；
        //   * 第 3 次 Tick 之后 IsTrippedOpen 必须为 true；
        //   * OnTick 实际只被调用 3 次（第 4..K 次走熔断短路）；
        //   * OnRevert 应当被熔断路径同步触发一次。
        //
        // 这条性质把"熔断阈值 = 3"的常量与"立即生效"的语义钉死，
        // 保证后续 9.B 的"熔断后短路"前置条件成立。
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(TripScenarioArbitrary) })]
        public Property Trip_AfterThreeConsecutiveTickExceptions_IsImmediatelyTripped(TripScenario scenario)
        {
            return new Func<bool>(() =>
            {
                if (scenario == null) return false;
                if (scenario.ThrowCount < CheatModuleBase.FailureThreshold) return false;

                var ctx = CreateContext();
                var module = new TripFakeModule { ThrowOnTick = true };
                module.OnRegister(ctx);
                module.OnSessionEnter(SessionState.Field);

                // 3 次以下不应熔断
                for (int i = 0; i < CheatModuleBase.FailureThreshold - 1; i++)
                {
                    module.Tick(i);
                    if (module.IsTrippedOpen) return false;
                }

                // 第 3 次抛异常立刻熔断
                module.Tick(CheatModuleBase.FailureThreshold - 1);
                if (!module.IsTrippedOpen) return false;

                // 多余的 Tick 不再调 OnTick
                int onTickCallsBefore = module.OnTickCalls;
                for (int i = CheatModuleBase.FailureThreshold; i < scenario.ThrowCount; i++)
                {
                    module.Tick(i);
                }
                if (module.OnTickCalls != onTickCallsBefore) return false;

                // 熔断路径必然走过一次 OnRevert
                if (!module.OnRevertCalled) return false;

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 9.A: 第 3 次连续 OnTick 异常后模块立刻进入 IsTrippedOpen=true 且后续 Tick 不再调 OnTick");
        }

        // ============================================================
        // **Validates: Requirements 1.7, 24.4**
        // Property 9.B — 熔断后任意 post-trip 操作序列均被短路
        //
        // 取 (K ≥ 3, post-trip ops) 任意组合：
        //   * 先用 K 次抛异常 Tick 把模块打到熔断；
        //   * 记录此刻 OnTick / OnEnter / OnExit / TakeSnapshot 的累计调用次数；
        //   * 顺序执行 post-trip ops（Tick / OnSessionEnter / OnSessionExit / Handle）；
        //   * 期望：四个钩子的累计调用次数都不再增加，且 IsTrippedOpen 永远为 true。
        //
        // 注：Handle 不在短路名单上（见类注释）；本属性不对 Handle 的可达性做断言，
        // 仅借 Handle 操作覆盖"post-trip 期间外部仍能拨打 IPC 入口而模块状态不漂移"。
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(TripScenarioArbitrary) })]
        public Property Trip_PostTripOperations_AreShortCircuited(TripScenario scenario)
        {
            return new Func<bool>(() =>
            {
                if (scenario == null || scenario.PostTripOps == null) return false;

                var ctx = CreateContext();
                var module = new TripFakeModule { ThrowOnTick = true };
                module.OnRegister(ctx);
                module.OnSessionEnter(SessionState.Field);

                // 阶段 1：把模块打进熔断态。
                for (int i = 0; i < scenario.ThrowCount; i++)
                {
                    module.Tick(i);
                }
                if (!module.IsTrippedOpen) return false;

                // 阶段 2：冻结四个钩子的累计调用次数。
                int onTickBaseline = module.OnTickCalls;
                int onEnterBaseline = module.OnEnterCalls;
                int onExitBaseline = module.OnExitCalls;
                int takeSnapshotBaseline = module.TakeSnapshotCalls;

                // 阶段 3：执行 post-trip 操作序列。任何一条都不应突破短路。
                long fakeNowMs = scenario.ThrowCount;
                foreach (var op in scenario.PostTripOps)
                {
                    if (op == null) continue;
                    switch (op.Kind)
                    {
                        case PostTripOpKind.Tick:
                            module.Tick(fakeNowMs++);
                            break;
                        case PostTripOpKind.SessionEnter:
                            module.OnSessionEnter(op.SessionStateValue);
                            break;
                        case PostTripOpKind.SessionExit:
                            module.OnSessionExit(op.SessionStateValue);
                            break;
                        case PostTripOpKind.Handle:
                            // Handle 在熔断后仍会路由到子类（design.md §3 显式决定）。
                            // 本属性允许 Handle 被调用，但要求模块状态不漂移：
                            // IsTrippedOpen 仍为 true，且四个生命周期钩子计数不变。
                            module.Handle(new CheatRequest(
                                module.Id, op.HandleOp ?? "noop",
                                new Dictionary<string, object>(),
                                op.HandleCorrelationId));
                            break;
                    }

                    if (!module.IsTrippedOpen) return false;
                    if (module.OnTickCalls != onTickBaseline) return false;
                    if (module.OnEnterCalls != onEnterBaseline) return false;
                    if (module.OnExitCalls != onExitBaseline) return false;
                    if (module.TakeSnapshotCalls != takeSnapshotBaseline) return false;
                }

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 9.B: 熔断后任意 (Tick, OnSessionEnter, OnSessionExit, Handle) 序列都不会再调子类钩子且 IsTrippedOpen 恒为 true");
        }

        // ============================================================
        // 测试用模块。
        //
        // 设计要点：
        //   * 用计数器（而非调用列表）记录四个生命周期钩子的调用次数 —— 9.B 子性质只关心
        //     "熔断后增量是否为 0"，计数比比较列表更省事且语义等价。
        //   * <c>ThrowOnTick</c> 在熔断 9.A 中始终为 true；9.B 在熔断后保持原值，
        //     用以验证"基类不再调 OnTick 因而异常永远不再发生"。
        //   * Handle 永远返回 Ok，不抛异常。基类没有覆盖 Handle 的熔断短路逻辑，
        //     这与 <c>CheatModuleBaseTests.AfterTripped_HandleStillRoutesToSubclass</c> 一致。
        // ============================================================

        public sealed class TripFakeModule : CheatModuleBase
        {
            public override string Id => "trip-fake";
            public override string DisplayName => "trip-fake-module";
            public override SessionMask AvailableIn => SessionMask.All;
            public override CheatResponse Handle(CheatRequest req) => CheatResponse.Ok();

            public bool ThrowOnTick { get; set; }

            public int OnTickCalls { get; private set; }
            public int OnEnterCalls { get; private set; }
            public int OnExitCalls { get; private set; }
            public int TakeSnapshotCalls { get; private set; }
            public bool OnRevertCalled { get; private set; }

            protected override void TakeSnapshot()
            {
                TakeSnapshotCalls++;
                Originals["sentinel"] = 0;
            }

            protected override void OnEnter(SessionState state)
            {
                OnEnterCalls++;
            }

            protected override void OnExit(SessionState state)
            {
                OnExitCalls++;
            }

            protected override void OnTick(long nowMs)
            {
                OnTickCalls++;
                if (ThrowOnTick) throw new InvalidOperationException("boom-tick");
            }

            protected override void OnRevert()
            {
                OnRevertCalled = true;
            }
        }

        // ============================================================
        // FsCheck 输入聚合
        // ============================================================

        public enum PostTripOpKind
        {
            Tick = 0,
            SessionEnter = 1,
            SessionExit = 2,
            Handle = 3,
        }

        public sealed class PostTripOp
        {
            public PostTripOpKind Kind;
            public SessionState SessionStateValue;
            public string HandleOp;
            public uint HandleCorrelationId;
        }

        public sealed class TripScenario
        {
            /// <summary>抛异常 Tick 次数；契约要求 ≥ <see cref="CheatModuleBase.FailureThreshold"/>。</summary>
            public int ThrowCount { get; set; }

            /// <summary>熔断后执行的 0..32 条操作序列。</summary>
            public PostTripOp[] PostTripOps { get; set; }
        }
    }

    #region FsCheck Arbitrary

    /// <summary>
    /// (ThrowCount, PostTripOps) 生成器。
    ///
    /// 关键约束：
    /// <list type="bullet">
    /// <item><description><c>ThrowCount ∈ [FailureThreshold, FailureThreshold + 7]</c>：
    /// 既覆盖"刚好 3 次"的边界，也覆盖"熔断后多继续抛几次"的鲁棒性。
    /// 上限收紧避免单条样本耗时过长。</description></item>
    /// <item><description><c>PostTripOps</c> 长度 0..32：包含"空序列"平凡情形与若干常规情形。</description></item>
    /// <item><description><c>SessionStateValue</c> 在 <see cref="SessionState"/> 全部 5 个枚举值上均匀采样，
    /// 让 OnSessionEnter / OnSessionExit 覆盖各种状态组合。</description></item>
    /// <item><description><c>HandleOp</c> 用一个小池子（<c>"noop" / "ping" / "test"</c>），
    /// 避免随机字符串导致 CheatRequest 构造时出现奇怪的 Args 解析路径。</description></item>
    /// </list>
    /// </summary>
    public static class TripScenarioArbitrary
    {
        private static readonly SessionState[] AllStates =
        {
            SessionState.Boot,
            SessionState.Menu,
            SessionState.Field,
            SessionState.Combat,
            SessionState.Minigame,
        };

        private static readonly string[] HandleOps = { "noop", "ping", "test" };

        public static Arbitrary<TripPropertyTests.TripScenario> Scenarios()
        {
            int min = CheatModuleBase.FailureThreshold;
            int max = min + 7;

            var opGen = GenPostTripOp();
            var gen = from throwCount in Gen.Choose(min, max)
                      from opCount in Gen.Choose(0, 32)
                      from ops in Gen.ArrayOf(opCount, opGen)
                      select new TripPropertyTests.TripScenario
                      {
                          ThrowCount = throwCount,
                          PostTripOps = ops,
                      };
            return Arb.From(gen);
        }

        private static Gen<TripPropertyTests.PostTripOp> GenPostTripOp()
        {
            return from kindIdx in Gen.Choose(0, 3)
                   from stateIdx in Gen.Choose(0, AllStates.Length - 1)
                   from handleIdx in Gen.Choose(0, HandleOps.Length - 1)
                   from corrId in Gen.Choose(0, int.MaxValue)
                   select new TripPropertyTests.PostTripOp
                   {
                       Kind = (TripPropertyTests.PostTripOpKind)kindIdx,
                       SessionStateValue = AllStates[stateIdx],
                       HandleOp = HandleOps[handleIdx],
                       HandleCorrelationId = (uint)corrId,
                   };
        }
    }

    #endregion
}
