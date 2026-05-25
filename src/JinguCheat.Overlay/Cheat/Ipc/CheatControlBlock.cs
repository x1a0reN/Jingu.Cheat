using System.Runtime.InteropServices;

namespace JinguCheat.Overlay.Cheat.Ipc
{
    // -------------------------------------------------------------------------
    // CheatControlBlock 共享段布局，详见 design.md §9.2。
    //
    // 重要设计取舍：
    //   1) 全部结构使用 LayoutKind.Sequential + Pack = 1，字节布局与 C++ 端
    //      `#pragma pack(push, 1)` 等价；C# 与未来可能存在的 native 实现共享段时
    //      不会因为对齐 padding 不一致而错位。
    //   2) 字段名采用大驼峰（CLR 习惯），与 design.md §9.2 中 C++ 字段一一对应：
    //      `magic ↔ Magic`、`writeSeq ↔ WriteSeq`、`correlationId ↔ CorrelationId`。
    //   3) 不暴露内嵌的 reserved 数组——StructLayout 手册建议固定大小 array 字段
    //      须用 `[MarshalAs(UnmanagedType.ByValArray, SizeConst = ...)]`，但这会让
    //      struct 不再是 blittable 影响 MemoryMappedViewAccessor 直接读写。
    //      因此把 reserved[6] 拆成 6 个独立 uint 字段（语义上等价、布局完全相同）。
    // -------------------------------------------------------------------------

    /// <summary>
    /// CheatControlBlock 头部（76 字节，紧凑布局）。
    /// 占据共享段起始位置 [0, sizeof(CheatControlHeader))，后面紧跟三个 ring。
    /// 详见 design.md §9.2。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct CheatControlHeader
    {
        /// <summary>魔数 <see cref="CheatControlConstants.Magic"/> = 0x42434A43。</summary>
        public uint Magic;

        /// <summary>协议版本号，当前固定为 1。</summary>
        public uint Version;

        /// <summary>共享段总大小（字节，应等于 <see cref="CheatControlConstants.TotalSize"/>）。</summary>
        public uint TotalSize;

        /// <summary>请求 ring 起始偏移量（包含 <see cref="RingHeader"/>）。</summary>
        public uint ReqRingOffset;

        /// <summary>请求 ring payload 容量（不含 RingHeader），应等于 2MB。</summary>
        public uint ReqRingSize;

        /// <summary>响应 ring 起始偏移量（包含 RingHeader）。</summary>
        public uint RespRingOffset;

        /// <summary>响应 ring payload 容量，应等于 2MB。</summary>
        public uint RespRingSize;

        /// <summary>事件 ring 起始偏移量（包含 RingHeader）。</summary>
        public uint EventRingOffset;

        /// <summary>事件 ring payload 容量，应等于 4MB。</summary>
        public uint EventRingSize;

        /// <summary>批量操作正在进行（0/1，volatile，由 BatchOperationRunner 维护）。</summary>
        public uint BatchInProgress;

        /// <summary>批量操作进度百分比（0..100）。</summary>
        public uint BatchPercent;

        /// <summary>UI 请求取消当前批量操作（写 1 由 runner 感知）。</summary>
        public uint BatchCancelRequested;

        /// <summary>紧急关闭标志（写 1 由 EmergencyDisable 触发，UI 据此把所有开关归零）。</summary>
        public uint EmergencyDisable;

        // ---- reserved[6]：24 字节预留，便于后续扩展协议而不破坏布局 -------
        public uint Reserved0;
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
        public uint Reserved5;
    }

    /// <summary>
    /// 单个 ring 的头部（24 字节），后面紧跟 <see cref="Capacity"/> 字节 payload。
    /// </summary>
    /// <remarks>
    /// writeSeq / readSeq 都是无界单调自增计数器，物理偏移 = seq % capacity。
    /// 读端通过比较 readSeq &lt; writeSeq 判断有新帧；详见 design.md §9.2。
    /// </remarks>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct RingHeader
    {
        /// <summary>累计写入字节数（单调自增，永不回卷）。</summary>
        public ulong WriteSeq;

        /// <summary>累计读取字节数（单调自增）。</summary>
        public ulong ReadSeq;

        /// <summary>payload 总容量（字节）。</summary>
        public uint Capacity;

        /// <summary>预留字段（保持 8 字节对齐边界，便于 native 端按 16 字节读 header 前 16 字节）。</summary>
        public uint Reserved;
    }

    /// <summary>
    /// 单帧统一头（16 字节），帧体 UTF-8 JSON 紧跟其后。
    /// 详见 design.md §9.3。已在 <see cref="CheatRequest"/> / <see cref="CheatResponse"/> 中复用。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct CheatFrameHeader
    {
        /// <summary>包含 header + body 的总字节数。</summary>
        public uint Length;

        /// <summary>帧类型：0=Request, 1=Response, 2=Event。</summary>
        public uint Kind;

        /// <summary>请求 / 响应配对 Id（事件帧固定 0）。</summary>
        public uint CorrelationId;

        /// <summary>预留字段。</summary>
        public uint Reserved;
    }

