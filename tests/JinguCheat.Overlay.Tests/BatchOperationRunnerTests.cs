using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// BatchOperationRunner 单元测试。覆盖 tasks.md 7.1 的所有契约:
    /// <list type="bullet">
    /// <item><description>Submit 返回 batchId 并初始化共享段标志位。</description></item>
    /// <item><description>队列长度上限保护:MainThreadDispatcher.PendingCount &gt; 200 → BUSY。</description></item>
    /// <item><description>Tick 每帧最多推进 StepsPerTick 个 step。</description></item>
    /// <item><description>Cancel 命中后停止推进 + 推送一次取消进度。</description></item>
    /// <item><description>共享段 BatchInProgress / BatchPercent / BatchCancelRequested 联动正确。</description></item>
    /// <item><description>Steps.MoveNext 抛异常被吞掉,批次按取消语义结束。</description></item>
    /// </list>
    /// </summary>
    public sealed class BatchOperationRunnerTests : IDisposable
    {
        // 进程内匿名 MMF + mini ring,与 CheatEventStreamTests 保持同样的 setup 风格。
        private const long RingOffset = 0;
        private const uint Capacity = 16384;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly RingBufferReader _reader;
        private readonly RingBufferWriter _writer;
        private readonly CheatEventStream _events;

        public BatchOperationRunnerTests()
        {
            _mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            _acc = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_acc, RingOffset, Capacity);

            _reader = new RingBufferReader(_acc, RingOffset, Capacity);
            _writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            // -1 强制不走默认节流(batch-progress 默认 16ms),便于精确断言每一帧。
            _events = new CheatEventStream(_writer, log: null, nowProvider: null);
        }

        public void Dispose()
        {
            try { _acc?.Dispose(); } catch { /* ignore */ }
            try { _mmf?.Dispose(); } catch { /* ignore */ }
        }

        // ---- helpers --------------------------------------------------------

        /// <summary>
        /// 把 ring 里所有事件帧按 JSON 文本读出,并校验统一头(kind=2 / corrId=0)。
        /// 测试不关心节流闸门,因此事件流构造时未绕开默认 16ms 节流的 PushBatchProgress
        /// 测试都会显式加入虚拟时钟或在 Push 前后推进时间。
        /// </summary>
        private List<string> DrainEvents()
        {
            var jsons = new List<string>();
            while (_reader.TryDequeue(out var frame))
            {
                uint kind = BitConverter.ToUInt32(frame, 4);
                uint corr = BitConverter.ToUInt32(frame, 8);
                Assert.Equal(CheatRequest.KindEvent, kind);
                Assert.Equal(0u, corr);
                int bodyLen = frame.Length - CheatControlConstants.FrameHeaderSize;
                jsons.Add(Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen));
            }
            return jsons;
        }

        /// <summary>
        /// 构造一个不做节流的事件流(每次都让 nowProvider 时间戳自动跨过 16ms 阈值)。
        /// 简单做法:每次调用都返回上次时间戳 + 100。
        /// </summary>
        private CheatEventStream UnthrottledEvents(CheatSharedSegment segment = null)
        {
            long t = 0;
            return new CheatEventStream(_writer, log: null,
                nowProvider: () => { t += 100; return t; }, segment: segment);
        }

        /// <summary>简单的 step 迭代器:从 1 到 total,每次 yield 当前序号。</summary>
        private static IEnumerator<int> Range(int total)
        {
            for (int i = 1; i <= total; i++) yield return i;
        }

        // ---- 基础契约 -------------------------------------------------------

        [Fact]
        public void Submit_NullOp_ThrowsArgumentNullException()
        {
            var runner = new BatchOperationRunner();
            Assert.Throws<ArgumentNullException>(() => runner.Submit(null));
        }

        [Fact]
        public void Submit_ReturnsOkWithBatchIdAndPushesInitialZeroProgress()
        {
            var runner = new BatchOperationRunner();
            var events = UnthrottledEvents();
            runner.Configure(events);

            var op = new BatchOperation("submit-1", "测试批次", Range(5), total: 5);
            var resp = runner.Submit(op);

            Assert.True(resp.IsOk);
            Assert.NotNull(resp.Data);
            // CheatResponse.Data 由 CheatResponse.Ok(data) 直接持有,这里它是 IDictionary。
            var data = (IDictionary<string, object>)resp.Data;
            Assert.Equal("submit-1", data["batchId"]);

            // Submit 完成后应立刻有一帧 0% 进度。
            var jsons = DrainEvents();
            Assert.Single(jsons);
            Assert.Contains("\"id\":\"submit-1\"", jsons[0]);
            Assert.Contains("\"percent\":0", jsons[0]);
            Assert.Contains("\"current\":0", jsons[0]);
            Assert.Contains("\"total\":5", jsons[0]);
            Assert.Equal(1, runner.PendingCount);
        }

        [Fact]
        public void Submit_WhenDispatcherQueueAboveThreshold_ReturnsBusy()
        {
            var runner = new BatchOperationRunner();
            // 注入一个 stub 模拟 MainThreadDispatcher.PendingCount > BusyThreshold(默认 200)。
            runner.Configure(events: null, segment: null, log: null,
                pendingCounter: () => 201);

            var op = new BatchOperation("busy-1", "busy", Range(5), total: 5);
            var resp = runner.Submit(op);

            Assert.False(resp.IsOk);
            Assert.Equal("BUSY", resp.ErrorCode);
            Assert.Equal(0, runner.PendingCount);
        }

        [Fact]
        public void Submit_AtThresholdButNotAbove_StillSucceeds()
        {
            var runner = new BatchOperationRunner();
            // 阈值是"严格大于",所以等于 200 仍允许 Submit。
            runner.Configure(events: null, segment: null, log: null,
                pendingCounter: () => 200);

            var op = new BatchOperation("edge-1", "edge", Range(1), total: 1);
            var resp = runner.Submit(op);
            Assert.True(resp.IsOk);
        }

        // ---- Tick 推进 -----------------------------------------------------

        [Fact]
        public void Tick_AdvancesAtMostStepsPerTickAndReportsProgress()
        {
            var runner = new BatchOperationRunner();
            var events = UnthrottledEvents();
            runner.Configure(events);
            runner.StepsPerTick = 5;

            var op = new BatchOperation("tick-1", "tick", Range(12), total: 12);
            runner.Submit(op);
            DrainEvents(); // 吞掉初始 0% 帧,后面的断言只看 Tick 推送。

            runner.Tick();
            var jsons = DrainEvents();
            Assert.Single(jsons);
            // 5/12 ≈ 41%
            Assert.Contains("\"current\":5", jsons[0]);
            Assert.Contains("\"percent\":41", jsons[0]);
            Assert.DoesNotContain("\"percent\":100", jsons[0]);

            runner.Tick();
            jsons = DrainEvents();
            Assert.Single(jsons);
            Assert.Contains("\"current\":10", jsons[0]);
            Assert.Contains("\"percent\":83", jsons[0]);

            runner.Tick();
            jsons = DrainEvents();
            // 第三帧只推进 2 步就完成,完成态 percent 强制 100。
            Assert.Single(jsons);
            Assert.Contains("\"current\":12", jsons[0]);
            Assert.Contains("\"percent\":100", jsons[0]);

            // 完成后 PendingCount 归零,再调 Tick 不再推送。
            Assert.Equal(0, runner.PendingCount);
            runner.Tick();
            Assert.Empty(DrainEvents());
        }

        [Fact]
        public void Tick_WithNoActiveBatch_IsNoOp()
        {
            var runner = new BatchOperationRunner();
            runner.Configure(UnthrottledEvents());
            runner.Tick();
            Assert.Empty(DrainEvents());
        }

        [Fact]
        public void Tick_TotalZero_KeepsPercentAtZeroUntilFinished()
        {
            // 未知总量场景:percent 在运行中应稳定为 0,完成时跳到 100。
            var runner = new BatchOperationRunner();
            runner.Configure(UnthrottledEvents());
            runner.StepsPerTick = 2;

            var op = new BatchOperation("zero-1", "未知量", Range(3), total: 0);
            runner.Submit(op);
            DrainEvents();

            runner.Tick();
            var first = DrainEvents();
            Assert.Single(first);
            Assert.Contains("\"current\":2", first[0]);
            Assert.Contains("\"percent\":0", first[0]);

            runner.Tick();
            var second = DrainEvents();
            Assert.Single(second);
            Assert.Contains("\"current\":3", second[0]);
            Assert.Contains("\"percent\":100", second[0]);
        }

        // ---- 取消语义 -------------------------------------------------------

        [Fact]
        public void Cancel_OnActiveBatch_StopsFurtherProgress()
        {
            var runner = new BatchOperationRunner();
            runner.Configure(UnthrottledEvents());
            runner.StepsPerTick = 3;

            var op = new BatchOperation("cancel-1", "可取消", Range(10), total: 10);
            runner.Submit(op);
            DrainEvents();

            runner.Tick();
            DrainEvents(); // 3/10
            Assert.True(runner.Cancel("cancel-1"));

            runner.Tick();
            var jsons = DrainEvents();
            // Cancel 设置 flag,本次 Tick 进入循环前 cancelled=true,直接进清场分支:
            // - 不会再推进任何 step;
            // - 推送一次"取消"进度(percent=ComputePercent(3,10,false)=30);
            // - PendingCount 归零。
            Assert.Single(jsons);
            Assert.Contains("\"current\":3", jsons[0]);
            Assert.Contains("\"percent\":30", jsons[0]);
            Assert.Equal(0, runner.PendingCount);

            runner.Tick();
            Assert.Empty(DrainEvents());
        }

        [Fact]
        public void Cancel_OnNonCancellableBatch_ReturnsFalse()
        {
            var runner = new BatchOperationRunner();
            runner.Configure(UnthrottledEvents());
            var op = new BatchOperation("locked-1", "不可取消", Range(3), total: 3, cancellable: false);
            runner.Submit(op);
            Assert.False(runner.Cancel("locked-1"));
        }

        [Fact]
        public void Cancel_OnUnknownBatchId_ReturnsFalse()
        {
            var runner = new BatchOperationRunner();
            runner.Configure(UnthrottledEvents());
            Assert.False(runner.Cancel(null));
            Assert.False(runner.Cancel(string.Empty));
            Assert.False(runner.Cancel("does-not-exist"));
        }

        [Fact]
        public void Cancel_OnQueuedBatch_DropsItOnNextTick()
        {
            var runner = new BatchOperationRunner();
            runner.Configure(UnthrottledEvents());
            runner.StepsPerTick = 100;

            var first = new BatchOperation("first", "first", Range(2), total: 2);
            var second = new BatchOperation("second", "second", Range(3), total: 3);
            runner.Submit(first);
            runner.Submit(second);
            DrainEvents(); // 吞掉两个初始 0% 帧

            // 在 first 还没跑之前先取消 second:它仍在队列中。
            Assert.True(runner.Cancel("second"));

            runner.Tick();
            // 第一次 Tick 跑 first(2 步全部跑完),并发出一次完成事件;second 还没轮到。
            var jsonsFirst = DrainEvents();
            Assert.Single(jsonsFirst);
            Assert.Contains("\"id\":\"first\"", jsonsFirst[0]);
            Assert.Contains("\"percent\":100", jsonsFirst[0]);
            // first 完成后 _current 归 null;但队列里仍有被标记 cancelled 的 second。
            Assert.Equal(1, runner.PendingCount);

            runner.Tick();
            // 第二次 Tick 从队列拿 second,因 CancelRequested=true 直接 EmitCancel + 丢弃。
            var jsonsSecond = DrainEvents();
            Assert.Single(jsonsSecond);
            Assert.Contains("\"id\":\"second\"", jsonsSecond[0]);
            Assert.Contains("\"current\":0", jsonsSecond[0]);
            Assert.Equal(0, runner.PendingCount);
        }

        // ---- 共享段联动 -----------------------------------------------------

        [Fact]
        public void Submit_AndComplete_FlipsSegmentBatchInProgress()
        {
            string segName = "JinguCheatTest_Batch_" + Guid.NewGuid().ToString("N");
            using (var segment = new CheatSharedSegment(segName, CheatControlConstants.TotalSize))
            {
                var runner = new BatchOperationRunner();
                runner.Configure(UnthrottledEvents(segment), segment);
                runner.StepsPerTick = 5;

                Assert.False(segment.BatchInProgress);

                var op = new BatchOperation("seg-1", "seg", Range(3), total: 3);
                runner.Submit(op);
                Assert.True(segment.BatchInProgress);

                runner.Tick();
                // 跑完 3 步,_current 归 null,共享段 BatchInProgress 应该被写回 false,percent 归 0。
                Assert.False(segment.BatchInProgress);
                Assert.Equal(0, segment.BatchPercent);
            }
        }

        [Fact]
        public void Tick_UpdatesSegmentBatchPercent()
        {
            string segName = "JinguCheatTest_Batch_" + Guid.NewGuid().ToString("N");
            using (var segment = new CheatSharedSegment(segName, CheatControlConstants.TotalSize))
            {
                var runner = new BatchOperationRunner();
                runner.Configure(UnthrottledEvents(segment), segment);
                runner.StepsPerTick = 5;

                var op = new BatchOperation("seg-2", "seg", Range(20), total: 20);
                runner.Submit(op);

                runner.Tick();
                // 5/20 = 25%,运行中 BatchInProgress 仍为 true。
                Assert.True(segment.BatchInProgress);
                Assert.Equal(25, segment.BatchPercent);
            }
        }

        [Fact]
        public void Tick_HonorsUiTriggeredCancelViaSegment()
        {
            string segName = "JinguCheatTest_Batch_" + Guid.NewGuid().ToString("N");
            using (var segment = new CheatSharedSegment(segName, CheatControlConstants.TotalSize))
            {
                var runner = new BatchOperationRunner();
                runner.Configure(UnthrottledEvents(segment), segment);
                runner.StepsPerTick = 2;

                var op = new BatchOperation("ui-cancel", "ui-cancel", Range(10), total: 10);
                runner.Submit(op);
                DrainEvents();

                runner.Tick(); // 推进 2 步
                DrainEvents();

                // 模拟 UI 写入 BatchCancelRequested = true。
                segment.BatchCancelRequested = true;
                runner.Tick();
                // runner 应该清掉 BatchCancelRequested 标志位,并把当前批次取消。
                Assert.False(segment.BatchCancelRequested);
                Assert.False(segment.BatchInProgress);
                Assert.Equal(0, runner.PendingCount);
            }
        }

        // ---- 异常隔离 -------------------------------------------------------

        [Fact]
        public void Tick_StepsThrowsException_TerminatesBatchAsCancelled()
        {
            var runner = new BatchOperationRunner();
            runner.Configure(UnthrottledEvents());
            runner.StepsPerTick = 10;

            var op = new BatchOperation("throw-1", "异常批次", ThrowingSteps(after: 2, total: 5), total: 5);
            runner.Submit(op);
            DrainEvents();

            // 不应让异常逃逸到调用方。
            runner.Tick();

            // 推送了一次进度后批次终止;PendingCount 归零。
            var jsons = DrainEvents();
            Assert.Single(jsons);
            Assert.Contains("\"id\":\"throw-1\"", jsons[0]);
            Assert.Contains("\"current\":2", jsons[0]);
            Assert.Equal(0, runner.PendingCount);
        }

        private static IEnumerator<int> ThrowingSteps(int after, int total)
        {
            for (int i = 1; i <= total; i++)
            {
                if (i > after) throw new InvalidOperationException("test failure");
                yield return i;
            }
        }

        // ---- 配置项约束 -----------------------------------------------------

        [Fact]
        public void StepsPerTick_BelowOne_ClampsToOne()
        {
            var runner = new BatchOperationRunner();
            runner.StepsPerTick = 0;
            Assert.Equal(1, runner.StepsPerTick);
            runner.StepsPerTick = -10;
            Assert.Equal(1, runner.StepsPerTick);
        }

        [Fact]
        public void BusyThreshold_BelowZero_ClampsToZero()
        {
            var runner = new BatchOperationRunner();
            runner.BusyThreshold = -5;
            Assert.Equal(0, runner.BusyThreshold);
        }
    }
}
