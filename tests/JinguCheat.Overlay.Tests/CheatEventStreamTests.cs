using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// CheatEventStream 单元测试。详见 design.md §9.3 / §9.4，及 tasks.md 4.4。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="CheatIpcServerTests"/> 同样的策略：用一段进程内匿名 MMF + mini ring
    /// 避免命名段污染；用注入的虚拟时钟（<see cref="ClockStub"/>）让节流闸门测试无须真实 sleep。
    /// 断言层面只看 JSON 文本（与 IPC server 测试风格一致），避免反射进 internal MiniJson。
    /// </remarks>
    public sealed class CheatEventStreamTests : IDisposable
    {
        private const long RingOffset = 0;
        private const uint Capacity = 4096;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly RingBufferReader _reader;
        private readonly RingBufferWriter _writer;

        public CheatEventStreamTests()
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

        // ---- helpers --------------------------------------------------------

        /// <summary>可手动推进的虚拟时钟，避免真实 sleep。</summary>
        private sealed class ClockStub
        {
            public long NowMs { get; set; }
            public long Read() => NowMs;
            public void Advance(long ms) { NowMs += ms; }
        }

        /// <summary>
        /// 从事件 ring 取下一帧并校验统一头：kind=2、correlationId=0、length 与 frame.Length 一致。
        /// 返回 UTF-8 解码后的 JSON 文本。
        /// </summary>
        private string DequeueEventJson()
        {
            Assert.True(_reader.TryDequeue(out var frame), "期望事件 ring 中有一帧");
            uint length = BitConverter.ToUInt32(frame, 0);
            uint kind = BitConverter.ToUInt32(frame, 4);
            uint corrId = BitConverter.ToUInt32(frame, 8);

            // §9.3：事件帧 kind=2，correlationId 固定 0。
            Assert.Equal(CheatRequest.KindEvent, kind);
            Assert.Equal(0u, corrId);
            Assert.Equal((uint)frame.Length, length);

            int bodyLen = (int)(length - CheatControlConstants.FrameHeaderSize);
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }

        // ---- 基本推送 -------------------------------------------------------

        [Fact]
        public void Constructor_NullWriter_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => new CheatEventStream(null));
        }

        [Fact]
        public void Push_EmptyTopic_ReturnsFalseAndPushesNothing()
        {
            var stream = new CheatEventStream(_writer);
            Assert.False(stream.Push(null, new Dictionary<string, object>()));
            Assert.False(stream.Push(string.Empty, new Dictionary<string, object>()));
            Assert.False(_reader.TryDequeue(out _));
        }

        [Fact]
        public void Push_WritesEventFrame_KindIs2AndCorrelationIdIs0()
        {
            var stream = new CheatEventStream(_writer);

            var payload = new Dictionary<string, object> { { "msg", "hi" }, { "code", 42L } };
            // -1 强制不节流，便于测试单次写入。
            Assert.True(stream.Push("custom-topic", payload, minIntervalMs: -1));

            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"custom-topic\"", json);
            Assert.Contains("\"payload\":{", json);
            Assert.Contains("\"msg\":\"hi\"", json);
            Assert.Contains("\"code\":42", json);
        }

        [Fact]
        public void PushToast_SerializesLevelAsLowercaseAndCarriesText()
        {
            var stream = new CheatEventStream(_writer);
            Assert.True(stream.PushToast("加载完成", ToastLevel.Info));

            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicToast + "\"", json);
            Assert.Contains("\"level\":\"info\"", json);
            Assert.Contains("\"text\":\"加载完成\"", json);
        }

        [Fact]
        public void PushBanner_AllLevels_MapToLowercaseStrings()
        {
            var stream = new CheatEventStream(_writer);

            // 三个 level 全推一次，依次取出验证；Banner 没有默认节流，立即可读。
            Assert.True(stream.PushBanner("a", BannerLevel.Info));
            Assert.True(stream.PushBanner("b", BannerLevel.Warning));
            Assert.True(stream.PushBanner("c", BannerLevel.Error));

            string j1 = DequeueEventJson();
            string j2 = DequeueEventJson();
            string j3 = DequeueEventJson();

            Assert.Contains("\"level\":\"info\"", j1);
            Assert.Contains("\"text\":\"a\"", j1);
            Assert.Contains("\"level\":\"warning\"", j2);
            Assert.Contains("\"level\":\"error\"", j3);
        }

        [Fact]
        public void PushSessionChanged_FromAndTo_AreEnumNameStrings()
        {
            var stream = new CheatEventStream(_writer);
            Assert.True(stream.PushSessionChanged(SessionState.Field, SessionState.Combat));

            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicSessionChanged + "\"", json);
            Assert.Contains("\"from\":\"Field\"", json);
            Assert.Contains("\"to\":\"Combat\"", json);
        }

        [Fact]
        public void PushBatchProgress_ContainsIdPercentCurrentTotal()
        {
            // batch-progress 默认节流 16ms；首帧不会被节流命中。
            var clock = new ClockStub { NowMs = 1000 };
            var stream = new CheatEventStream(_writer, log: null, nowProvider: clock.Read);

            Assert.True(stream.PushBatchProgress("give-all", percent: 47, current: 234, total: 500));
            string json = DequeueEventJson();
            Assert.Contains("\"id\":\"give-all\"", json);
            Assert.Contains("\"percent\":47", json);
            Assert.Contains("\"current\":234", json);
            Assert.Contains("\"total\":500", json);
        }

        // ---- 节流（design.md §9.4） ----------------------------------------

        [Fact]
        public void Push_WithDefaultThrottle_DropsSecondCallWithinWindow()
        {
            var clock = new ClockStub { NowMs = 0 };
            var stream = new CheatEventStream(_writer, log: null, nowProvider: clock.Read);

            // live-watch 默认 200ms。
            Assert.True(stream.Push(CheatEventStream.TopicLiveWatch, new Dictionary<string, object> { { "n", 1L } }));
            clock.Advance(100); // 100ms < 200ms，节流命中。
            Assert.False(stream.Push(CheatEventStream.TopicLiveWatch, new Dictionary<string, object> { { "n", 2L } }));

            // ring 中应只有一帧，且是第一次推的 n=1。
            string json = DequeueEventJson();
            Assert.Contains("\"n\":1", json);
            Assert.DoesNotContain("\"n\":2", json);
            Assert.False(_reader.TryDequeue(out _));
        }

        [Fact]
        public void Push_AfterIntervalElapsed_PassesThrough()
        {
            var clock = new ClockStub { NowMs = 0 };
            var stream = new CheatEventStream(_writer, log: null, nowProvider: clock.Read);

            Assert.True(stream.Push(CheatEventStream.TopicCombatTick, new Dictionary<string, object> { { "i", 1L } }));
            clock.Advance(199);
            Assert.False(stream.Push(CheatEventStream.TopicCombatTick, new Dictionary<string, object> { { "i", 2L } }));
            clock.Advance(1); // 累计 200ms：恰好达到默认阈值，应放行。
            Assert.True(stream.Push(CheatEventStream.TopicCombatTick, new Dictionary<string, object> { { "i", 3L } }));

            string j1 = DequeueEventJson();
            string j2 = DequeueEventJson();
            Assert.False(_reader.TryDequeue(out _));
            Assert.Contains("\"i\":1", j1);
            Assert.Contains("\"i\":3", j2);
        }

        [Fact]
        public void Push_DifferentTopics_ThrottleIndependently()
        {
            var clock = new ClockStub { NowMs = 0 };
            var stream = new CheatEventStream(_writer, log: null, nowProvider: clock.Read);

            // 同一时刻推 live-watch 与 combat-tick：两 topic 各自的窗口互不干扰。
            Assert.True(stream.Push(CheatEventStream.TopicLiveWatch, new Dictionary<string, object> { { "k", "lw" } }));
            Assert.True(stream.Push(CheatEventStream.TopicCombatTick, new Dictionary<string, object> { { "k", "ct" } }));

            // 双方再立刻推一次，都该被节流命中。
            Assert.False(stream.Push(CheatEventStream.TopicLiveWatch, new Dictionary<string, object> { { "k", "lw2" } }));
            Assert.False(stream.Push(CheatEventStream.TopicCombatTick, new Dictionary<string, object> { { "k", "ct2" } }));

            string j1 = DequeueEventJson();
            string j2 = DequeueEventJson();
            Assert.False(_reader.TryDequeue(out _));
            Assert.Contains("\"k\":\"lw\"", j1);
            Assert.Contains("\"k\":\"ct\"", j2);
        }

        [Fact]
        public void Push_NegativeMinInterval_BypassesDefaultThrottle()
        {
            // 即使 topic 在默认表里，调用方传 -1 也强制不节流——便于在测试 / 集成场景下
            // 一次性发 N 帧验证。
            var clock = new ClockStub { NowMs = 0 };
            var stream = new CheatEventStream(_writer, log: null, nowProvider: clock.Read);

            for (int i = 0; i < 5; i++)
            {
                Assert.True(stream.Push(CheatEventStream.TopicBatchProgress,
                    new Dictionary<string, object> { { "i", (long)i } },
                    minIntervalMs: -1));
            }

            for (int i = 0; i < 5; i++)
            {
                string json = DequeueEventJson();
                Assert.Contains("\"i\":" + i, json);
            }
            Assert.False(_reader.TryDequeue(out _));
        }

        [Fact]
        public void Push_ExplicitMinInterval_OverridesDefaultTable()
        {
            // toast 默认不在节流表内；显式传 100ms 后第二次应被丢弃。
            var clock = new ClockStub { NowMs = 0 };
            var stream = new CheatEventStream(_writer, log: null, nowProvider: clock.Read);

            Assert.True(stream.Push(CheatEventStream.TopicToast,
                new Dictionary<string, object> { { "level", "info" }, { "text", "1" } }, minIntervalMs: 100));
            clock.Advance(50);
            Assert.False(stream.Push(CheatEventStream.TopicToast,
                new Dictionary<string, object> { { "level", "info" }, { "text", "2" } }, minIntervalMs: 100));
            clock.Advance(50); // 累计 100ms，刚到阈值。
            Assert.True(stream.Push(CheatEventStream.TopicToast,
                new Dictionary<string, object> { { "level", "info" }, { "text", "3" } }, minIntervalMs: 100));

            string j1 = DequeueEventJson();
            string j2 = DequeueEventJson();
            Assert.False(_reader.TryDequeue(out _));
            Assert.Contains("\"text\":\"1\"", j1);
            Assert.Contains("\"text\":\"3\"", j2);
        }

        // ---- 容量耗尽 -------------------------------------------------------

        [Fact]
        public void Push_WhenRingFull_ReturnsFalseInsteadOfThrowing()
        {
            // 用一个 256B 的迷你 ring 制造满 ring 的场景。
            const long miniRingOffset = 0;
            const uint miniCapacity = 256;
            const long miniTotal = CheatControlConstants.RingHeaderSize + miniCapacity;

            using (var mmf = MemoryMappedFile.CreateNew(null, miniTotal))
            using (var acc = mmf.CreateViewAccessor(0, miniTotal, MemoryMappedFileAccess.ReadWrite))
            {
                RingBufferLayout.WriteHeader(acc, miniRingOffset, miniCapacity);
                var miniWriter = new RingBufferWriter(acc, miniRingOffset, miniCapacity);
                var stream = new CheatEventStream(miniWriter);

                // toast 帧 ≈ 60+ 字节，一直推到 ring 装不下为止。
                bool everFalse = false;
                for (int i = 0; i < 20; i++)
                {
                    if (!stream.PushToast("padding-" + i, ToastLevel.Info))
                    {
                        everFalse = true;
                        break;
                    }
                }
                Assert.True(everFalse, "迷你 ring 应在若干帧后耗尽容量并返回 false");
            }
        }

        // ---- 时钟独立性 -----------------------------------------------------

        [Fact]
        public void Push_DefaultClock_DoesNotThrowWhenNoProviderSupplied()
        {
            // 不注入时钟时使用进程级 Stopwatch，应该正常工作。
            var stream = new CheatEventStream(_writer);
            Assert.True(stream.PushToast("default-clock", ToastLevel.Warning));
            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicToast + "\"", json);
        }

        // ---- 紧急关闭（R24.7，任务 4.5） -----------------------------------

        [Fact]
        public void SetEmergencyFlag_WritesSegmentHeaderAndIsReversible()
        {
            // 构造真实共享段，验证 SetEmergencyFlag 能把头部 emergencyDisable
            // 字段写到 1，再调一次 false 能复位回 0。
            string segName = "JinguCheatTest_EvtStream_" + Guid.NewGuid().ToString("N");
            using (var segment = new CheatSharedSegment(segName, CheatControlConstants.TotalSize))
            {
                var stream = new CheatEventStream(_writer, log: null, nowProvider: null, segment: segment);

                Assert.False(segment.EmergencyFlag);

                stream.SetEmergencyFlag(true);
                Assert.True(segment.EmergencyFlag);
                Assert.Equal(1u, segment.Accessor.ReadUInt32(CheatControlConstants.Offset_EmergencyDisable));

                stream.SetEmergencyFlag(false);
                Assert.False(segment.EmergencyFlag);
                Assert.Equal(0u, segment.Accessor.ReadUInt32(CheatControlConstants.Offset_EmergencyDisable));
            }
        }

        [Fact]
        public void SetEmergencyFlag_DoesNotPushBannerOrToast()
        {
            // R24.7 的横幅文案由 EmergencyDisable.Trigger() 自身按统一编排发出，
            // SetEmergencyFlag 只负责写共享段标志位，避免双方各推一次造成 UI 闪烁。
            string segName = "JinguCheatTest_EvtStream_" + Guid.NewGuid().ToString("N");
            using (var segment = new CheatSharedSegment(segName, CheatControlConstants.TotalSize))
            {
                var stream = new CheatEventStream(_writer, log: null, nowProvider: null, segment: segment);
                stream.SetEmergencyFlag(true);
                Assert.False(_reader.TryDequeue(out _),
                    "SetEmergencyFlag 不应顺带推送任何事件帧");
            }
        }

        [Fact]
        public void SetEmergencyFlag_NoSegmentInjected_IsNoOp()
        {
            // 默认构造（不注入共享段）时调用 SetEmergencyFlag 不应抛异常，
            // 也不应推送任何事件帧——单元测试常用此姿势构造本类。
            var stream = new CheatEventStream(_writer);
            stream.SetEmergencyFlag(true);
            stream.SetEmergencyFlag(false);
            Assert.False(_reader.TryDequeue(out _));
        }
    }
}