    /// <summary>
    /// CheatControlBlock 协议常量（魔数、命名段、容量、偏移）。
    /// </summary>
    public static class CheatControlConstants
    {
        /// <summary>
        /// 共享段魔数。值固定为 <c>0x42434A43</c>，与 design.md §9.2 一致。
        /// 注：字面 'JCCB' 的 ASCII 推导值为 0x4A434342，design 给出的 0x42434A43
        /// 是按"低字节优先"逆序排布（'B','C','J','C'）。本项目以 design 文档为准，
        /// 不做 ASCII 推导，保证 C# 与可能的 native 实现共用同一个常量。
        /// </summary>
        public const uint Magic = 0x42434A43;

        /// <summary>协议版本号。</summary>
        public const uint Version = 1;

        /// <summary>
        /// 默认命名段。<c>Local\</c> 是 Windows 命名空间前缀，限制在当前 Session 内可见，
        /// 防止全局名冲突，也避免 Session 0 隔离导致的失败（详见 §9.1）。
        /// </summary>
        public const string SegmentName = @"Local\JinguCheat.Cheat.Control";

        /// <summary>请求 ring payload 容量：2MB。</summary>
        public const uint ReqRingSize = 2u * 1024u * 1024u;

        /// <summary>响应 ring payload 容量：2MB。</summary>
        public const uint RespRingSize = 2u * 1024u * 1024u;

        /// <summary>事件 ring payload 容量：4MB。</summary>
        public const uint EventRingSize = 4u * 1024u * 1024u;

        /// <summary>
        /// 共享段总容量：9MB。
        /// 注：design.md / tasks.md 中描述的 "8MB" 指的是三段 ring payload 总量
        /// （2MB + 2MB + 4MB = 8MB）。但还需要额外容纳 <see cref="ControlHeaderSize"/>(76)
        /// + 3 × <see cref="RingHeaderSize"/>(24) = 148 字节的元数据，因此实际分配
        /// 向上对齐到 9MB（同时保留约 1MB 余量便于后续协议扩展，不破坏 ring 偏移）。
        /// 该取舍仅影响 MemoryMappedFile 实际申请大小，不改变 §9.2 中三段 ring 的语义。
        /// </summary>
        public const long TotalSize = 9L * 1024L * 1024L;

        /// <summary>
        /// CheatControlHeader 的字节大小（76 字节）。
        /// 用 const int 固化是为了避免 <see cref="Marshal.SizeOf(System.Type)"/> 在某些
        /// .NET Framework 4.7.2 路径上把 Pack=1 + ulong 字段算成对齐大小（24→32 之类）
        /// 的潜在差异——这里手算更稳，并由 <c>CheatSharedSegmentTests</c> 反向校验。
        /// 计算：13 个 uint × 4 + 6 个 reserved uint × 4 = 76。
        /// </summary>
        public const int ControlHeaderSize = 76;

        /// <summary>RingHeader 字节大小（24 字节）：8 + 8 + 4 + 4。</summary>
        public const int RingHeaderSize = 24;

        /// <summary>CheatFrameHeader 字节大小（16 字节）：4 × 4。与 <see cref="CheatRequest.HeaderSize"/> 保持一致。</summary>
        public const int FrameHeaderSize = 16;

        /// <summary>请求 ring 在共享段中的起始偏移（包含 RingHeader）。</summary>
        public const uint ReqRingOffset = ControlHeaderSize;

        /// <summary>响应 ring 起始偏移：紧跟在请求 ring（RingHeader + payload）之后。</summary>
        public const uint RespRingOffset = ReqRingOffset + RingHeaderSize + ReqRingSize;

        /// <summary>事件 ring 起始偏移：紧跟在响应 ring 之后。</summary>
        public const uint EventRingOffset = RespRingOffset + RingHeaderSize + RespRingSize;

        // CheatControlHeader 内各字段的绝对偏移（字段级读写 fast path）
        internal const long Offset_Magic = 0;
        internal const long Offset_Version = 4;
        internal const long Offset_TotalSize = 8;
        internal const long Offset_ReqRingOffset = 12;
        internal const long Offset_ReqRingSize = 16;
        internal const long Offset_RespRingOffset = 20;
        internal const long Offset_RespRingSize = 24;
        internal const long Offset_EventRingOffset = 28;
        internal const long Offset_EventRingSize = 32;
        internal const long Offset_BatchInProgress = 36;
        internal const long Offset_BatchPercent = 40;
        internal const long Offset_BatchCancelRequested = 44;
        internal const long Offset_EmergencyDisable = 48;
        // reserved[6] 起始偏移 52，结束偏移 76（不直接读写）

        // RingHeader 字段相对于 ring 起始的偏移
        internal const int RingOffset_WriteSeq = 0;
        internal const int RingOffset_ReadSeq = 8;
        internal const int RingOffset_Capacity = 16;
        internal const int RingOffset_Reserved = 20;
    }
}
