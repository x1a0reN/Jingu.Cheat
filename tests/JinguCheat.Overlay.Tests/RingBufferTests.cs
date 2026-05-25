using System;
using System.IO.MemoryMappedFiles;
using System.Text;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// RingBufferReader / RingBufferWriter 单元测试。
    /// 详见 design.md §9.2，及 tasks.md 4.2。
    /// </summary>
    /// <remarks>
    /// 为了覆盖 wrap-around / 容量耗尽等边界，这里不使用 <see cref="CheatSharedSegment"/> 的
    /// 9MB 真实段（容量太大、跑回卷需要写百万字节才能触发），而是手动新建 small MMF +
    /// <see cref="RingBufferLayout.WriteHeader"/> 初始化一个 256B 容量的 mini ring。
    /// 这种"自助式构造"也保证了测试与生产代码共享同一份头部布局。
    /// </remarks>
    public class RingBufferTests : IDisposable
    {
        // 测试用 mini ring：HeaderOffset = 0，capacity = 256，total = 24 + 256 = 280。
        private const long RingOffset = 0;
        private const uint Capacity = 256;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;

        public RingBufferTests()
        {
            // 不命名（null name）= 进程内匿名段，避免测试间互相干扰。
            _mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            _acc = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_acc, RingOffset, Capacity);
        }

        public void Dispose()
        {
            try { _acc?.Dispose(); } catch { /* ignore */ }
            try { _mmf?.Dispose(); } catch { /* ignore */ }
        }

        // ---- helpers --------------------------------------------------------

        /// <summary>构造一帧合法字节数组：前 16 字节是 CheatFrameHeader（length 字段填正确），后面是 payloadText。</summary>
        private static byte[] BuildFrame(string payloadText, uint correlationId = 0, uint kind = CheatRequest.KindRequest)
        {
            byte[] body = Encoding.UTF8.GetBytes(payloadText ?? string.Empty);
            uint length = (uint)(CheatControlConstants.FrameHeaderSize + body.Length);
            var frame = new byte[length];
            Buffer.BlockCopy(BitConverter.GetBytes(length), 0, frame, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(kind), 0, frame, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(correlationId), 0, frame, 8, 4);
            // reserved at offset 12 默认 0
            Buffer.BlockCopy(body, 0, frame, CheatControlConstants.FrameHeaderSize, body.Length);
            return frame;
        }

        // ---- 基本读写 -------------------------------------------------------

        [Fact]
        public void TryDequeue_OnEmptyRing_ReturnsFalse()
        {
            var reader = new RingBufferReader(_acc, RingOffset, Capacity);
            Assert.False(reader.TryDequeue(out var frame));
            Assert.Null(frame);
        }

        [Fact]
        public void Enqueue_ThenDequeue_RoundTripsBytes()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            var reader = new RingBufferReader(_acc, RingOffset, Capacity);

            byte[] sent = BuildFrame("hello", correlationId: 7);
            Assert.True(writer.Enqueue(sent));

            Assert.True(reader.TryDequeue(out var got));
            Assert.Equal(sent, got);

            // 再次读取应为空
            Assert.False(reader.TryDequeue(out _));
        }

        [Fact]
        public void Enqueue_PreservesFifoOrder()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            var reader = new RingBufferReader(_acc, RingOffset, Capacity);

            byte[] f1 = BuildFrame("frame-1", 1);
            byte[] f2 = BuildFrame("frame-22", 2);
            byte[] f3 = BuildFrame("frame-333", 3);
            Assert.True(writer.Enqueue(f1));
            Assert.True(writer.Enqueue(f2));
            Assert.True(writer.Enqueue(f3));

            Assert.True(reader.TryDequeue(out var g1));
            Assert.True(reader.TryDequeue(out var g2));
            Assert.True(reader.TryDequeue(out var g3));

            Assert.Equal(f1, g1);
            Assert.Equal(f2, g2);
            Assert.Equal(f3, g3);
        }

        // ---- 容量耗尽 -------------------------------------------------------

        [Fact]
        public void Enqueue_WhenInsufficientSpace_ReturnsFalse()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);

            // 256 / 64 = 4 帧正好填满
            byte[] frame = BuildFrame(new string('A', 64 - CheatControlConstants.FrameHeaderSize));
            Assert.Equal(64, frame.Length);

            for (int i = 0; i < 4; i++)
            {
                Assert.True(writer.Enqueue(frame), "第 " + i + " 帧应成功写入");
            }

            // 第 5 帧无空间
            Assert.False(writer.Enqueue(frame));
        }

        [Fact]
        public void Enqueue_AfterDequeue_ReclaimsSpace()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            var reader = new RingBufferReader(_acc, RingOffset, Capacity);

            byte[] frame = BuildFrame(new string('X', 64 - CheatControlConstants.FrameHeaderSize));
            for (int i = 0; i < 4; i++) Assert.True(writer.Enqueue(frame));
            Assert.False(writer.Enqueue(frame));

            // 读出一帧，写端应能再写一帧
            Assert.True(reader.TryDequeue(out _));
            Assert.True(writer.Enqueue(frame));
            Assert.False(writer.Enqueue(frame));
        }

        // ---- 跨边界（wrap-around） ------------------------------------------

        [Fact]
        public void Enqueue_FrameSpanningCapacityBoundary_RoundTrips()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            var reader = new RingBufferReader(_acc, RingOffset, Capacity);

            // 先写 200 字节再读掉，让 writeSeq=readSeq=200，下一帧的物理 offset 起点 200，
            // 一帧 100 字节会占用 [200..256) + [0..44)，正好跨边界。
            byte[] filler = BuildFrame(new string('a', 200 - CheatControlConstants.FrameHeaderSize));
            Assert.Equal(200, filler.Length);
            Assert.True(writer.Enqueue(filler));
            Assert.True(reader.TryDequeue(out _));

            // 100 字节的帧，用可识别的递增 payload 验证跨边界没有错位
            var bodyBuilder = new StringBuilder(100 - CheatControlConstants.FrameHeaderSize);
            for (int i = 0; i < 100 - CheatControlConstants.FrameHeaderSize; i++)
            {
                bodyBuilder.Append((char)('A' + (i % 26)));
            }
            byte[] frame = BuildFrame(bodyBuilder.ToString(), correlationId: 0xCAFEBABE);
            Assert.Equal(100, frame.Length);

            Assert.True(writer.Enqueue(frame));
            Assert.True(reader.TryDequeue(out var got));
            Assert.Equal(frame, got);
        }

        [Fact]
        public void EnqueueDequeue_WrapsMultipleTimes_PreservesAllFrames()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            var reader = new RingBufferReader(_acc, RingOffset, Capacity);

            // 一帧 ~50 字节，循环 100 次（共 ~5000 字节流转，相当于 capacity 的 ~20 倍），
            // 强制触发多次回卷。每次写完立刻读，单生产者单消费者交替。
            for (int i = 0; i < 100; i++)
            {
                byte[] frame = BuildFrame("turn-" + i.ToString("D6"), correlationId: (uint)i);
                Assert.True(writer.Enqueue(frame), "第 " + i + " 帧应成功写入");
                Assert.True(reader.TryDequeue(out var got));
                Assert.Equal(frame, got);
            }

            // 读完后应为空
            Assert.False(reader.TryDequeue(out _));
        }

        [Fact]
        public void Enqueue_ProducesAndConsumesInterleaved_PreservesFifoAcrossWrap()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            var reader = new RingBufferReader(_acc, RingOffset, Capacity);

            // 在 ring 内来回："写 3 → 读 1"循环，让 writeSeq / readSeq 都跨过 capacity 数次。
            int produced = 0;
            int consumed = 0;
            const int totalRounds = 80;
            for (int round = 0; round < totalRounds; round++)
            {
                for (int j = 0; j < 3; j++)
                {
                    byte[] frame = BuildFrame("p" + produced, correlationId: (uint)produced);
                    if (!writer.Enqueue(frame)) break; // 容量耗尽就停下来读
                    produced++;
                }
                if (reader.TryDequeue(out var got))
                {
                    string expectedTag = "p" + consumed;
                    string actualTag = Encoding.UTF8.GetString(got, CheatControlConstants.FrameHeaderSize,
                        got.Length - CheatControlConstants.FrameHeaderSize);
                    Assert.Equal(expectedTag, actualTag);
                    consumed++;
                }
            }

            // 把剩下的全部读完，验证读到的序号严格连续。
            while (reader.TryDequeue(out var got))
            {
                string actualTag = Encoding.UTF8.GetString(got, CheatControlConstants.FrameHeaderSize,
                    got.Length - CheatControlConstants.FrameHeaderSize);
                Assert.Equal("p" + consumed, actualTag);
                consumed++;
            }

            Assert.Equal(produced, consumed);
            Assert.True(produced > 0);
        }

        // ---- 参数校验 -------------------------------------------------------

        [Fact]
        public void Enqueue_NullFrame_Throws()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            Assert.Throws<ArgumentNullException>(() => writer.Enqueue(null));
        }

        [Fact]
        public void Enqueue_FrameSmallerThanHeader_Throws()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            Assert.Throws<ArgumentException>(() => writer.Enqueue(new byte[8]));
        }

        [Fact]
        public void Enqueue_FrameLargerThanCapacity_Throws()
        {
            var writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            byte[] oversized = new byte[Capacity + 1];
            // 写一个看起来"合法"的 length 字段，让代码进到容量校验分支
            Buffer.BlockCopy(BitConverter.GetBytes((uint)oversized.Length), 0, oversized, 0, 4);
            Assert.Throws<ArgumentException>(() => writer.Enqueue(oversized));
        }

        [Fact]
        public void Constructor_NullAccessor_Throws()
        {
            // 明确 cast 消除 byte* 重载与 MemoryMappedViewAccessor 重载之间的 CS0121 二义性。
            Assert.Throws<ArgumentNullException>(() => new RingBufferWriter((MemoryMappedViewAccessor)null, 0, Capacity));
            Assert.Throws<ArgumentNullException>(() => new RingBufferReader((MemoryMappedViewAccessor)null, 0, Capacity));
        }

        [Fact]
        public void Constructor_ZeroCapacity_Throws()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new RingBufferWriter(_acc, 0, 0));
        }

        // ---- 与真实共享段集成 -----------------------------------------------

        [Fact]
        public void RingBuffer_WorksAgainstCheatSharedSegment_ReqRing()
        {
            // 端到端校验：在真实 9MB 段的请求 ring 上做一次 round-trip，
            // 保证 RingBufferLayout 与 CheatSharedSegment 的初始化能互通。
            string segmentName = "JinguCheatTest_RingIntegration_" + Guid.NewGuid().ToString("N");
            using (var seg = new CheatSharedSegment(segmentName, CheatControlConstants.TotalSize))
            {
                var writer = TestUtil_NewWriter(seg,
                    CheatControlConstants.ReqRingOffset, CheatControlConstants.ReqRingSize);
                var reader = TestUtil_NewReader(seg,
                    CheatControlConstants.ReqRingOffset, CheatControlConstants.ReqRingSize);

                byte[] frame = BuildFrame("integration", correlationId: 42);
                Assert.True(writer.Enqueue(frame));
                Assert.True(reader.TryDequeue(out var got));
                Assert.Equal(frame, got);
            }
        }

        // 单测辅助：用 CheatSharedSegment 的 ViewPointer 构造 RingBuffer。
        // 走指针路径与游戏侧一致,绕开 MemoryMappedViewAccessor 的 Unity China strip 风险。
        private static unsafe RingBufferWriter TestUtil_NewWriter(CheatSharedSegment seg, long off, uint cap) =>
            new RingBufferWriter((byte*)seg.ViewPointer.ToPointer(), off, cap);

        private static unsafe RingBufferReader TestUtil_NewReader(CheatSharedSegment seg, long off, uint cap) =>
            new RingBufferReader((byte*)seg.ViewPointer.ToPointer(), off, cap);
    }
}
