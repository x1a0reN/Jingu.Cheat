using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace JinguCheat.WebHost.Ipc
{
    // -------------------------------------------------------------------------
    // RingBuffer.cs（WebHost 副本）
    //
    // 与 src/JinguCheat.Overlay/Cheat/Ipc/RingBuffer.cs 行为完全一致，只是命名空间
    // 改为 JinguCheat.WebHost.Ipc 并删去 Unity 相关注释。WebHost 在 IPC 三段中扮演
    // "请求生产者 + 响应/事件消费者"两个角色，需要 Reader 与 Writer 两个面板。
    //
    // 不变量：
    //   1) 物理 offset = seq % capacity；writeSeq、readSeq 单调自增、永不取模。
    //   2) 单生产者只动 writeSeq，单消费者只动 readSeq，互不冲突。
    //   3) used = writeSeq - readSeq；available = capacity - used；不足时写端返回
    //      false 让上层重试，不做覆盖。
    //   4) 帧本身已带 CheatFrameHeader（含 length），ring 不再额外加长度前缀。
    //
    // 内存可见性：
    //   * x64 / Pack=1 上 8 字节 ulong 读写在同一 cache line 内是原子的。
    //   * 写端：先 WriteArray(payload) → MemoryBarrier → Write(writeSeq)
    //   * 读端：先 ReadUInt64(writeSeq) → MemoryBarrier → ReadArray(payload)
    // -------------------------------------------------------------------------

    /// <summary>
    /// RingBufferReader / RingBufferWriter 共用的读写底座。
    /// </summary>
    internal abstract class RingBufferBase
    {
        protected readonly MemoryMappedViewAccessor Accessor;
        protected readonly long HeaderOffset;
        protected readonly long PayloadOffset;
        protected readonly uint Capacity;

        protected RingBufferBase(MemoryMappedViewAccessor accessor, long ringOffset, uint capacity)
        {
            if (accessor == null) throw new ArgumentNullException(nameof(accessor));
            if (ringOffset < 0) throw new ArgumentOutOfRangeException(nameof(ringOffset));
            if (capacity == 0) throw new ArgumentOutOfRangeException(nameof(capacity), "capacity 必须大于 0。");

            Accessor = accessor;
            HeaderOffset = ringOffset;
            PayloadOffset = ringOffset + CheatControlConstants.RingHeaderSize;
            Capacity = capacity;
        }

        protected ulong ReadWriteSeq()
        {
            ulong v = Accessor.ReadUInt64(HeaderOffset + CheatControlConstants.RingOffset_WriteSeq);
            Thread.MemoryBarrier();
            return v;
        }

        protected ulong ReadReadSeq()
        {
            ulong v = Accessor.ReadUInt64(HeaderOffset + CheatControlConstants.RingOffset_ReadSeq);
            Thread.MemoryBarrier();
            return v;
        }

        protected void WriteToPayload(ulong seq, byte[] src, int srcOffset, int count)
        {
            if (count <= 0) return;
            uint pos = (uint)(seq % Capacity);
            uint firstChunk = Capacity - pos;
            if ((uint)count <= firstChunk)
            {
                Accessor.WriteArray(PayloadOffset + pos, src, srcOffset, count);
            }
            else
            {
                Accessor.WriteArray(PayloadOffset + pos, src, srcOffset, (int)firstChunk);
                Accessor.WriteArray(PayloadOffset, src, srcOffset + (int)firstChunk, count - (int)firstChunk);
            }
        }

        protected void ReadFromPayload(ulong seq, byte[] dst, int dstOffset, int count)
        {
            if (count <= 0) return;
            uint pos = (uint)(seq % Capacity);
            uint firstChunk = Capacity - pos;
            if ((uint)count <= firstChunk)
            {
                Accessor.ReadArray(PayloadOffset + pos, dst, dstOffset, count);
            }
            else
            {
                Accessor.ReadArray(PayloadOffset + pos, dst, dstOffset, (int)firstChunk);
                Accessor.ReadArray(PayloadOffset, dst, dstOffset + (int)firstChunk, count - (int)firstChunk);
            }
        }
    }

    /// <summary>
    /// 单生产者写端。容量不足时 <see cref="Enqueue"/> 返回 false，让上层重试，
    /// 永不覆盖未读数据。WebHost 仅向请求 ring 写入（生产者）。
    /// </summary>
    internal sealed class RingBufferWriter : RingBufferBase
    {
        public RingBufferWriter(MemoryMappedViewAccessor accessor, long ringOffset, uint capacity)
            : base(accessor, ringOffset, capacity)
        {
        }

        public bool Enqueue(byte[] frame)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            if (frame.Length < CheatControlConstants.FrameHeaderSize)
            {
                throw new ArgumentException(
                    "RingBufferWriter.Enqueue: 帧长度 " + frame.Length +
                    " 不足 FrameHeaderSize " + CheatControlConstants.FrameHeaderSize,
                    nameof(frame));
            }
            if ((uint)frame.Length > Capacity)
            {
                throw new ArgumentException(
                    "RingBufferWriter.Enqueue: 帧长度 " + frame.Length +
                    " 超过 ring 容量 " + Capacity, nameof(frame));
            }

            ulong writeSeq = ReadWriteSeq();
            ulong readSeq = ReadReadSeq();

            if (writeSeq < readSeq) return false;
            ulong used = writeSeq - readSeq;
            if (used > Capacity) return false;
            uint available = Capacity - (uint)used;
            if ((uint)frame.Length > available) return false;

            WriteToPayload(writeSeq, frame, 0, frame.Length);

            Thread.MemoryBarrier();

            ulong newWriteSeq = writeSeq + (ulong)frame.Length;
            Accessor.Write(HeaderOffset + CheatControlConstants.RingOffset_WriteSeq, newWriteSeq);
            return true;
        }
    }

    /// <summary>
    /// 单消费者读端。WebHost 从响应 / 事件 ring 取帧。
    /// </summary>
    internal sealed class RingBufferReader : RingBufferBase
    {
        public RingBufferReader(MemoryMappedViewAccessor accessor, long ringOffset, uint capacity)
            : base(accessor, ringOffset, capacity)
        {
        }

        public bool TryDequeue(out byte[] frame)
        {
            frame = null;

            ulong readSeq = ReadReadSeq();
            ulong writeSeq = ReadWriteSeq();

            if (writeSeq == readSeq) return false;
            if (writeSeq < readSeq) return false;

            ulong available = writeSeq - readSeq;
            if (available < (ulong)CheatControlConstants.FrameHeaderSize) return false;

            byte[] lenBuf = new byte[4];
            ReadFromPayload(readSeq, lenBuf, 0, 4);
            uint length = BitConverter.ToUInt32(lenBuf, 0);

            if (length < CheatControlConstants.FrameHeaderSize) return false;
            if (length > Capacity) return false;
            if ((ulong)length > available) return false;

            byte[] buf = new byte[length];
            ReadFromPayload(readSeq, buf, 0, (int)length);

            Thread.MemoryBarrier();
            Accessor.Write(HeaderOffset + CheatControlConstants.RingOffset_ReadSeq, readSeq + length);

            frame = buf;
            return true;
        }
    }
}
