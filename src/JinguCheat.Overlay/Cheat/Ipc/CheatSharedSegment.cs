using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace JinguCheat.Overlay.Cheat.Ipc
{
    /// <summary>
    /// CheatControlBlock 共享段的拥有者。负责创建 / 打开命名共享内存、
    /// 首次分配时写入 <see cref="CheatControlHeader"/> 与三个 <see cref="RingHeader"/>，
    /// 并对外暴露 <see cref="MemoryMappedViewAccessor"/> 供 RingBufferReader/Writer 使用。
    /// 详见 design.md §9.1 / §9.2。
    /// </summary>
    /// <remarks>
    /// 设计要点：
    /// 1. 同一台机器上 Overlay 进程与游戏内 plugin 共享同一段（命名为
    ///    <see cref="CheatControlConstants.SegmentName"/>），通过 <see cref="MemoryMappedFile.CreateOrOpen(string,long)"/>
    ///    自动选择创建或附着。
    /// 2. 初始化语义采用"首启者建表"：构造时读取 magic，若不等于
    ///    <see cref="CheatControlConstants.Magic"/> 则视为冷启动，写入完整头部 + 三个 ring header；
    ///    若已等于 magic，说明先到的进程已经初始化好，本进程只附着。这避免了双进程同时
    ///    清零 ring 中正在传输的帧。
    /// 3. magic 校验失败 / 版本不匹配会抛 <see cref="InvalidOperationException"/>，由
    ///    CheatManager 统一捕获并通过 toast 反馈，不阻塞插件其他子系统。
    /// </remarks>
    public sealed class CheatSharedSegment : IDisposable
    {
        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _accessor;
        private readonly bool _ownsCreation;
        private readonly string _segmentName;
        private readonly long _capacity;
        private int _disposed; // Interlocked

        /// <summary>共享段命名（用于诊断 / 日志）。</summary>
        public string SegmentName => _segmentName;

        /// <summary>共享段总容量（字节，应等于 <see cref="CheatControlConstants.TotalSize"/>）。</summary>
        public long Capacity => _capacity;

        /// <summary>本进程是首启者并完成了初始化（仅供测试 / 诊断使用）。</summary>
        public bool OwnsCreation => _ownsCreation;

        /// <summary>对外暴露的视图访问器（RingBufferReader/Writer 内部使用）。</summary>
        public MemoryMappedViewAccessor Accessor => _accessor;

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

            // CreateOrOpen 在 net472 下：若同名段已存在则附着（容量参数被忽略），
            // 否则按指定容量分配清零页（OS 层面）。
            try
            {
                _mmf = MemoryMappedFile.CreateOrOpen(segmentName, capacity);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException(
                    "无法创建或打开共享段 " + segmentName + "：" + ex.Message, ex);
            }

            _accessor = _mmf.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.ReadWrite);

            _ownsCreation = InitializeIfNeeded();
        }

        /// <summary>
        /// 检查 magic：未初始化（=0）则写入完整头部，已初始化则校验 magic / version 匹配。
        /// </summary>
        /// <returns>true 表示本进程是首启者并完成了初始化。</returns>
        private bool InitializeIfNeeded()
        {
            uint existingMagic = _accessor.ReadUInt32(CheatControlConstants.Offset_Magic);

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

            uint version = _accessor.ReadUInt32(CheatControlConstants.Offset_Version);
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
            _accessor.Write(CheatControlConstants.Offset_TotalSize, (uint)CheatControlConstants.TotalSize);
            _accessor.Write(CheatControlConstants.Offset_ReqRingOffset, CheatControlConstants.ReqRingOffset);
            _accessor.Write(CheatControlConstants.Offset_ReqRingSize, CheatControlConstants.ReqRingSize);
            _accessor.Write(CheatControlConstants.Offset_RespRingOffset, CheatControlConstants.RespRingOffset);
            _accessor.Write(CheatControlConstants.Offset_RespRingSize, CheatControlConstants.RespRingSize);
            _accessor.Write(CheatControlConstants.Offset_EventRingOffset, CheatControlConstants.EventRingOffset);
            _accessor.Write(CheatControlConstants.Offset_EventRingSize, CheatControlConstants.EventRingSize);

            // 2) batch* / emergency 全部清零（CreateOrOpen 已把页清零，这里显式写一次保证语义）
            _accessor.Write(CheatControlConstants.Offset_BatchInProgress, 0u);
            _accessor.Write(CheatControlConstants.Offset_BatchPercent, 0u);
            _accessor.Write(CheatControlConstants.Offset_BatchCancelRequested, 0u);
            _accessor.Write(CheatControlConstants.Offset_EmergencyDisable, 0u);

            // 3) 三个 ring 的 RingHeader：writeSeq=0 / readSeq=0 / capacity=ring 大小
            WriteRingHeader(CheatControlConstants.ReqRingOffset, CheatControlConstants.ReqRingSize);
            WriteRingHeader(CheatControlConstants.RespRingOffset, CheatControlConstants.RespRingSize);
            WriteRingHeader(CheatControlConstants.EventRingOffset, CheatControlConstants.EventRingSize);

            // 4) version 优先于 magic，确保读端在确认 magic 时能读到正确 version
            _accessor.Write(CheatControlConstants.Offset_Version, CheatControlConstants.Version);

            // 5) 在所有上面字段对其他进程可见之后再写 magic
            Thread.MemoryBarrier();
            _accessor.Write(CheatControlConstants.Offset_Magic, CheatControlConstants.Magic);
        }

        private void WriteRingHeader(long ringOffset, uint capacity)
        {
            _accessor.Write(ringOffset + CheatControlConstants.RingOffset_WriteSeq, 0UL);
            _accessor.Write(ringOffset + CheatControlConstants.RingOffset_ReadSeq, 0UL);
            _accessor.Write(ringOffset + CheatControlConstants.RingOffset_Capacity, capacity);
            _accessor.Write(ringOffset + CheatControlConstants.RingOffset_Reserved, 0u);
        }

        // ---- Header 字段的便捷读写（供 CheatEventStream / 测试使用） -----------

        /// <summary>读取 magic 字段，便于诊断。</summary>
        public uint ReadMagic() => _accessor.ReadUInt32(CheatControlConstants.Offset_Magic);

        /// <summary>读取协议版本号。</summary>
        public uint ReadVersion() => _accessor.ReadUInt32(CheatControlConstants.Offset_Version);

        /// <summary>读取共享段声明的总大小。</summary>
        public uint ReadTotalSize() => _accessor.ReadUInt32(CheatControlConstants.Offset_TotalSize);

        /// <summary>读取请求 ring 的 (offset, size) 元组。</summary>
        public (uint offset, uint size) ReadReqRingLayout() => (
            _accessor.ReadUInt32(CheatControlConstants.Offset_ReqRingOffset),
            _accessor.ReadUInt32(CheatControlConstants.Offset_ReqRingSize));

        /// <summary>读取响应 ring 的 (offset, size) 元组。</summary>
        public (uint offset, uint size) ReadRespRingLayout() => (
            _accessor.ReadUInt32(CheatControlConstants.Offset_RespRingOffset),
            _accessor.ReadUInt32(CheatControlConstants.Offset_RespRingSize));

        /// <summary>读取事件 ring 的 (offset, size) 元组。</summary>
        public (uint offset, uint size) ReadEventRingLayout() => (
            _accessor.ReadUInt32(CheatControlConstants.Offset_EventRingOffset),
            _accessor.ReadUInt32(CheatControlConstants.Offset_EventRingSize));

        // ---- 业务状态标志位（design.md §9.2 / R24.6 / R24.7） --------------
        //
        // 这四个字段是 UI 与 BatchOperationRunner / EmergencyDisable 的"广播板"：
        //   - BatchInProgress / BatchPercent：runner 写、UI 读，让 Web UI 不依赖事件流
        //     就能知道当前批量进度（事件流是软丢失的，不能作为唯一来源）。
        //   - BatchCancelRequested：UI 写、runner 读，是用户点"取消"按钮的反向通道。
        //   - EmergencyFlag：EmergencyDisable 写、UI 读，触发"所有开关归零"。
        //
        // 写端使用 `Thread.MemoryBarrier()` 配合 `MemoryMappedViewAccessor.Write` 实现
        // volatile 语义：屏障保证此前所有 store 在共享段中对其他进程可见，再写标志位；
        // 读端使用普通 `ReadUInt32` 并依赖 Accessor 的内部 acquire 语义（与现有
        // `ReadMagic / ReadVersion` 等 helper 保持同一风格）。
        //
        // 用 uint 的 0/1 编码 bool 而不是直接读写 byte，是为了与 §9.2 中
        // `volatile uint32_t emergencyDisable` 的 native 端布局一一对齐。

        /// <summary>
        /// 紧急关闭标志（R24.7）。
        /// 写 true 由 <see cref="CheatEventStream.SetEmergencyFlag(bool)"/> 调用，
        /// UI 据此把所有功能开关 UI 置零；读出 false 表示功能恢复正常。
        /// </summary>
        public bool EmergencyFlag
        {
            get => _accessor.ReadUInt32(CheatControlConstants.Offset_EmergencyDisable) != 0u;
            set
            {
                Thread.MemoryBarrier();
                _accessor.Write(CheatControlConstants.Offset_EmergencyDisable, value ? 1u : 0u);
            }
        }

        /// <summary>
        /// 批量操作进度百分比（0..100，R24.6）。setter 越界值钳制到合法区间，
        /// 避免 UI 在意外大数（例如 200 / -1）下出现进度条溢出或负值闪烁。
        /// </summary>
        public int BatchPercent
        {
            get => (int)_accessor.ReadUInt32(CheatControlConstants.Offset_BatchPercent);
            set
            {
                uint clamped = value <= 0 ? 0u : value >= 100 ? 100u : (uint)value;
                Thread.MemoryBarrier();
                _accessor.Write(CheatControlConstants.Offset_BatchPercent, clamped);
            }
        }

        /// <summary>
        /// 批量操作正在进行中（R24.6）。runner 在 Submit 时置 true、完成 / 取消时置 false。
        /// </summary>
        public bool BatchInProgress
        {
            get => _accessor.ReadUInt32(CheatControlConstants.Offset_BatchInProgress) != 0u;
            set
            {
                Thread.MemoryBarrier();
                _accessor.Write(CheatControlConstants.Offset_BatchInProgress, value ? 1u : 0u);
            }
        }

        /// <summary>
        /// UI 请求取消当前批量操作（R24.6）。UI 写 true → runner 在下一次 Tick 感知后
        /// 反向清零并发送 "已取消" 进度事件。
        /// </summary>
        public bool BatchCancelRequested
        {
            get => _accessor.ReadUInt32(CheatControlConstants.Offset_BatchCancelRequested) != 0u;
            set
            {
                Thread.MemoryBarrier();
                _accessor.Write(CheatControlConstants.Offset_BatchCancelRequested, value ? 1u : 0u);
            }
        }

        // ---- 释放 -----------------------------------------------------------

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            try { _accessor?.Flush(); } catch { /* ignore */ }
            try { _accessor?.Dispose(); } catch { /* ignore */ }
            try { _mmf?.Dispose(); } catch { /* ignore */ }
        }
    }
}
