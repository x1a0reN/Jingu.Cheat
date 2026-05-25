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

// 命名空间 GameBridge 与类型 GameBridge 同名，全限定写法会触发 CS0426，统一起别名。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// Revert 还原原值属性测试。对应任务 6.10 / Property 3。
    ///
    /// 设计契约（design.md §11 Revert 快照协议 + Requirements 1.7, 1.8, 24.4, 24.7）：
    /// 对任意模块 M 与其声明的字段集合 F，若 M 在 <c>OnSessionEnter</c> 时为 F 拍快照、
    /// 在启用期间对 F 做了任意写入序列，则调用 <c>M.Revert()</c> 后 F 中每个字段的值
    /// 必须等于快照值（除非快照已被显式清除）。
    ///
    /// 用一个 <see cref="FakeGame"/>（int / float / bool / string 四种典型字段）+
    /// <see cref="FakeRevertModule"/>（继承 <see cref="CheatModuleBase"/>）来跑全套
    /// "拍快照 → 任意写序列 → Revert" 流程，避免依赖游戏程序集 / 反射路径。
    ///
    /// 涵盖两个子性质：
    /// <list type="bullet">
    /// <item><description>3.A：任意 (FakeGame 初值, 写操作序列) 下，Revert 后 FakeGame 字段
    ///     与初值字段级相等（核心契约，对应 R1.7 / R1.8 / R24.4 / R24.7）。</description></item>
    /// <item><description>3.B：Revert 走完后基类应清空 <c>Originals</c> 并重置 <c>SnapshotTaken</c>，
    ///     以保证下次 OnSessionEnter 会重新拍快照——这是"快照已被显式清除"语义的具体落地。</description></item>
    /// </list>
    ///
    /// 静态状态：本测试构造的 <see cref="CheatContext"/> 仅占用进程内匿名 MMF 段，
    /// 不依赖 <see cref="TaggedLogger"/> 全局目录，故无需挂在 TaggedLoggerStaticStateCollection 上。
    /// </summary>
    public sealed class RevertPropertyTests : IDisposable
    {
        // ============================================================
        // 共享 fixture：一段足够小的事件 ring，用于构造 CheatContext 的 IPC / Events 依赖。
        // 正常 Revert 路径完全不写事件帧，所以 ring 容量给到 4KB 已绰绰有余。
        // 仅在 Trip（熔断）路径上才会推 toast，本测试的 fake module 不抛异常，永远走不到 Trip。
        // ============================================================

        private const long RingOffset = 0;
        private const uint Capacity = 4096;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly CheatContext _ctx;
        private readonly string _tmpConfigPath;

        public RevertPropertyTests()
        {
            _mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            _acc = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_acc, RingOffset, Capacity);

            var reader = new RingBufferReader(_acc, RingOffset, Capacity);
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_Revert_" + Guid.NewGuid().ToString("N") + ".json");

            var bridge = new GameBridgeImpl();
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(reader, writer);
            var events = new CheatEventStream(writer);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("RevertPropertyTests");

            _ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);
        }

        public void Dispose()
        {
            try { _acc?.Dispose(); } catch { /* ignore */ }
            try { _mmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
        }

        // ============================================================
        // **Validates: Requirements 1.7, 1.8, 24.4, 24.7**
        // Property 3.A — 任意写操作序列后 Revert 还原 FakeGame 所有字段到快照值
        //
        // 步骤：
        //   1) 把 scenario.Initial 拷贝两份：一份给 fake module 当真实"游戏状态"被改、
        //      一份留作"金标准"以便 Revert 后做字段级比较。
        //   2) module.OnRegister(ctx) → OnSessionEnter(Field) 触发基类 TakeSnapshot。
        //      此时模块的 Originals 会记录 4 个字段的初值。
        //   3) 顺序 ApplyWrite 全部写操作。每条 op 选定一个字段并覆盖为任意 payload，
        //      使得 game 的字段值偏离初值。
        //   4) module.Revert() → 基类调 OnRevert 把 Originals 写回 game，再清空 Originals。
        //   5) 断言 game 字段级 == initialCopy；且模块未熔断。
        //
        // 该不变量直接对应 design.md §11 与 R1.7（异常熔断后 Revert 回滚）/ R1.8（进程退出
        // 时 Revert 不污染存档）/ R24.4（模块写操作可回滚）/ R24.7（紧急关闭 Revert 全部模块）。
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(RevertScenarioArbitrary) })]
        public Property Revert_AfterArbitraryWrites_RestoresAllFieldsToSnapshot(RevertScenario scenario)
        {
            return new Func<bool>(() =>
            {
                if (scenario == null || scenario.Initial == null || scenario.Operations == null) return false;

                // 1) 复制两份：一份给模块改、一份留作金标准
                var golden = scenario.Initial.Clone();
                var game = scenario.Initial.Clone();

                // 2) 注册 + 进场（首次进场会触发基类的 TakeSnapshot）
                var module = new FakeRevertModule(game);
                module.OnRegister(_ctx);
                module.OnSessionEnter(SessionState.Field);

                // 拍快照后 Originals 必须正好覆盖 4 个字段，否则后续 Revert 失真
                if (module.OriginalsCount != 4) return false;

                // 3) 应用任意写序列，让 game 偏离初值（也允许序列为空——平凡情形仍应满足契约）
                foreach (var op in scenario.Operations)
                {
                    module.ApplyWrite(op);
                }

                // 4) Revert：基类会调 OnRevert 把 Originals 写回 game
                module.Revert();

                // 5.a) 字段级深比较：game 所有字段必须与 initialCopy 一致
                if (!game.ValueEquals(golden)) return false;

                // 5.b) 整个流程未发生异常，模块也不应进入熔断态
                if (module.IsTrippedOpen) return false;

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 3.A: 任意写序列后 Revert 把 FakeGame 字段还原到 OnSessionEnter 时的快照值");
        }

        // ============================================================
        // **Validates: Requirements 1.7, 1.8, 24.4**
        // Property 3.B — Revert 后基类清空 Originals 与 SnapshotTaken
        //
        // design.md §11 末段约定"快照已被显式清除"——这条性质保证：
        //   * 第二次 OnSessionEnter 会重新拍快照（而不是沿用旧值），让"Revert 后再启用"
        //     等价于"全新启用"。
        //   * Revert 是终态操作：Originals 不会残留半个快照值污染下次回滚。
        //
        // 它由基类 Revert() 的 finally 块保证（即使 OnRevert 抛异常也清），
        // 但本属性聚焦"成功路径"——所有写操作都不会让 OnRevert 抛异常，因此应稳定满足。
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(RevertScenarioArbitrary) })]
        public Property Revert_AfterArbitraryWrites_ClearsOriginalsAndSnapshotFlag(RevertScenario scenario)
        {
            return new Func<bool>(() =>
            {
                if (scenario == null || scenario.Initial == null || scenario.Operations == null) return false;

                var game = scenario.Initial.Clone();
                var module = new FakeRevertModule(game);
                module.OnRegister(_ctx);
                module.OnSessionEnter(SessionState.Field);

                foreach (var op in scenario.Operations)
                {
                    module.ApplyWrite(op);
                }

                module.Revert();

                if (module.OriginalsCount != 0) return false;
                if (module.SnapshotTakenForTests) return false;
                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 3.B: Revert 走完后 Originals 已清空且 SnapshotTaken=false");
        }

        // ============================================================
        // FakeGame：4 种典型字段（int / float / bool / string）
        // 选这 4 种类型的理由：
        //   * int / float 覆盖装箱 + 值类型相等比较路径；
        //   * bool 覆盖最简单的"二元状态"，避免 Revert 把 false→true 漏掉；
        //   * string 覆盖引用类型 / null 路径——基类 Originals 是 Dictionary<string, object>，
        //     存 string 与存 null 在 unbox 时分支不同，是回归热点。
        // ============================================================

        public sealed class FakeGame
        {
            public int IntValue;
            public float FloatValue;
            public bool BoolValue;
            public string StringValue;

            public FakeGame Clone() => new FakeGame
            {
                IntValue = IntValue,
                FloatValue = FloatValue,
                BoolValue = BoolValue,
                StringValue = StringValue
            };

            /// <summary>字段级深比较；string 用序数比较以避免本地化坑。</summary>
            public bool ValueEquals(FakeGame other)
            {
                if (other == null) return false;
                if (IntValue != other.IntValue) return false;
                // 浮点用 float.Equals：本测试生成的 float 都是 i/100f 形式的有限值（生成器
                // 已规避 NaN / Infinity / ±0 歧义），Equals 在该值域上等价于数值相等，
                // 同时避免 net472 缺失 BitConverter.SingleToInt32Bits 的问题。
                if (!FloatValue.Equals(other.FloatValue)) return false;
                if (BoolValue != other.BoolValue) return false;
                if (!string.Equals(StringValue, other.StringValue, StringComparison.Ordinal)) return false;
                return true;
            }
        }

        /// <summary>
        /// 一条写操作：选择字段下标 + 该字段的覆盖值。
        /// 用 sum-type 风格（4 个 payload 字段共存，按 FieldIdx 选择激活的一个）
        /// 是为了让 FsCheck 生成器写起来直观——比每种字段单独写一个子类来得便宜。
        /// </summary>
        public sealed class WriteOp
        {
            /// <summary>0=Int, 1=Float, 2=Bool, 3=String。</summary>
            public int FieldIdx;
            public int IntPayload;
            public float FloatPayload;
            public bool BoolPayload;
            public string StringPayload;
        }

        /// <summary>
        /// FsCheck 用的输入聚合：(FakeGame 初值, 写操作序列)。
        /// </summary>
        public sealed class RevertScenario
        {
            public FakeGame Initial { get; set; }
            public WriteOp[] Operations { get; set; }
        }

        // ============================================================
        // FakeRevertModule：CheatModuleBase 子类，所有"游戏状态"都在 FakeGame 上。
        //
        // 与真实 PlayerModule 等的差异：
        //   * 不通过 GameBridge 走反射，直接读写 FakeGame 字段——避开 Unity 程序集依赖；
        //   * 不订阅热键 / IPC；
        //   * Handle 永远返回 Ok，IPC 在本属性中不参与。
        //
        // 与真实模块的相同点（保证属性可移植）：
        //   * 在 TakeSnapshot 中把所有"会被写"的字段塞进 Originals；
        //   * OnRevert 严格按 Originals 写回；
        //   * 写操作（ApplyWrite）独立于 Revert 路径——这正是 design.md §11 描述的"任意写序列"。
        // ============================================================

        public sealed class FakeRevertModule : CheatModuleBase
        {
            internal const string KeyInt = "Int";
            internal const string KeyFloat = "Float";
            internal const string KeyBool = "Bool";
            internal const string KeyString = "String";

            private readonly FakeGame _game;

            public FakeRevertModule(FakeGame game)
            {
                _game = game ?? throw new ArgumentNullException(nameof(game));
            }

            public override string Id => "fake-revert";
            public override string DisplayName => "fake-revert-module";
            public override SessionMask AvailableIn => SessionMask.All;
            public override CheatResponse Handle(CheatRequest req) => CheatResponse.Ok();

            // 暴露受保护状态以便测试断言（保持 protected 访问权——只是借公共 wrapper 暴露）
            public int OriginalsCount => Originals.Count;
            public bool SnapshotTakenForTests => SnapshotTaken;

            protected override void TakeSnapshot()
            {
                Originals[KeyInt] = _game.IntValue;
                Originals[KeyFloat] = _game.FloatValue;
                Originals[KeyBool] = _game.BoolValue;
                Originals[KeyString] = _game.StringValue;     // 允许 null
            }

            /// <summary>把单条写操作落到 FakeGame；不经过 GameBridge / 主线程派发。</summary>
            public void ApplyWrite(WriteOp op)
            {
                if (op == null) return;
                switch (op.FieldIdx)
                {
                    case 0: _game.IntValue = op.IntPayload; break;
                    case 1: _game.FloatValue = op.FloatPayload; break;
                    case 2: _game.BoolValue = op.BoolPayload; break;
                    case 3: _game.StringValue = op.StringPayload; break;
                    // 其他取值由 Arbitrary 排除；防御式分支留空表示 no-op
                }
            }

            protected override void OnRevert()
            {
                // 严格按 design.md §11 的样板：用 TryGetValue 做 null-safe 读，再 cast 回写
                if (Originals.TryGetValue(KeyInt, out var iv) && iv is int i) _game.IntValue = i;
                if (Originals.TryGetValue(KeyFloat, out var fv) && fv is float f) _game.FloatValue = f;
                if (Originals.TryGetValue(KeyBool, out var bv) && bv is bool b) _game.BoolValue = b;
                if (Originals.TryGetValue(KeyString, out var sv))
                {
                    // string 可能为 null；is 模式不能匹配 null，单独处理这一支
                    _game.StringValue = sv as string;
                }
            }
        }
    }

    #region FsCheck Arbitrary

    /// <summary>
    /// (FakeGame 初值, 0..32 长度的写操作序列) 生成器。
    ///
    /// 关键约束：
    /// <list type="bullet">
    /// <item>所有 float 都是 1/100 精度有限值，避开 NaN / Infinity（这些值的相等比较语义
    ///     在 BitConverter.SingleToInt32Bits 路径下会变得反直觉）。</item>
    /// <item>所有 string 包含 <c>null</c> 与若干非空样本，覆盖 Originals 的 null 分支。</item>
    /// <item>FieldIdx 严格落在 0..3。</item>
    /// <item>序列长度 0..32：包括"空序列"平凡情形与"足够多次写"的常规情形，且远低于
    ///     CheatControlBlock ring 容量，避免本属性在数据量上踩到 ring 边界。</item>
    /// </list>
    /// </summary>
    public static class RevertScenarioArbitrary
    {
        // 字符串样本池：null + 空串 + 中英文 + 边界字符（emoji、控制字符等）
        // 这些值经过 Originals (object) 装箱再 cast 回 string 都应保真。
        private static readonly string[] StringSamples =
        {
            null,
            "",
            "a",
            "Hello",
            "测试-中文",
            "with space",
            "with\ttab\nnewline",
            "🐉🗡",   // 表情符 / 高位代理对
        };

        public static Arbitrary<RevertPropertyTests.RevertScenario> Scenarios()
        {
            var initialGen = GenFakeGame();
            var opGen = GenWriteOp();

            var gen = from initial in initialGen
                      from opCount in Gen.Choose(0, 32)
                      from ops in Gen.ArrayOf(opCount, opGen)
                      select new RevertPropertyTests.RevertScenario
                      {
                          Initial = initial,
                          Operations = ops
                      };
            return Arb.From(gen);
        }

        private static Gen<RevertPropertyTests.FakeGame> GenFakeGame()
        {
            return from i in Gen.Choose(-1_000_000, 1_000_000)
                   from f in GenFiniteFloat()
                   from b in GenBool()
                   from s in GenString()
                   select new RevertPropertyTests.FakeGame
                   {
                       IntValue = i,
                       FloatValue = f,
                       BoolValue = b,
                       StringValue = s
                   };
        }

        private static Gen<RevertPropertyTests.WriteOp> GenWriteOp()
        {
            return from idx in Gen.Choose(0, 3)
                   from i in Gen.Choose(-1_000_000, 1_000_000)
                   from f in GenFiniteFloat()
                   from b in GenBool()
                   from s in GenString()
                   select new RevertPropertyTests.WriteOp
                   {
                       FieldIdx = idx,
                       IntPayload = i,
                       FloatPayload = f,
                       BoolPayload = b,
                       StringPayload = s
                   };
        }

        // 1/100 精度有限 float（±10000）。同样的精度在 ConfigRoundTripPropertyTests 中已被
        // 验证过位级保真，这里继续沿用，保证 BitConverter 路径稳定。
        private static Gen<float> GenFiniteFloat() =>
            Gen.Choose(-1_000_000, 1_000_000).Select(i => i / 100f);

        private static Gen<bool> GenBool() =>
            Gen.Choose(0, 1).Select(i => i == 1);

        private static Gen<string> GenString()
        {
            int max = StringSamples.Length - 1;
            return Gen.Choose(0, max).Select(i => StringSamples[i]);
        }
    }

    #endregion
}
