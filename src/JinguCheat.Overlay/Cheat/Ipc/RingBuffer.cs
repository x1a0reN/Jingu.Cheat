using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace JinguCheat.Overlay.Cheat.Ipc
{
    // -------------------------------------------------------------------------
    // RingBuffer.cs
    //
    // 单生产者 / 单消费者 ring buffer，承载 CheatControlBlock 中的请求 / 响应 /
    // 事件三段。详见 design.md §9.2 的 RingHeader 布局：
    //
    //   [+0]  uint64 writeSeq    // 累计写字节数（无界单调自增）
    //   [+8]  uint64 readSeq     // 累计读字节数（无界单调自增）
    //   [+16] uint32 capacity    // payload 字节数
    //   [+20] uint32 reserved
    //   [+24] payload[capacity]  // 紧跟在 RingHeader 之后
    //
    // 之所以选 ring buffer 而不是双缓冲：业务消息频率低、长度可变、对实时性要求弱，
    // 双缓冲会"上一帧丢掉"，而业务请求绝不能丢；ring 天然支持多请求堆积。
    //
    // 关键不变量：
    //   1) 物理 offset = seq % capacity；writeSeq、readSeq 永远不取模存。
    //   2) 单生产者只写 writeSeq，单消费者只写 readSeq，互不冲突。
    //   3) used = writeSeq - readSeq；available = capacity - used。
    //      writer 在 available < frame.Length 时返回 false 让上层重试，不做覆盖。
    //   4) 帧本身已带 CheatFrameHeader，其首 4 字节 length 字段同时承担"分隔符"
    //      作用——ring 不再额外加 length 前缀，避免和帧头重复。
    //
    // 内存可见性：
    //   * 平台为 x64 / Pack=1，8 字节 ulong 读写在同一 cache line 内是原子的。
    //   * 写端：先 memcpy(payload) → Thread.MemoryBarrier → write(writeSeq)
    //     —— 保证读端看到 writeSeq 推进时 payload 字节已就位。
    //   * 读端：先 read(writeSeq) → Thread.MemoryBarrier → memcpy(payload)
    //     —— 防止 CPU 把 payload 读提前到 seq 检查之前。
    //
    // Unity China strip 兼容：
    //   `MemoryMappedViewAccessor.SafeMemoryMappedFileHandle` 等被 strip 后,
    //   原方案的 `accessor.ReadUInt32` / `accessor.WriteArray` 实际能用,
    //   但持有该字段的类型加载会失败。本类把内部存储改成 unsafe `byte*`,
    //   构造时通过 `AcquirePointer` 拿到原始指针；提供 byte* 直接构造的
    //   重载,供 CheatSharedSegment 走 Win32SharedMemory 路径绕过 strip。
    // -------------------------------------------------------------------------

    /// <summary>
    /// RingHeader 布局工具。把 RingHeader 的初始化逻辑独立出来，
    /// 让 <see cref="CheatSharedSegment"/> 与测试共享同一份代码。
    /// </summary>
    public static class RingBufferLayout
    {
        /// <summary>
        /// 在 <paramref name="ringOffset"/> 位置写入零起点的 RingHeader
        /// （writeSeq=readSeq=0，capacity=指定值，reserved=0）。
        /// </summary>
        public static void WriteHeader(MemoryMappedViewAccessor accessor, long ringOffset, uint capacity)
        {
            if (accessor == null) throw new ArgumentNullException(nameof(accessor));
            if (capacity == 0) throw new ArgumentOutOfRangeException(nameof(capacity), "capacity 必须大于 0。");

            accessor.Write(ringOffset + CheatControlConstants.RingOffset_WriteSeq, 0UL);
            accessor.Write(ringOffset + CheatControlConstants.RingOffset_ReadSeq, 0UL);
            accessor.Write(ringOffset + CheatControlConstants.RingOffset_Capacity, capacity);
            accessor.Write(ringOffset + CheatControlConstants.RingOffset_Reserved, 0u);
        }

        /// <summary>
        /// 指针版本：直接对 <paramref name="basePtr"/> + <paramref name="ringOffset"/>
        /// 处的内存写入零起点 RingHeader。供 Win32SharedMemory 路径使用，
        /// 与 <see cref="WriteHeader(MemoryMappedViewAccessor,long,uint)"/> 等价。
        /// </summary>
        public static unsafe void WriteHeader(byte* basePtr, long ringOffset, uint capacity)
        {
            if (basePtr == null) throw new ArgumentNullException(nameof(basePtr));
            if (capacity == 0) throw new ArgumentOutOfRangeException(nameof(capacity), "capacity 必须大于 0。");

            byte* p = basePtr + ringOffset;
            *(ulong*)(p + CheatControlConstants.RingOffset_WriteSeq) = 0UL;
            *(ulong*)(p + CheatControlConstants.RingOffset_ReadSeq) = 0UL;
            *(uint*)(p + CheatControlConstants.RingOffset_Capacity) = capacity;
            *(uint*)(p + CheatControlConstants.RingOffset_Reserved) = 0u;
        }
    }

    /// <summary>
    /// RingBufferReader / RingBufferWriter 共用的读写底座。
    /// 内部通过 unsafe <c>byte*</c> 直接对内存读写，避免 Unity China strip
    /// 的 <c>MemoryMappedViewAccessor</c> 类型加载失败。
    /// </summary>
    public abstract unsafe class RingBufferBase
    {
        /// <summary>
        /// 共享段映射的起始指针（视图 0 偏移处），加上 <see cref="HeaderOffset"/>
        /// 即 RingHeader 的位置。生命周期由调用方（<see cref="CheatSharedSegment"/>
        /// 或测试）保证：本类不持有内存所有权，不释放。
        /// </summary>
        protected readonly byte* BasePtr;

        /// <summary>RingHeader 在视图中的起始字节偏移。</summary>
        protected readonly long HeaderOffset;

        /// <summary>payload 起始偏移 = HeaderOffset + 24。</summary>
        protected readonly long PayloadOffset;

        /// <summary>payload 字节数。</summary>
        protected readonly uint Capacity;

        /// <summary>
        /// 通过 <see cref="MemoryMappedViewAccessor"/> 间接构造（仅供单测使用）：
        /// 取出 SafeMemoryMappedViewHandle 的指针后等价于指针构造。
        /// 单测进程是完整 .NET Framework，没有 strip 问题。
        /// </summary>
        /// <param name="accessor">已映射的视图访问器（必须覆盖 [ringOffset, ringOffset+24+capacity)）。</param>
        /// <param name="ringOffset">RingHeader 起始偏移。</param>
        /// <param name="capacity">payload 字节数，必须 &gt; 0。</param>
        protected RingBufferBase(MemoryMappedViewAccessor accessor, long ringOffset, uint capacity)
            : this(GetAccessorPointer(accessor), ringOffset, capacity)
        {
        }

        /// <summary>
        /// 直接通过原始指针构造。共享段所有者保证 <paramref name="basePtr"/> 在本类
        /// 生命周期内有效。
        /// </summary>
        /// <param name="basePtr">视图基地址（offset 0）。</param>
        /// <param name="ringOffset">RingHeader 起始偏移。</param>
        /// <param name="capacity">payload 字节数，必须 &gt; 0。</param>
        protected RingBufferBase(byte* basePtr, long ringOffset, uint capacity)
        {
            if (basePtr == null) throw new ArgumentNullException(nameof(basePtr));
            if (ringOffset < 0) throw new ArgumentOutOfRangeException(nameof(ringOffset));
            if (capacity == 0) throw new ArgumentOutOfRangeException(nameof(capacity), "capacity 必须大于 0。");

            BasePtr = basePtr;
            HeaderOffset = ringOffset;
            PayloadOffset = ringOffset + CheatControlConstants.RingHeaderSize;
            Capacity = capacity;
        }

        private static unsafe byte* GetAccessorPointer(MemoryMappedViewAccessor accessor)
        {
            if (accessor == null) throw new ArgumentNullException(nameof(accessor));
            byte* ptr = null;
            // SafeMemoryMappedViewHandle.AcquirePointer 返回受 SafeHandle 引用计数保护的指针。
            // 这里不调对应的 ReleasePointer —— RingBuffer 是长期对象，与 accessor 同生命周期，
            // 应用层在 Dispose 时一起释放，本字段在那时也跟着失效，与生产路径行为一致。
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            return ptr;
        }

        /// <summary>读取 writeSeq（带 acquire 语义的读屏障）。</summary>
        protected ulong ReadWriteSeq()
        {
            ulong v = *(ulong*)(BasePtr + HeaderOffset + CheatControlConstants.RingOffset_WriteSeq);
            // 防止 CPU 把后续 payload 读重排到此之前。
            Thread.MemoryBarrier();
            return v;
        }

        /// <summary>读取 readSeq（带 acquire 语义的读屏障）。</summary>
        protected ulong ReadReadSeq()
        {
            ulong v = *(ulong*)(BasePtr + HeaderOffset + CheatControlConstants.RingOffset_ReadSeq);
            Thread.MemoryBarrier();
            return v;
        }

        /// <summary>
        /// 把 src 的 [srcOffset, srcOffset+count) 写入 payload，从逻辑位置 seq 开始；
        /// 若跨越 capacity 边界则拆成两段。
        /// </summary>
        protected void WriteToPayload(ulong seq, byte[] src, int srcOffset, int count)
        {
            if (count <= 0) return;
            uint pos = (uint)(seq % Capacity);
            uint firstChunk = Capacity - pos;
            byte* payload = BasePtr + PayloadOffset;

            if ((uint)count <= firstChunk)
            {
                fixed (byte* s = &src[srcOffset]) Buffer.MemoryCopy(s, payload + pos, count, count);
            }
            else
            {
                fixed (byte* s = &src[srcOffset])
                {
                    Buffer.MemoryCopy(s, payload + pos, firstChunk, firstChunk);
                    int second = count - (int)firstChunk;
                    Buffer.MemoryCopy(s + firstChunk, payload, second, second);
                }
            }
        }

        /// <summary>
        /// 把 payload 从逻辑位置 seq 起的 count 字节读到 dst[dstOffset..]，
        /// 跨越 capacity 边界时拆两段。
        /// </summary>
        protected void ReadFromPayload(ulong seq, byte[] dst, int dstOffset, int count)
        {
            if (count <= 0) return;
            uint pos = (uint)(seq % Capacity);
            uint firstChunk = Capacity - pos;
            byte* payload = BasePtr + PayloadOffset;

            if ((uint)count <= firstChunk)
            {
                fixed (byte* d = &dst[dstOffset]) Buffer.MemoryCopy(payload + pos, d, count, count);
            }
            else
            {
                fixed (byte* d = &dst[dstOffset])
                {
                    Buffer.MemoryCopy(payload + pos, d, firstChunk, firstChunk);
                    int second = count - (int)firstChunk;
                    Buffer.MemoryCopy(payload, d + firstChunk, second, second);
                }
            }
        }

        /// <summary>把 newWriteSeq 写回 RingHeader.writeSeq。</summary>
        protected void WriteWriteSeq(ulong newWriteSeq)
        {
            *(ulong*)(BasePtr + HeaderOffset + CheatControlConstants.RingOffset_WriteSeq) = newWriteSeq;
        }

        /// <summary>把 newReadSeq 写回 RingHeader.readSeq。</summary>
        protected void WriteReadSeq(ulong newReadSeq)
        {
            *(ulong*)(BasePtr + HeaderOffset + CheatControlConstants.RingOffset_ReadSeq) = newReadSeq;
        }
    }

    /// <summary>
    /// 单生产者写端。容量不足时 <see cref="Enqueue"/> 返回 false，让上层下一帧重试，
    /// 永不覆盖未读数据。
    /// </summary>
    public sealed unsafe class RingBufferWriter : RingBufferBase
    {
        /// <param name="accessor">已映射的视图访问器（仅单测路径推荐）。</param>
        /// <param name="ringOffset">RingHeader 起始偏移。</param>
        /// <param name="capacity">payload 字节数（应与共享段头部 ReqRingSize / RespRingSize / EventRingSize 一致）。</param>
        public RingBufferWriter(MemoryMappedViewAccessor accessor, long ringOffset, uint capacity)
            : base(accessor, ringOffset, capacity)
        {
        }

        /// <param name="basePtr">已映射视图的起始指针。</param>
        /// <param name="ringOffset">RingHeader 起始偏移。</param>
        /// <param name="capacity">payload 字节数。</param>
        public RingBufferWriter(byte* basePtr, long ringOffset, uint capacity)
            : base(basePtr, ringOffset, capacity)
        {
        }

        /// <summary>
        /// 把整帧（含 CheatFrameHeader + JSON 体）写入 ring。
        /// </summary>
        /// <param name="frame">完整帧字节数组，长度必须 ≥ 16（FrameHeaderSize）且 ≤ capacity。</param>
        /// <returns>成功 true；ring 剩余空间不足返回 false（不抛异常，由上层重试）。</returns>
        /// <exception cref="ArgumentNullException">frame 为 null。</exception>
        /// <exception cref="ArgumentException">frame.Length 为 0、超过 capacity，或不足 FrameHeaderSize。</exception>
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

            // 1) 读取双端 seq；只读，不修改对方字段。
            ulong writeSeq = ReadWriteSeq();
            ulong readSeq = ReadReadSeq();

            // 2) 计算可用空间。
            if (writeSeq < readSeq) return false;
            ulong used = writeSeq - readSeq;
            if (used > Capacity) return false;
            uint available = Capacity - (uint)used;
            if ((uint)frame.Length > available) return false;

            // 3) 把 payload 写入物理位置（可能跨边界）。
            WriteToPayload(writeSeq, frame, 0, frame.Length);

            // 4) 全屏障：保证读端看到 writeSeq 推进时，payload 字节已落盘。
            Thread.MemoryBarrier();

            // 5) 推进 writeSeq。
            WriteWriteSeq(writeSeq + (ulong)frame.Length);
            return true;
        }
    }

    /// <summary>
    /// 单消费者读端。
    /// </summary>
    public sealed unsafe class RingBufferReader : RingBufferBase
    {
        /// <param name="accessor">已映射的视图访问器（仅单测路径推荐）。</param>
        /// <param name="ringOffset">RingHeader 起始偏移。</param>
        /// <param name="capacity">payload 字节数。</param>
        public RingBufferReader(MemoryMappedViewAccessor accessor, long ringOffset, uint capacity)
            : base(accessor, ringOffset, capacity)
        {
        }

        /// <param name="basePtr">已映射视图的起始指针。</param>
        /// <param name="ringOffset">RingHeader 起始偏移。</param>
        /// <param name="capacity">payload 字节数。</param>
        public RingBufferReader(byte* basePtr, long ringOffset, uint capacity)
            : base(basePtr, ringOffset, capacity)
        {
        }

        /// <summary>
        /// 尝试取出下一帧（含 CheatFrameHeader + body）。
        /// </summary>
        /// <param name="frame">输出参数；为 false 时为 null。</param>
        /// <returns>true 表示成功取得一帧；false 表示当前没有完整帧可读。</returns>
        public bool TryDequeue(out byte[] frame)
        {
            frame = null;

            // 1) 读取双端 seq。
            ulong readSeq = ReadReadSeq();
            ulong writeSeq = ReadWriteSeq();

            if (writeSeq == readSeq) return false;
            if (writeSeq < readSeq) return false;

            ulong available = writeSeq - readSeq;

            // 2) 至少要够一个 CheatFrameHeader 才能解析帧长度。
            if (available < (ulong)CheatControlConstants.FrameHeaderSize) return false;

            // 3) 读 4 字节 length（FrameHeader 的第一项）。
            byte[] lenBuf = new byte[4];
            ReadFromPayload(readSeq, lenBuf, 0, 4);
            uint length = BitConverter.ToUInt32(lenBuf, 0);

            // 4) 校验 length。
            if (length < CheatControlConstants.FrameHeaderSize) return false;
            if (length > Capacity) return false;
            if ((ulong)length > available) return false;

            // 5) 复制完整帧（可能跨边界）。
            byte[] buf = new byte[length];
            ReadFromPayload(readSeq, buf, 0, (int)length);

            // 6) 屏障 + 推进 readSeq。
            Thread.MemoryBarrier();
            WriteReadSeq(readSeq + length);

            frame = buf;
            return true;
        }
    }
}
