using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// CheatSharedSegment / CheatControlBlock 单元测试。
    /// 详见 design.md §9.1 / §9.2。
    /// </summary>
    public class CheatSharedSegmentTests
    {
        // 测试间用唯一名隔离，避免共享段残留导致 magic 校验冲突。
        // 不带 Local\\ 前缀，纯名字即可（CreateOrOpen 默认在当前 Session 命名空间）。
        private static string UniqueName() => "JinguCheatTest_" + Guid.NewGuid().ToString("N");

        // ---- 常量与结构体布局 --------------------------------------------

        [Fact]
        public void ControlHeader_Constants_AreSelfConsistent()
        {
            // ring 偏移之间应严格相邻，且总大小恰好等于 8MB
            Assert.Equal(
                CheatControlConstants.ReqRingOffset + CheatControlConstants.RingHeaderSize + CheatControlConstants.ReqRingSize,
                CheatControlConstants.RespRingOffset);
            Assert.Equal(
                CheatControlConstants.RespRingOffset + CheatControlConstants.RingHeaderSize + CheatControlConstants.RespRingSize,
                CheatControlConstants.EventRingOffset);

            long lastByte = (long)CheatControlConstants.EventRingOffset
                + CheatControlConstants.RingHeaderSize
                + CheatControlConstants.EventRingSize;
            Assert.True(lastByte <= CheatControlConstants.TotalSize,
                "三段 ring 的末尾不能超过共享段总大小 (lastByte=" + lastByte + ")");
        }

        [Fact]
        public void ControlHeader_StructSize_MatchesDeclaredConstant()
        {
            // 13 个 uint + 6 个 uint reserved = 19 × 4 = 76
            int actual = Marshal.SizeOf(typeof(CheatControlHeader));
            Assert.Equal(CheatControlConstants.ControlHeaderSize, actual);
        }

        [Fact]
        public void RingHeader_StructSize_Is24Bytes()
        {
            Assert.Equal(CheatControlConstants.RingHeaderSize, Marshal.SizeOf(typeof(RingHeader)));
        }

        [Fact]
        public void FrameHeader_StructSize_Is16Bytes()
        {
            Assert.Equal(CheatControlConstants.FrameHeaderSize, Marshal.SizeOf(typeof(CheatFrameHeader)));
            // 与 CheatRequest.HeaderSize 保持同一个值
            Assert.Equal(CheatRequest.HeaderSize, CheatControlConstants.FrameHeaderSize);
        }

        // ---- 创建与初始化 -------------------------------------------------

        [Fact]
        public void Construct_FirstTime_WritesMagicAndVersion()
        {
            string name = UniqueName();
            using (var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                Assert.True(seg.OwnsCreation);
                Assert.Equal(CheatControlConstants.Magic, seg.ReadMagic());
                Assert.Equal(CheatControlConstants.Version, seg.ReadVersion());
                Assert.Equal((uint)CheatControlConstants.TotalSize, seg.ReadTotalSize());
            }
        }

        [Fact]
        public void Construct_FirstTime_WritesAllRingLayouts()
        {
            string name = UniqueName();
            using (var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                var req = seg.ReadReqRingLayout();
                var resp = seg.ReadRespRingLayout();
                var evt = seg.ReadEventRingLayout();

                Assert.Equal(CheatControlConstants.ReqRingOffset, req.offset);
                Assert.Equal(CheatControlConstants.ReqRingSize, req.size);
                Assert.Equal(CheatControlConstants.RespRingOffset, resp.offset);
                Assert.Equal(CheatControlConstants.RespRingSize, resp.size);
                Assert.Equal(CheatControlConstants.EventRingOffset, evt.offset);
                Assert.Equal(CheatControlConstants.EventRingSize, evt.size);
            }
        }

        [Fact]
        public void Construct_FirstTime_InitializesRingHeadersZero()
        {
            string name = UniqueName();
            using (var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                AssertRingHeaderInitialized(seg, CheatControlConstants.ReqRingOffset, CheatControlConstants.ReqRingSize);
                AssertRingHeaderInitialized(seg, CheatControlConstants.RespRingOffset, CheatControlConstants.RespRingSize);
                AssertRingHeaderInitialized(seg, CheatControlConstants.EventRingOffset, CheatControlConstants.EventRingSize);
            }
        }

        private static void AssertRingHeaderInitialized(
            CheatSharedSegment seg, uint ringOffset, uint expectedCapacity)
        {
            ulong writeSeq = seg.Accessor.ReadUInt64(ringOffset + CheatControlConstants.RingOffset_WriteSeq);
            ulong readSeq = seg.Accessor.ReadUInt64(ringOffset + CheatControlConstants.RingOffset_ReadSeq);
            uint capacity = seg.Accessor.ReadUInt32(ringOffset + CheatControlConstants.RingOffset_Capacity);

            Assert.Equal(0UL, writeSeq);
            Assert.Equal(0UL, readSeq);
            Assert.Equal(expectedCapacity, capacity);
        }

        [Fact]
        public void Construct_SecondInstanceWithSameName_AttachesWithoutReinit()
        {
            string name = UniqueName();
            // 第一个实例必须保持存活（否则 net472 上 CreateOrOpen 的内核对象会被回收）
            using (var first = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                Assert.True(first.OwnsCreation);

                // 在 first 上模拟"业务运行中"：把 batchPercent 置为 42
                first.Accessor.Write(CheatControlConstants.Offset_BatchPercent, 42u);

                using (var second = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
                {
                    // 第二个实例不应触发 init，并且能读到 first 写入的值
                    Assert.False(second.OwnsCreation);
                    Assert.Equal(CheatControlConstants.Magic, second.ReadMagic());
                    Assert.Equal(42u, second.Accessor.ReadUInt32(CheatControlConstants.Offset_BatchPercent));
                }
            }
        }

        [Fact]
        public void Construct_RejectsCapacitySmallerThanRequired()
        {
            string name = UniqueName();
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new CheatSharedSegment(name, CheatControlConstants.TotalSize - 1));
        }

        [Fact]
        public void Construct_DetectsForeignMagic_Throws()
        {
            string name = UniqueName();
            // 用一个非空、非合法 magic 预占段，模拟"被其他协议占用"的场景
            using (var mmf = MemoryMappedFile.CreateOrOpen(name, CheatControlConstants.TotalSize))
            using (var view = mmf.CreateViewAccessor(0, CheatControlConstants.TotalSize, MemoryMappedFileAccess.ReadWrite))
            {
                view.Write(CheatControlConstants.Offset_Magic, 0xDEADBEEFu);

                var ex = Assert.Throws<InvalidOperationException>(
                    () => new CheatSharedSegment(name, CheatControlConstants.TotalSize));
                Assert.Contains("magic 不匹配", ex.Message);
            }
        }

        [Fact]
        public void Dispose_IsIdempotent()
        {
            string name = UniqueName();
            var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize);
            seg.Dispose();
            seg.Dispose(); // 不应抛
        }

        [Fact]
        public void Construct_FirstTime_ClearsBatchAndEmergencyFlags()
        {
            string name = UniqueName();
            using (var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                Assert.Equal(0u, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_BatchInProgress));
                Assert.Equal(0u, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_BatchPercent));
                Assert.Equal(0u, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_BatchCancelRequested));
                Assert.Equal(0u, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_EmergencyDisable));
            }
        }

        // ---- 业务标志位（R24.6 / R24.7，任务 4.5） -----------------------

        [Fact]
        public void EmergencyFlag_RoundTripsThroughHeader()
        {
            string name = UniqueName();
            using (var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                Assert.False(seg.EmergencyFlag);

                seg.EmergencyFlag = true;
                Assert.True(seg.EmergencyFlag);
                // 直接读偏移量验证布局，确保 native 端按 §9.2 的 emergencyDisable=1 也能识别
                Assert.Equal(1u, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_EmergencyDisable));

                seg.EmergencyFlag = false;
                Assert.False(seg.EmergencyFlag);
                Assert.Equal(0u, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_EmergencyDisable));
            }
        }

        [Fact]
        public void BatchInProgress_RoundTripsThroughHeader()
        {
            string name = UniqueName();
            using (var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                Assert.False(seg.BatchInProgress);

                seg.BatchInProgress = true;
                Assert.True(seg.BatchInProgress);
                Assert.Equal(1u, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_BatchInProgress));

                seg.BatchInProgress = false;
                Assert.False(seg.BatchInProgress);
                Assert.Equal(0u, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_BatchInProgress));
            }
        }

        [Fact]
        public void BatchCancelRequested_RoundTripsThroughHeader()
        {
            string name = UniqueName();
            using (var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                Assert.False(seg.BatchCancelRequested);

                seg.BatchCancelRequested = true;
                Assert.True(seg.BatchCancelRequested);
                Assert.Equal(1u, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_BatchCancelRequested));

                seg.BatchCancelRequested = false;
                Assert.False(seg.BatchCancelRequested);
            }
        }

        [Theory]
        [InlineData(0, 0u)]
        [InlineData(1, 1u)]
        [InlineData(50, 50u)]
        [InlineData(100, 100u)]
        public void BatchPercent_StoresValueWithinRange(int input, uint expected)
        {
            string name = UniqueName();
            using (var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                seg.BatchPercent = input;
                Assert.Equal((int)expected, seg.BatchPercent);
                Assert.Equal(expected, seg.Accessor.ReadUInt32(CheatControlConstants.Offset_BatchPercent));
            }
        }

        [Theory]
        [InlineData(-1, 0)]
        [InlineData(int.MinValue, 0)]
        [InlineData(101, 100)]
        [InlineData(int.MaxValue, 100)]
        public void BatchPercent_ClampsOutOfRangeInputsToZeroOr100(int input, int expected)
        {
            // 越界值不应导致 UI 进度条出现负数 / 溢出，setter 直接钳制到 [0, 100]。
            string name = UniqueName();
            using (var seg = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                seg.BatchPercent = input;
                Assert.Equal(expected, seg.BatchPercent);
            }
        }

        [Fact]
        public void Flags_VisibleAcrossSegmentInstancesByName()
        {
            // 写端实例与读端实例分别打开同名段，验证标志位是真正的"共享内存广播板"，
            // 而不是仅在单实例字段中持有副本。
            string name = UniqueName();
            using (var writer = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            using (var reader = new CheatSharedSegment(name, CheatControlConstants.TotalSize))
            {
                writer.EmergencyFlag = true;
                writer.BatchInProgress = true;
                writer.BatchPercent = 73;
                writer.BatchCancelRequested = true;

                Assert.True(reader.EmergencyFlag);
                Assert.True(reader.BatchInProgress);
                Assert.Equal(73, reader.BatchPercent);
                Assert.True(reader.BatchCancelRequested);
            }
        }
    }
}
