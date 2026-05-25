using System;
using System.IO;
using System.Threading;
using JinguCheat.Overlay.Rendering;

namespace JinguCheat.Overlay.Cheat.Ipc
{
    /// <summary>
    /// CheatControlBlock 共享段的拥有者。负责创建 / 打开命名共享内存、
    /// 首次分配时写入 <c>CheatControlHeader</c> 与三个 <c>RingHeader</c>，
    /// 并对外暴露原始指针供 RingBufferReader/Writer 使用。
    /// 详见 design.md §9.1 / §9.2。
    /// </summary>
    /// <remarks>
    /// 实现说明（Unity China strip 兼容）：
    /// 原始版本基于 <c>System.IO.MemoryMappedFiles.MemoryMappedFile</c>；该类型在 Unity China
    /// 精简 mscorlib 中可加载，但其字段 <c>SafeMemoryMappedFileHandle</c> 被 strip，导致任何
    /// 持有 <c>MemoryMappedFile</c> 字段的类型加载会触发 TypeLoadException。
    /// 现改用 <see cref="Win32SharedMemory"/>（纯 P/Invoke 的 <c>CreateFileMappingW</c> +
    /// <c>MapViewOfFile</c>）：完全绕过 <c>SafeHandle</c> 体系，只暴露 <see cref="IntPtr"/> 指针。
    /// 上层 RingBuffer 走指针路径直接 memcpy。
    ///
    /// 设计要点不变：
    /// 1. 同一台机器上 Overlay 进程与游戏内 plugin 共享同一段（命名为
    ///    <see cref="CheatControlConstants.SegmentName"/>）。
    /// 2. 初始化语义采用"首启者建表"：构造时读取 magic，若不等于
    ///    <see cref="CheatControlConstants.Magic"/> 则视为冷启动，写入完整头部 + 三个 ring header。
    /// 3. magic 校验失败 / 版本不匹配会抛 <see cref="InvalidOperationException"/>。
    /// </remarks>
    public sealed unsafe class CheatSharedSegment : IDisposable
    {
        private readonly Win32SharedMemory _shared;
        private readonly bool _ownsCreation;
        private readonly string _segmentName;
        private readonly long _capacity;
        private readonly byte* _basePtr;
        private int _disposed; // Interlocked

        /// <summary>共享段命名（用于诊断 / 日志）。</summary>
        public string SegmentName => _segmentName;

        /// <summary>共享段总容量（字节，应等于 <see cref="CheatControlConstants.TotalSize"/>）。</summary>
        public long Capacity => _capacity;

        /// <summary>本进程是首启者并完成了初始化（仅供测试 / 诊断使用）。</summary>
        public bool OwnsCreation => _ownsCreation;

        /// <summary>共享段视图的起始指针（offset 0）。供 RingBufferReader/Writer 等下层使用。</summary>
        public IntPtr ViewPointer => new IntPtr(_basePtr);

        /// <summary>
        /// 创建或附着到默认命名共享段（<see cref="CheatControlConstants.SegmentName"/>）。
        /// </summary>
        public CheatSharedSegment()
            : this(CheatControlConstants.SegmentName, CheatControlConstants.TotalSize)
        {
        }

        /// <summary>
        /// 创建或附着到指定命名共享段（用于测试时使用唯一名避免互相干扰）。
        /// </summary>
        /// <param name="segmentName">命名段名。Windows 下推荐 <c>Local\\xxx</c> 或仅名字。</param>
        /// <param name="capacity">段总容量，必须 ≥ <see cref="CheatControlConstants.TotalSize"/>。</param>
        public CheatSharedSegment(string segmentName, long capacity)
        {
            if (string.IsNullOrEmpty(segmentName)) throw new ArgumentNullException(nameof(segmentName));
            if (capacity < CheatControlConstants.TotalSize)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(capacity),
                    "capacity " + capacity + " < required " + CheatControlConstants.TotalSize);
            }

            _segmentName = segmentName;
            _capacity = capacity;

