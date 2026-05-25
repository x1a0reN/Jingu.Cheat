using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 任务 2.7 / Property 5：主线程派发顺序保留属性测试。
    ///
    /// 设计契约（design.md §Property 5 / requirements 1.7, 24.4, 24.7）：
    /// 来自同一模块的写操作序列 [w1, w2, ..., wN]，通过 <see cref="GameBridge.WriteField"/>
    /// / <see cref="GameBridge.Invoke"/> 提交后，在 Unity 主线程的执行顺序与提交顺序一致（FIFO）。
    ///
    /// 真实运行时由 <c>MainThreadDispatcher</c>（带 <c>lock(_lock)</c> 的 <see cref="Queue{T}"/>）承担派发，
    /// 单元测试用纯 C# 的 <see cref="FakeMainThreadDispatcher"/> 模拟同样的"加锁分配序号 + 入队"语义，
    /// 然后单线程 <see cref="FakeMainThreadDispatcher.Drain"/> 还原"主线程逐个出队执行"。
    ///
    /// 三条子性质：
    /// <list type="bullet">
    /// <item><description><b>5.A 单线程 FIFO</b>：1..1000 个 <see cref="GameBridge.WriteField"/> 提交后
    ///     执行顺序与提交顺序完全一致；最终字段值 = 最后一次写入的值。</description></item>
    /// <item><description><b>5.B 混合 Write/Invoke FIFO</b>：随机交错 <see cref="GameBridge.WriteField"/>
    ///     与 <see cref="GameBridge.Invoke"/>，提交序号在执行流上严格递增。</description></item>
    /// <item><description><b>5.C 多线程 per-thread FIFO</b>：K 个线程并发提交，每个线程内部的
    ///     提交顺序在执行流中保持单调。</description></item>
    /// </list>
    /// </summary>
    public class MainThreadOrderPropertyTests
    {
        /// <summary>
        /// 本测试关注 <b>FIFO 顺序</b>，不验证 <see cref="GameBridge.BusyThreshold"/> 的繁忙保护；
        /// 后者由 <c>GameBridgeBusyTests</c> 单独覆盖。这里把 <c>pendingCounter</c> 写死为 0
        /// 让 <c>IsBusy()</c> 永远短路返回 false，所有 <see cref="GameBridge.WriteField"/> /
        /// <see cref="GameBridge.Invoke"/> 都能进入 scheduler，确保我们能把"提交 N 条"的全量
        /// 行为暴露到 <see cref="FakeMainThreadDispatcher"/> 里观测。
        /// </summary>
        private static Func<int> AlwaysAvailable => () => 0;

        // ----------------------------------------------------------------
        // **Validates: Requirements 1.7, 24.4, 24.7**
        // Property 5.A — 单线程 FIFO
        //
        // 提交 1..N 个 WriteField，Drain 后：
        //   1) 执行序号 == [0, 1, ..., N-1]（严格 FIFO）；
        //   2) 字段最终值 == N - 1（说明最后一次写入"赢"，与提交顺序一致）；
        //   3) 所有 action 都被执行（无丢失）。
        // ----------------------------------------------------------------
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(WriteCountArbitrary) })]
        public Property WriteField_SingleThreadSubmissionPreservesFifo(int writeCount)
        {
            return new Func<bool>(() =>
            {
                if (writeCount <= 0) return true;

                var fake = new FakeMainThreadDispatcher();
                var bridge = new GameBridge(
                    scheduler: a => fake.Schedule(a),
                    pendingCounter: AlwaysAvailable,
                    log: null);
                var fx = new OrderFixture();

                for (int i = 0; i < writeCount; i++)
                {
                    bridge.WriteField(fx, nameof(OrderFixture.Marker), i);
                }

                // 提交完毕但 Drain 之前，字段值尚未被改写
                if (fx.Marker != 0) return false;
                if (fake.PendingCount != writeCount) return false;

                fake.Drain(out var execOrder, out _);

                if (execOrder.Count != writeCount) return false;
                for (int i = 0; i < writeCount; i++)
                {
                    if (execOrder[i] != i) return false;
                }

                if (fx.Marker != writeCount - 1) return false;
                if (fake.PendingCount != 0) return false;

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 5.A: 主线程派发单线程 FIFO");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 1.7, 24.4, 24.7**
        // Property 5.B — 混合 Write/Invoke FIFO
        //
        // 随机生成 op 列表 [Write(v) | Invoke(v)]，全部走同一 scheduler。
        // Drain 后：
        //   1) 执行序号严格递增（==[0..N-1]）；
        //   2) Invoke 累计的 fx.Tags 数量 == ops 中 Invoke 数量；
        //   3) 最后一个 op 是 Write 时 fx.Marker == 该 Write 的值；
        //      最后一个 op 是 Invoke 时 fx.Marker 等于"最后一次 Write 的值"或仍为 0（若无 Write）。
        // ----------------------------------------------------------------
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(MixedOpArbitrary) })]
        public Property MixedWriteAndInvoke_PreservesFifo(MixedOpSequence input)
        {
            return new Func<bool>(() =>
            {
                if (input == null || input.Ops == null || input.Ops.Length == 0) return true;

                var fake = new FakeMainThreadDispatcher();
                var bridge = new GameBridge(
                    scheduler: a => fake.Schedule(a),
                    pendingCounter: AlwaysAvailable,
                    log: null);
                var fx = new OrderFixture();

                int? lastWriteValue = null;
                int invokeCount = 0;
                var expectedTags = new List<int>(input.Ops.Length);

                for (int i = 0; i < input.Ops.Length; i++)
                {
                    var op = input.Ops[i];
                    switch (op.Kind)
                    {
                        case OpKind.Write:
                            bridge.WriteField(fx, nameof(OrderFixture.Marker), op.Value);
                            lastWriteValue = op.Value;
                            break;

                        case OpKind.Invoke:
                            bridge.Invoke(fx, nameof(OrderFixture.AppendTag), op.Value);
                            expectedTags.Add(op.Value);
                            invokeCount++;
                            break;
                    }
                }

                // 提交期间不应触发任何字段写或 Tags 写
                if (fx.Marker != 0) return false;
                if (fx.Tags.Count != 0) return false;
                if (fake.PendingCount != input.Ops.Length) return false;

                fake.Drain(out var execOrder, out _);

                // 1) 严格 FIFO
                if (execOrder.Count != input.Ops.Length) return false;
                for (int i = 0; i < execOrder.Count; i++)
                {
                    if (execOrder[i] != i) return false;
                }

                // 2) Invoke 计数 + 顺序
                if (fx.Tags.Count != invokeCount) return false;
                for (int i = 0; i < expectedTags.Count; i++)
                {
                    if (fx.Tags[i] != expectedTags[i]) return false;
                }

                // 3) 最后一次 Write 的值反映在 Marker 上
                int expectedMarker = lastWriteValue ?? 0;
                if (fx.Marker != expectedMarker) return false;

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 5.B: 主线程派发 Write/Invoke 混合 FIFO");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 1.7, 24.4, 24.7**
        // Property 5.C — 多线程 per-thread FIFO
        //
        // K 个线程，每个线程依次提交 M 条 Invoke(thread, localSeq)。
        // Drain 后：
        //   1) 总执行数 == K * M；
        //   2) 全局执行序号严格递增（FakeDispatcher 用 lock 保证"分配序号+入队"原子）；
        //   3) 对每个 thread t，过滤出该线程的 localSeq 子序列，必须 == [0, 1, ..., M-1]
        //      （线程间穿插，但线程内部 FIFO）。
        // ----------------------------------------------------------------
        [Property(MaxTest = 30, Arbitrary = new[] { typeof(MultiThreadConfigArbitrary) })]
        public Property MultiThreadedSubmission_PreservesPerThreadFifo(MultiThreadConfig cfg)
        {
            return new Func<bool>(() =>
            {
                if (cfg == null || cfg.ThreadCount <= 0 || cfg.OpsPerThread <= 0) return true;

                int K = cfg.ThreadCount;
                int M = cfg.OpsPerThread;

                var fake = new FakeMainThreadDispatcher();
                var bridge = new GameBridge(
                    scheduler: a => fake.Schedule(a),
                    pendingCounter: AlwaysAvailable,
                    log: null);
                var fx = new OrderFixture();

                // 用 ManualResetEventSlim 让 K 个工作线程同时起跑，提高真实并发度
                using (var startGate = new ManualResetEventSlim(initialState: false))
                {
                    var tasks = new Task[K];
                    for (int t = 0; t < K; t++)
                    {
                        int threadId = t;
                        tasks[t] = Task.Run(() =>
                        {
                            startGate.Wait();
                            for (int j = 0; j < M; j++)
                            {
                                bridge.Invoke(fx, nameof(OrderFixture.AppendTaggedSample), threadId, j);
                            }
                        });
                    }
                    startGate.Set();
                    Task.WaitAll(tasks);
                }

                if (fake.PendingCount != K * M) return false;
                if (fx.Samples.Count != 0) return false; // Drain 之前 action 不应执行

                fake.Drain(out var execOrder, out _);

                // 1) 总执行数
                if (execOrder.Count != K * M) return false;
                if (fx.Samples.Count != K * M) return false;

                // 2) 执行序号严格递增（FakeDispatcher 在 lock 内分配序号 + 入队，保证 FIFO）
                for (int i = 1; i < execOrder.Count; i++)
                {
                    if (execOrder[i] != execOrder[i - 1] + 1) return false;
                }

                // 3) 每个线程内部 FIFO：过滤出该线程的 localSeq 序列，验证 == [0..M-1]
                for (int t = 0; t < K; t++)
                {
                    int expected = 0;
                    for (int i = 0; i < fx.Samples.Count; i++)
                    {
                        var s = fx.Samples[i];
                        if (s.ThreadId != t) continue;
                        if (s.LocalSeq != expected) return false;
                        expected++;
                    }
                    if (expected != M) return false; // 该线程的全部 op 都被记录
                }

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 5.C: 主线程派发多线程 per-thread FIFO");
        }
    }

    #region Fake MainThreadDispatcher（同语义模拟真实 MainThreadDispatcher）

    /// <summary>
    /// 模拟真实 <c>MainThreadDispatcher.Schedule</c> 的纯 C# 替身：
    /// <list type="bullet">
    /// <item><description><b>Schedule</b>：在 <c>lock</c> 内"分配单调序号 + 入队"，与真实实现的
    ///     <c>lock(_lock) { _pending.Enqueue(action); }</c> 一致；多线程并发提交时，
    ///     入队顺序就是序号顺序，等价于"主线程下一帧到达时拿到的快照顺序"。</description></item>
    /// <item><description><b>Drain</b>：单线程逐个出队执行 action（模拟 Unity 主线程在
    ///     <c>Camera.onPreCull</c> 帧上的 <c>Pump</c>）。</description></item>
    /// <item><description><b>PendingCount</b>：暴露给 <see cref="GameBridge"/> 的 <c>pendingCounter</c>，
    ///     供 <c>IsBusy()</c> 检查。</description></item>
    /// </list>
    /// </summary>
    internal sealed class FakeMainThreadDispatcher
    {
        private readonly object _lock = new object();
        private readonly Queue<Entry> _queue = new Queue<Entry>();
        private long _submitCounter;

        public int PendingCount
        {
            get { lock (_lock) return _queue.Count; }
        }

        /// <summary>
        /// 在 <c>lock</c> 内分配序号并入队。返回此次提交的全局序号。
        /// </summary>
        public long Schedule(Action action)
        {
            if (action == null) return -1;
            lock (_lock)
            {
                long seq = _submitCounter++;
                int tid = Thread.CurrentThread.ManagedThreadId;
                _queue.Enqueue(new Entry(seq, tid, action));
                return seq;
            }
        }

        /// <summary>
        /// 单线程出队执行所有 action。返回执行顺序（按 Drain 出队顺序排列的提交序号）
        /// 与提交线程 ID 序列。
        /// </summary>
        public void Drain(out List<long> executionOrder, out List<int> submitterThreadIds)
        {
            executionOrder = new List<long>();
            submitterThreadIds = new List<int>();
            while (true)
            {
                Entry next;
                lock (_lock)
                {
                    if (_queue.Count == 0) break;
                    next = _queue.Dequeue();
                }
                executionOrder.Add(next.SubmitSeq);
                submitterThreadIds.Add(next.SubmitterTid);
                next.Action();
            }
        }

        private readonly struct Entry
        {
            public readonly long SubmitSeq;
            public readonly int SubmitterTid;
            public readonly Action Action;

            public Entry(long seq, int tid, Action action)
            {
                SubmitSeq = seq;
                SubmitterTid = tid;
                Action = action;
            }
        }
    }

    #endregion

    #region 反射目标 fixture

    /// <summary>
    /// 测试 fixture：覆盖 WriteField（写 <see cref="Marker"/>）与 Invoke
    /// （<see cref="AppendTag"/> / <see cref="AppendTaggedSample"/>）两条路径，
    /// 直接观测每个 action 是否真的被执行以及执行顺序。
    /// </summary>
    public sealed class OrderFixture
    {
        public int Marker;

        public List<int> Tags = new List<int>();

        public List<TaggedSample> Samples = new List<TaggedSample>();

        public void AppendTag(int v)
        {
            Tags.Add(v);
        }

        public void AppendTaggedSample(int threadId, int localSeq)
        {
            Samples.Add(new TaggedSample(threadId, localSeq));
        }
    }

    public readonly struct TaggedSample
    {
        public readonly int ThreadId;
        public readonly int LocalSeq;

        public TaggedSample(int threadId, int localSeq)
        {
            ThreadId = threadId;
            LocalSeq = localSeq;
        }
    }

    #endregion

    #region FsCheck 数据模型

    public enum OpKind
    {
        Write,
        Invoke,
    }

    public class MixedOp
    {
        public OpKind Kind { get; set; }
        public int Value { get; set; }
        public override string ToString() => $"{Kind}({Value})";
    }

    public class MixedOpSequence
    {
        public MixedOp[] Ops { get; set; }
        public override string ToString() => $"Mixed[len={Ops?.Length ?? 0}]";
    }

    public class MultiThreadConfig
    {
        public int ThreadCount { get; set; }
        public int OpsPerThread { get; set; }
        public override string ToString() => $"K={ThreadCount}, M={OpsPerThread}";
    }

    #endregion

    #region FsCheck Arbitrary

    /// <summary>
    /// 5.A 输入：写入次数 N ∈ [1, 1000]。覆盖 design.md 中"模拟 1000 个 WriteField 提交"的边界。
    /// </summary>
    public class WriteCountArbitrary
    {
        public static Arbitrary<int> Counts()
        {
            // 偏向小规模以快速覆盖边界（1, 2, 3...），同时保留偶尔 1000 的"满档"样本。
            var gen = Gen.Frequency(
                Tuple.Create(70, Gen.Choose(1, 50)),
                Tuple.Create(20, Gen.Choose(50, 300)),
                Tuple.Create(10, Gen.Choose(300, 1000)));
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 5.B 输入：混合 Write/Invoke 序列，长度 1..200。
    /// </summary>
    public class MixedOpArbitrary
    {
        public static Arbitrary<MixedOpSequence> Sequences()
        {
            var genOp = from kind in Gen.Elements(OpKind.Write, OpKind.Invoke)
                        from value in Gen.Choose(int.MinValue / 2, int.MaxValue / 2)
                        select new MixedOp { Kind = kind, Value = value };

            var gen = from len in Gen.Choose(1, 200)
                      from ops in Gen.ArrayOf(len, genOp)
                      select new MixedOpSequence { Ops = ops };

            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 5.C 输入：线程数 K ∈ [2, 6]，每线程 op 数 M ∈ [10, 200]。
    /// 控制 K*M ≤ 1200 避免单次迭代过慢。
    /// </summary>
    public class MultiThreadConfigArbitrary
    {
        public static Arbitrary<MultiThreadConfig> Configs()
        {
            var gen = from k in Gen.Choose(2, 6)
                      from m in Gen.Choose(10, 200)
                      select new MultiThreadConfig { ThreadCount = k, OpsPerThread = m };
            return Arb.From(gen);
        }
    }

    #endregion
}
