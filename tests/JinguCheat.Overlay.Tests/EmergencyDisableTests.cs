using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// EmergencyDisable 单元测试。覆盖 tasks.md 7.2 与 R24.7 的全部契约:
    /// <list type="bullet">
    /// <item><description>Trigger 顺序对所有模块调 Revert,单模块抛异常不影响其他模块。</description></item>
    /// <item><description>Trigger 后 <see cref="CheatSharedSegment.EmergencyFlag"/> = true。</description></item>
    /// <item><description>Trigger 推送 Banner(Warning) 到事件流。</description></item>
    /// <item><description>Reset 清标志位并推送 Banner(Info)。</description></item>
    /// <item><description>22 个 fake 模块串行 Revert 性能预算 &lt; 50ms。</description></item>
    /// <item><description>事件流 / 共享段缺失时不抛异常(软失败)。</description></item>
    /// </list>
    /// </summary>
    public sealed class EmergencyDisableTests : IDisposable
    {
        // 进程内匿名 MMF + mini ring,与 BatchOperationRunnerTests / CheatEventStreamTests 同款 setup。
        private const long RingOffset = 0;
        private const uint Capacity = 16384;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly RingBufferReader _reader;
        private readonly RingBufferWriter _writer;

        public EmergencyDisableTests()
        {
            _mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            _acc = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_acc, RingOffset, Capacity);
            _reader = new RingBufferReader(_acc, RingOffset, Capacity);
            _writer = new RingBufferWriter(_acc, RingOffset, Capacity);
        }

        public void Dispose()
        {
            try { _acc?.Dispose(); } catch { /* ignore */ }
            try { _mmf?.Dispose(); } catch { /* ignore */ }
        }

        // ---- 共享段夹具(命名段唯一化,避免不同测试实例互相污染) ---------

        private CheatSharedSegment NewSegment()
        {
            return new CheatSharedSegment(
                segmentName: "JinguCheatTest_Emergency_" + Guid.NewGuid().ToString("N"),
                capacity: CheatControlConstants.TotalSize);
        }

        // ---- 事件流读取 ----------------------------------------------------

        private List<string> DrainEventJsons()
        {
            var jsons = new List<string>();
            while (_reader.TryDequeue(out var frame))
            {
                int bodyLen = frame.Length - CheatControlConstants.FrameHeaderSize;
                jsons.Add(Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen));
            }
            return jsons;
        }

        // ---- Fake 模块 ----------------------------------------------------

        /// <summary>
        /// 仅记录 Revert 调用顺序的 fake 模块。CheatModuleBase 的 Revert 在 _snapshotTaken 为 false 时短路,
        /// 这里直接实现 ICheatModule,绕过基类状态机以便精确观察"调用即记录"。
        /// </summary>
        private sealed class FakeModule : ICheatModule
        {
            private readonly string _id;
            private readonly Action<FakeModule> _onRevert;
            public int RevertCount;
            public FakeModule(string id, Action<FakeModule> onRevert = null)
            {
                _id = id;
                _onRevert = onRevert;
            }

            public string Id => _id;
            public string DisplayName => _id;
            public SessionMask AvailableIn => SessionMask.All;
            public SessionMask ReadOnlyIn => SessionMask.None;
            public int TickIntervalMs => 0;
            public IReadOnlyList<string> RequiredSymbols => Array.Empty<string>();
            public void OnRegister(CheatContext ctx) { }
            public void OnSessionEnter(SessionState state) { }
            public void OnSessionExit(SessionState state) { }
            public void Tick(long nowMs) { }
            public void Revert()
            {
                RevertCount++;
                _onRevert?.Invoke(this);
            }
            public HealthReport GetHealth() => new HealthReport(_id, 0, 0, Array.Empty<string>());
            public CheatResponse Handle(CheatRequest req) => CheatResponse.Ok();
            public string Snapshot() => null;
            public void Restore(string state) { }
        }

        // ---- 基本契约 ------------------------------------------------------

        [Fact]
        public void Constructor_NullProvider_Throws()
        {
            Assert.Throws<ArgumentNullException>(() =>
                new EmergencyDisable(null, events: null, segment: null, log: null));
        }

        [Fact]
        public void Trigger_CallsRevertOnAllModulesInOrder()
        {
            var order = new List<string>();
            var modules = new List<ICheatModule>
            {
                new FakeModule("m1", m => order.Add(m.Id)),
                new FakeModule("m2", m => order.Add(m.Id)),
                new FakeModule("m3", m => order.Add(m.Id)),
            };
            var emergency = new EmergencyDisable(() => modules, events: null, segment: null);

            emergency.Trigger();

            Assert.Equal(new[] { "m1", "m2", "m3" }, order);
            Assert.All(modules, m => Assert.Equal(1, ((FakeModule)m).RevertCount));
        }

        [Fact]
        public void Trigger_OneModuleThrows_OthersStillRevert()
        {
            var order = new List<string>();
            var modules = new List<ICheatModule>
            {
                new FakeModule("m1", m => order.Add(m.Id)),
                // m2 抛异常:不应阻断 m3 的 Revert
                new FakeModule("m2", _ => throw new InvalidOperationException("boom")),
                new FakeModule("m3", m => order.Add(m.Id)),
            };
            var emergency = new EmergencyDisable(() => modules, events: null, segment: null);

            emergency.Trigger();   // 不应抛

            Assert.Equal(new[] { "m1", "m3" }, order);
            Assert.Equal(1, ((FakeModule)modules[0]).RevertCount);
            Assert.Equal(1, ((FakeModule)modules[1]).RevertCount); // 抛异常前已记一次
            Assert.Equal(1, ((FakeModule)modules[2]).RevertCount);
        }

        [Fact]
        public void Trigger_AllModulesThrow_DoesNotPropagateAndStillSetsFlag()
        {
            var modules = new List<ICheatModule>
            {
                new FakeModule("m1", _ => throw new Exception("e1")),
                new FakeModule("m2", _ => throw new Exception("e2")),
            };
            using (var segment = NewSegment())
            {
                var emergency = new EmergencyDisable(() => modules, events: null, segment: segment);
                emergency.Trigger();   // 不应抛
                Assert.True(segment.EmergencyFlag);
            }
        }

        [Fact]
        public void Trigger_NullModulesProvider_ResultIsNoop()
        {
            using (var segment = NewSegment())
            {
                var emergency = new EmergencyDisable(() => null, events: null, segment: segment);
                emergency.Trigger();   // 不应抛
                Assert.True(segment.EmergencyFlag);
            }
        }

        [Fact]
        public void Trigger_SkipsNullModuleEntries()
        {
            var ok = new FakeModule("ok");
            var modules = new List<ICheatModule> { null, ok, null };
            var emergency = new EmergencyDisable(() => modules, events: null, segment: null);

            emergency.Trigger();

            Assert.Equal(1, ok.RevertCount);
        }

        // ---- 共享段联动 ---------------------------------------------------

        [Fact]
        public void Trigger_SetsEmergencyFlagOnSegment()
        {
            using (var segment = NewSegment())
            {
                var emergency = new EmergencyDisable(() => Array.Empty<ICheatModule>(), events: null, segment: segment);
                Assert.False(segment.EmergencyFlag);

                emergency.Trigger();

                Assert.True(segment.EmergencyFlag);
            }
        }

        [Fact]
        public void Reset_ClearsEmergencyFlagOnSegment()
        {
            using (var segment = NewSegment())
            {
                segment.EmergencyFlag = true;
                var emergency = new EmergencyDisable(() => Array.Empty<ICheatModule>(), events: null, segment: segment);

                emergency.Reset();

                Assert.False(segment.EmergencyFlag);
            }
        }

        [Fact]
        public void Trigger_PrefersEventStreamFlagOverSegment_AndEventStreamPropagatesToOwnSegment()
        {
            using (var segment = NewSegment())
            {
                // 事件流持有 segment:SetEmergencyFlag 内部会写到 segment。
                var events = new CheatEventStream(_writer, log: null, nowProvider: null, segment: segment);
                // 这里 EmergencyDisable 不再单独传 segment,验证 events 路径生效。
                var emergency = new EmergencyDisable(() => Array.Empty<ICheatModule>(), events: events, segment: null);

                emergency.Trigger();

                Assert.True(segment.EmergencyFlag);
            }
        }

        // ---- 事件流(横幅)联动 ---------------------------------------

        [Fact]
        public void Trigger_PushesWarningBanner()
        {
            var events = new CheatEventStream(_writer);
            var emergency = new EmergencyDisable(() => Array.Empty<ICheatModule>(), events: events, segment: null);

            emergency.Trigger();

            var jsons = DrainEventJsons();
            Assert.Single(jsons);
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicBanner + "\"", jsons[0]);
            Assert.Contains("\"level\":\"warning\"", jsons[0]);
            Assert.Contains(EmergencyDisable.TriggerBannerText, jsons[0]);
        }

        [Fact]
        public void Reset_PushesInfoBanner()
        {
            var events = new CheatEventStream(_writer);
            var emergency = new EmergencyDisable(() => Array.Empty<ICheatModule>(), events: events, segment: null);

            emergency.Reset();

            var jsons = DrainEventJsons();
            Assert.Single(jsons);
            Assert.Contains("\"level\":\"info\"", jsons[0]);
            Assert.Contains(EmergencyDisable.ResetBannerText, jsons[0]);
        }

        [Fact]
        public void Trigger_NullEvents_DoesNotThrow()
        {
            var emergency = new EmergencyDisable(() => Array.Empty<ICheatModule>(), events: null, segment: null);
            // 既无事件流也无共享段:全软失败,不应抛。
            emergency.Trigger();
            emergency.Reset();
        }

        // ---- 性能预算 ------------------------------------------------------

        /// <summary>
        /// 22 个 fake 模块串行 Revert 必须在 50ms 内完成(tasks.md 7.2 设计预算)。
        /// 用 Stopwatch 测量;为消除冷启动抖动,先 warmup 一次,再正式计时。
        /// </summary>
        [Fact]
        public void Trigger_TwentyTwoFakeModules_CompletesUnder50Ms()
        {
            // 22 个 no-op fake 模块,模拟 design.md §5 模块装配清单的 22 项规模。
            var modules = new List<ICheatModule>(22);
            for (int i = 0; i < 22; i++) modules.Add(new FakeModule("m" + i));

            using (var segment = NewSegment())
            {
                var events = new CheatEventStream(_writer);
                var emergency = new EmergencyDisable(() => modules, events: events, segment: segment);

                // warmup:首次调用涉及 JIT、Dictionary 扩容、ring header 写。
                emergency.Trigger();
                emergency.Reset();
                segment.EmergencyFlag = false;
                // 排空 ring 避免 capacity 满影响后续测量。
                while (_reader.TryDequeue(out _)) { }
                foreach (var m in modules) ((FakeModule)m).RevertCount = 0;

                var sw = Stopwatch.StartNew();
                emergency.Trigger();
                sw.Stop();

                Assert.All(modules, m => Assert.Equal(1, ((FakeModule)m).RevertCount));
                Assert.True(segment.EmergencyFlag);
                Assert.True(
                    sw.ElapsedMilliseconds < 50,
                    "22 个 fake 模块串行 Revert 应 < 50ms,实际 " + sw.ElapsedMilliseconds + "ms");
            }
        }
    }
}
