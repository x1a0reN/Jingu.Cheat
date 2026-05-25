using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 批量操作进度单调性属性测试。对应 tasks.md 7.4 / Property 8 / design.md §10。
    ///
    /// 设计契约（requirements R5.3 / R6.7 / R9.3 / R24.6）：
    /// 对任意批量操作 op，<see cref="BatchOperationRunner"/> 通过 batch-progress 事件流
    /// 推送的 percent 序列必须单调非递减；最终 percent == 100 当且仅当 op 完成；
    /// 中途 <see cref="BatchOperationRunner.Cancel(string)"/> 后不再推进度。
    ///
    /// 两条子性质：
    /// <list type="bullet">
    /// <item><description><b>8.A</b>：N ∈ [1, 10000] 跑到结束，所有 batch-progress 事件的
    /// percent 单调非递减；首帧 == 0；末帧 == 100；完成后 PendingCount 归零且不再推帧。</description></item>
    /// <item><description><b>8.B</b>：N ∈ [50, 1000] 中途 Cancel，runner 至多再推一帧 cancel-ack；
    /// 该帧的 current 必然 ≤ Cancel 时的 current；其后任何 Tick 都不再推进度。</description></item>
    /// </list>
    ///
    /// fixture 风格：每条样本独立构造一份进程内匿名 MMF + ring（参考 RingBufferPropertyTests），
    /// 避免 200 条样本之间事件 ring 残留旧帧。事件流走 UnthrottledEvents 让默认 16ms 节流永远放行
    /// （nowProvider 每次推进 100 ms），与 <see cref="BatchOperationRunnerTests"/> 同款做法。
    /// </summary>
    public class BatchProgressPropertyTests
    {
        // ring 容量：256K 远超 10000-step 批量在分帧推进期间的瞬态积压（即使我们其实在每 tick 后都 drain）。
        // 选这个上限既给"未来调整 StepsPerTick"留足余量，也避免单帧体过大时的 ArgumentException。
        private const long RingOffset = 0;
        private const uint Capacity = 256 * 1024;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        // ---- 共享辅助 ----------------------------------------------------

        /// <summary>创建一份独立的进程内 MMF 段并把 ring 头写好。</summary>
        private static (MemoryMappedFile mmf, MemoryMappedViewAccessor acc) CreateRing()
        {
            var mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            var acc = mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(acc, RingOffset, Capacity);
            return (mmf, acc);
        }

        /// <summary>
        /// 构造一个让 batch-progress 默认 16ms 节流永远放行的事件流：每次取 now 都跨过 16ms 阈值。
        /// 复刻 BatchOperationRunnerTests.UnthrottledEvents。
        /// </summary>
        private static CheatEventStream UnthrottledEvents(RingBufferWriter writer)
        {
            long t = 0;
            return new CheatEventStream(writer, log: null,
                nowProvider: () => { t += 100; return t; });
        }

        /// <summary>简单的 step 迭代器，从 1 到 total。</summary>
        private static IEnumerator<int> Range(int total)
        {
            for (int i = 1; i <= total; i++) yield return i;
        }

        /// <summary>把 ring 当前所有可读帧解为 JSON 字符串列表（payload 字符串部分）。</summary>
        private static List<string> DrainEvents(RingBufferReader reader)
        {
            var jsons = new List<string>();
            while (reader.TryDequeue(out var frame))
            {
                int bodyLen = frame.Length - CheatControlConstants.FrameHeaderSize;
                jsons.Add(Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen));
            }
            return jsons;
        }

        /// <summary>
        /// 从 batch-progress JSON 文本中提取整数字段（percent / current / total）。
        /// payload 的 key 都不会和 topic / id 文本冲突，所以一次 IndexOf 即可定位。
        /// </summary>
        private static int ParseInt(string json, string key)
        {
            string pattern = "\"" + key + "\":";
            int idx = json.IndexOf(pattern, StringComparison.Ordinal);
            if (idx < 0) return -1;
            int start = idx + pattern.Length;
            int end = start;
            if (end < json.Length && json[end] == '-') end++;
            while (end < json.Length && json[end] >= '0' && json[end] <= '9') end++;
            if (end == start) return -1;
            return int.Parse(json.Substring(start, end - start));
        }

        // ============================================================
        // **Validates: Requirements 5.3, 6.7, 9.3, 24.6**
        // Property 8.A — percent 单调非递减且末帧 == 100
        //
        // 取 N ∈ [1, 10000]：
        //   * Submit 触发初始 0% 帧；
        //   * 反复 Tick 直至 PendingCount = 0，并在每次 Tick 后立即 drain；
        //   * 期望：
        //       - 序列长度 ≥ 2（至少有"起跑 0%" + "完成 100%"）；
        //       - percent[0] == 0；
        //       - 任意 i: percent[i] >= percent[i-1]；
        //       - percent[last] == 100；
        //       - 完成后再 Tick 不会再推帧。
        // ============================================================

        [Property(MaxTest = 30, Arbitrary = new[] { typeof(BatchTotalArbitrary) })]
        public Property BatchProgress_PercentIsMonotonicNonDecreasingAndEndsAt100(BatchTotalInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null || input.Total < 1 || input.Total > 10000) return false;

                var (mmf, acc) = CreateRing();
                try
                {
                    var reader = new RingBufferReader(acc, RingOffset, Capacity);
                    var writer = new RingBufferWriter(acc, RingOffset, Capacity);
                    var events = UnthrottledEvents(writer);

                    var runner = new BatchOperationRunner();
                    // pendingCounter 注入 0 避免依赖 MainThreadDispatcher（Unity 主线程派发器）。
                    runner.Configure(events, segment: null, log: null, pendingCounter: () => 0);

                    var op = new BatchOperation(
                        "prop-mono-" + input.Total,
                        "monotonic",
                        Range(input.Total),
                        total: input.Total);
                    var resp = runner.Submit(op);
                    if (!resp.IsOk) return false;

                    // 收集起跑 0% 帧。
                    var percentSeq = new List<int>();
                    foreach (var json in DrainEvents(reader))
                    {
                        int p = ParseInt(json, "percent");
                        if (p < 0) return false;
                        percentSeq.Add(p);
                    }

                    // 跑到结束。最坏情况下（StepsPerTick 默认 50）N=10000 需要 200 次 tick；
                    // 加 8 帧防御性 buffer 防止配置异常导致死循环。
                    int safetyMaxTicks = (input.Total / runner.StepsPerTick) + 8;
                    int ticks = 0;
                    while (runner.PendingCount > 0)
                    {
                        runner.Tick();
                        foreach (var json in DrainEvents(reader))
                        {
                            int p = ParseInt(json, "percent");
                            if (p < 0) return false;
                            percentSeq.Add(p);
                        }
                        if (++ticks > safetyMaxTicks) return false; // 不应进入此分支
                    }

                    // 1) 至少 2 帧（起跑 + 完成）。
                    if (percentSeq.Count < 2) return false;
                    // 2) 起跑帧 percent == 0。
                    if (percentSeq[0] != 0) return false;
                    // 3) 末帧 percent == 100。
                    if (percentSeq[percentSeq.Count - 1] != 100) return false;
                    // 4) 单调非递减。
                    for (int i = 1; i < percentSeq.Count; i++)
                    {
                        if (percentSeq[i] < percentSeq[i - 1]) return false;
                    }

                    // 5) 完成后再 Tick 不应推任何帧。
                    int beforeIdle = percentSeq.Count;
                    runner.Tick();
                    foreach (var _ in DrainEvents(reader)) percentSeq.Add(-1);
                    if (percentSeq.Count != beforeIdle) return false;

                    return true;
                }
                finally
                {
                    try { acc?.Dispose(); } catch { /* ignore */ }
                    try { mmf?.Dispose(); } catch { /* ignore */ }
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 8.A: batch-progress percent 单调非递减且末帧 == 100");
        }

        // ============================================================
        // **Validates: Requirements 5.3, 6.7, 9.3, 24.6**
        // Property 8.B — Cancel 后 current 不再增加，最多 1 帧 cancel-ack
        //
        // 取 (Total ∈ [50, 1000], TicksBeforeCancel ∈ [1, 10])：
        //   * 把 StepsPerTick 收紧到 3 以确保 [1, 10] 帧内不会自然完成（最多 30 步 ≪ 50）。
        //   * Submit 后吞掉 0% 起跑帧；
        //   * 跑 K 次 Tick 并跟踪最近一次事件的 current（= currentBeforeCancel）；
        //   * 调 Cancel(batchId) 必须返回 true（前置条件）；
        //   * 再 Tick 5 次：runner 在感知 cancel 后第一次 tick 内仅推一帧 cancel-ack
        //     （current = currentBeforeCancel, percent = 不变），其后再 Tick 全部 no-op。
        //   * 期望：
        //       - cancel 后所有事件的 current ≤ currentBeforeCancel；
        //       - cancel 后事件总数恰好 == 1；
        //       - cancel 后 PendingCount 归零。
        // ============================================================

        [Property(MaxTest = 30, Arbitrary = new[] { typeof(CancelScenarioArbitrary) })]
        public Property BatchProgress_AfterCancelNoFurtherProgress(CancelScenarioInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null) return false;
                if (input.Total < 50 || input.Total > 1000) return false;
                if (input.TicksBeforeCancel < 1 || input.TicksBeforeCancel > 10) return false;

                var (mmf, acc) = CreateRing();
                try
                {
                    var reader = new RingBufferReader(acc, RingOffset, Capacity);
                    var writer = new RingBufferWriter(acc, RingOffset, Capacity);
                    var events = UnthrottledEvents(writer);

                    var runner = new BatchOperationRunner();
                    runner.Configure(events, segment: null, log: null, pendingCounter: () => 0);
                    // 收紧 StepsPerTick 以保证 K ≤ 10 次 tick 后批次仍未完成。
                    runner.StepsPerTick = 3;

                    string batchId = "prop-cancel-" + input.Total + "-" + input.TicksBeforeCancel;
                    var op = new BatchOperation(batchId, "cancellable",
                        Range(input.Total), total: input.Total);
                    var resp = runner.Submit(op);
                    if (!resp.IsOk) return false;

                    DrainEvents(reader); // 吞掉初始 0% 帧

                    // 跑 K 次 tick，跟踪最近一次事件的 current。
                    int currentBeforeCancel = 0;
                    for (int i = 0; i < input.TicksBeforeCancel; i++)
                    {
                        runner.Tick();
                        foreach (var json in DrainEvents(reader))
                        {
                            int cur = ParseInt(json, "current");
                            if (cur < 0) return false;
                            currentBeforeCancel = cur;
                        }
                    }

                    // 前置条件：批次仍在运行（不应自然完成）。
                    if (runner.PendingCount == 0) return false;
                    if (currentBeforeCancel >= input.Total) return false;

                    // 取消必须命中。
                    if (!runner.Cancel(batchId)) return false;

                    int eventsAfterCancel = 0;
                    for (int i = 0; i < 5; i++)
                    {
                        runner.Tick();
                        foreach (var json in DrainEvents(reader))
                        {
                            eventsAfterCancel++;
                            int cur = ParseInt(json, "current");
                            if (cur < 0) return false;
                            // cancel 后任何事件的 current 都不应超过 cancel 时的 current。
                            if (cur > currentBeforeCancel) return false;
                        }
                    }

                    // runner 在 cancel 后第一次 tick 推恰好 1 帧 cancel-ack，其后不再推。
                    if (eventsAfterCancel != 1) return false;

                    // cancel 完成后队列与活跃批次都为空。
                    if (runner.PendingCount != 0) return false;

                    return true;
                }
                finally
                {
                    try { acc?.Dispose(); } catch { /* ignore */ }
                    try { mmf?.Dispose(); } catch { /* ignore */ }
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 8.B: Cancel 后不再推进度（current 不再增加，至多 1 帧 cancel-ack）");
        }
    }

    #region FsCheck 输入与生成器

    /// <summary>Property 8.A 输入：批次总量。</summary>
    public class BatchTotalInput
    {
        public int Total { get; set; }
        public override string ToString() => "Total=" + Total;
    }

    /// <summary>Property 8.A 生成器：N ∈ [1, 10000]。</summary>
    public static class BatchTotalArbitrary
    {
        public static Arbitrary<BatchTotalInput> Inputs()
        {
            var gen = from n in Gen.Choose(1, 10000)
                      select new BatchTotalInput { Total = n };
            return Arb.From(gen);
        }
    }

    /// <summary>Property 8.B 输入：批次总量 + 取消前的 tick 次数。</summary>
    public class CancelScenarioInput
    {
        public int Total { get; set; }
        public int TicksBeforeCancel { get; set; }
        public override string ToString() => "Total=" + Total + ", Ticks=" + TicksBeforeCancel;
    }

    /// <summary>Property 8.B 生成器：Total ∈ [50, 1000]，K ∈ [1, 10]。</summary>
    public static class CancelScenarioArbitrary
    {
        public static Arbitrary<CancelScenarioInput> Inputs()
        {
            var gen = from n in Gen.Choose(50, 1000)
                      from k in Gen.Choose(1, 10)
                      select new CancelScenarioInput { Total = n, TicksBeforeCancel = k };
            return Arb.From(gen);
        }
    }

    #endregion
}