            // Win32SharedMemory.CreateOrOpen 同名段已存在则附着,否则按指定容量分配清零页（OS 层面）。
            try
            {
                _shared = Win32SharedMemory.CreateOrOpen(segmentName, capacity);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "无法创建或打开共享段 " + segmentName + "：" + ex.Message, ex);
            }

            _basePtr = (byte*)_shared.ViewPointer.ToPointer();
            if (_basePtr == null)
            {
                throw new InvalidOperationException("共享段 " + segmentName + " 视图指针为空。");
            }

            _ownsCreation = InitializeIfNeeded();
        }

        /// <summary>
        /// 检查 magic：未初始化（=0）则写入完整头部，已初始化则校验 magic / version 匹配。
        /// </summary>
        /// <returns>true 表示本进程是首启者并完成了初始化。</returns>
        private bool InitializeIfNeeded()
        {
            uint existingMagic = ReadUInt32At(CheatControlConstants.Offset_Magic);

            if (existingMagic == 0)
            {
                WriteInitialHeader();
                return true;
            }

            if (existingMagic != CheatControlConstants.Magic)
            {
                throw new InvalidOperationException(
                    "共享段 " + _segmentName +
                    " magic 不匹配：期望 0x" + CheatControlConstants.Magic.ToString("X8") +
                    "，实际 0x" + existingMagic.ToString("X8") +
                    "（疑似与其他进程使用了同名段）。");
            }

            uint version = ReadUInt32At(CheatControlConstants.Offset_Version);
            if (version != CheatControlConstants.Version)
            {
                throw new InvalidOperationException(
                    "共享段 " + _segmentName + " 协议版本不匹配：期望 " +
                    CheatControlConstants.Version + "，实际 " + version + "。");
            }

            return false;
        }

        /// <summary>
        /// 首次创建段时写入完整头部。布局严格按 design.md §9.2：
        /// 先把 magic 之外的元数据写好，最后再写 magic（写完之后才视为"已初始化"，
        /// 避免读端在 partial init 状态下错读 ring 配置）。
        /// </summary>
        private void WriteInitialHeader()
        {
            // 1) totalSize / 三个 ring 的 offset & size
            WriteUInt32At(CheatControlConstants.Offset_TotalSize, (uint)CheatControlConstants.TotalSize);
            WriteUInt32At(CheatControlConstants.Offset_ReqRingOffset, CheatControlConstants.ReqRingOffset);
            WriteUInt32At(CheatControlConstants.Offset_ReqRingSize, CheatControlConstants.ReqRingSize);
            WriteUInt32At(CheatControlConstants.Offset_RespRingOffset, CheatControlConstants.RespRingOffset);
            WriteUInt32At(CheatControlConstants.Offset_RespRingSize, CheatControlConstants.RespRingSize);
            WriteUInt32At(CheatControlConstants.Offset_EventRingOffset, CheatControlConstants.EventRingOffset);
            WriteUInt32At(CheatControlConstants.Offset_EventRingSize, CheatControlConstants.EventRingSize);

            // 2) batch* / emergency 全部清零
            WriteUInt32At(CheatControlConstants.Offset_BatchInProgress, 0u);
            WriteUInt32At(CheatControlConstants.Offset_BatchPercent, 0u);
            WriteUInt32At(CheatControlConstants.Offset_BatchCancelRequested, 0u);
            WriteUInt32At(CheatControlConstants.Offset_EmergencyDisable, 0u);

            // 3) 三个 ring 的 RingHeader：writeSeq=0 / readSeq=0 / capacity=ring 大小
            RingBufferLayout.WriteHeader(_basePtr, CheatControlConstants.ReqRingOffset, CheatControlConstants.ReqRingSize);
            RingBufferLayout.WriteHeader(_basePtr, CheatControlConstants.RespRingOffset, CheatControlConstants.RespRingSize);
            RingBufferLayout.WriteHeader(_basePtr, CheatControlConstants.EventRingOffset, CheatControlConstants.EventRingSize);

            // 4) version 优先于 magic
            WriteUInt32At(CheatControlConstants.Offset_Version, CheatControlConstants.Version);

            // 5) 在所有上面字段对其他进程可见之后再写 magic
            Thread.MemoryBarrier();
            WriteUInt32At(CheatControlConstants.Offset_Magic, CheatControlConstants.Magic);
        }

        // ---- 指针级读写工具 -------------------------------------------------

        private uint ReadUInt32At(long offset) => *(uint*)(_basePtr + offset);

        private void WriteUInt32At(long offset, uint value) => *(uint*)(_basePtr + offset) = value;

        // ---- Header 字段的便捷读写（供 CheatEventStream / 测试使用） -----------

        /// <summary>读取 magic 字段，便于诊断。</summary>
        public uint ReadMagic() => ReadUInt32At(CheatControlConstants.Offset_Magic);

        /// <summary>读取协议版本号。</summary>
        public uint ReadVersion() => ReadUInt32At(CheatControlConstants.Offset_Version);

        /// <summary>读取共享段声明的总大小。</summary>
        public uint ReadTotalSize() => ReadUInt32At(CheatControlConstants.Offset_TotalSize);

        /// <summary>读取请求 ring 的 (offset, size) 元组。</summary>
        public (uint offset, uint size) ReadReqRingLayout() => (
            ReadUInt32At(CheatControlConstants.Offset_ReqRingOffset),
            ReadUInt32At(CheatControlConstants.Offset_ReqRingSize));

        /// <summary>读取响应 ring 的 (offset, size) 元组。</summary>
        public (uint offset, uint size) ReadRespRingLayout() => (
            ReadUInt32At(CheatControlConstants.Offset_RespRingOffset),
            ReadUInt32At(CheatControlConstants.Offset_RespRingSize));

        /// <summary>读取事件 ring 的 (offset, size) 元组。</summary>
        public (uint offset, uint size) ReadEventRingLayout() => (
            ReadUInt32At(CheatControlConstants.Offset_EventRingOffset),
            ReadUInt32At(CheatControlConstants.Offset_EventRingSize));

        // ---- 业务状态标志位（design.md §9.2 / R24.6 / R24.7） --------------

        /// <summary>
        /// 紧急关闭标志（R24.7）。
        /// 写 true 由 <c>CheatEventStream.SetEmergencyFlag(bool)</c> 调用，
        /// UI 据此把所有功能开关 UI 置零；读出 false 表示功能恢复正常。
        /// </summary>
        public bool EmergencyFlag
        {
            get => ReadUInt32At(CheatControlConstants.Offset_EmergencyDisable) != 0u;
            set
            {
                Thread.MemoryBarrier();
                WriteUInt32At(CheatControlConstants.Offset_EmergencyDisable, value ? 1u : 0u);
            }
        }

        /// <summary>
        /// 批量操作进度百分比（0..100，R24.6）。setter 越界值钳制到合法区间。
        /// </summary>
        public int BatchPercent
        {
            get => (int)ReadUInt32At(CheatControlConstants.Offset_BatchPercent);
            set
            {
                uint clamped = value <= 0 ? 0u : value >= 100 ? 100u : (uint)value;
                Thread.MemoryBarrier();
                WriteUInt32At(CheatControlConstants.Offset_BatchPercent, clamped);
            }
        }

        /// <summary>
        /// 批量操作正在进行中（R24.6）。runner 在 Submit 时置 true、完成 / 取消时置 false。
        /// </summary>
        public bool BatchInProgress
        {
            get => ReadUInt32At(CheatControlConstants.Offset_BatchInProgress) != 0u;
            set
            {
                Thread.MemoryBarrier();
                WriteUInt32At(CheatControlConstants.Offset_BatchInProgress, value ? 1u : 0u);
            }
        }

        /// <summary>
        /// UI 请求取消当前批量操作（R24.6）。
        /// </summary>
        public bool BatchCancelRequested
        {
            get => ReadUInt32At(CheatControlConstants.Offset_BatchCancelRequested) != 0u;
            set
            {
                Thread.MemoryBarrier();
                WriteUInt32At(CheatControlConstants.Offset_BatchCancelRequested, value ? 1u : 0u);
            }
        }

        // ---- 仅测试用的指针级偏移读写（与 Accessor.ReadUInt32 / ReadUInt64 / WriteX 一一对应）

        /// <summary>测试辅助：按字节偏移读 uint32。</summary>
        internal uint TestReadUInt32(long offset) => ReadUInt32At(offset);

        /// <summary>测试辅助：按字节偏移读 uint64。</summary>
        internal ulong TestReadUInt64(long offset) => *(ulong*)(_basePtr + offset);

        /// <summary>测试辅助：按字节偏移写 uint32。</summary>
        internal void TestWriteUInt32(long offset, uint value) => WriteUInt32At(offset, value);

        // ---- 释放 -----------------------------------------------------------

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            try { _shared?.Dispose(); } catch { /* ignore */ }
        }
    }
}
