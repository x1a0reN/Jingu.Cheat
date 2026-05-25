// -----------------------------------------------------------------------------
// CheatControlConstants.cs
//
// CheatControlBlock 共享段协议常量在 WebHost 进程的副本。
// 与 src/JinguCheat.Overlay/Cheat/Ipc/CheatControlBlock.cs 中的同名常量保持一致：
//
//   - SegmentName / Magic / Version 与游戏侧完全一致，否则 OpenExisting 后做版本/魔数
//     校验时会报错。
//   - 三段 ring 的 offset 与 size 用 const 固化，避免 WebHost 反过来读 header 还要做
//     一次额外的同步握手；游戏侧首启者用同样常量初始化共享段，WebHost 直接按这些
//     偏移构造 RingBuffer 即可。
//
// 之所以单独拷一份而不是引用 Overlay 程序集：Overlay 跑在 Unity Mono 精简版上，
// 项目结构里 JinguCheat.Overlay.csproj 用的是 net472 + Unity 引用，与 WebHost 的
// 纯 .NET Framework 4.7.2 + CefSharp.OffScreen 不兼容（互相依赖会拖一堆 Unity 引用
// 进来），所以两边各自维护一份小到 100 行以内的常量定义。任何协议字段调整都必须
// 同步改动两侧。
// -----------------------------------------------------------------------------

namespace JinguCheat.WebHost.Ipc
{
    /// <summary>
    /// CheatControlBlock 协议常量（命名段、魔数、布局偏移），副本来源于
    /// <c>JinguCheat.Overlay.Cheat.Ipc.CheatControlConstants</c>。
    /// 任何字段调整必须两侧同步。
    /// </summary>
    internal static class CheatControlConstants
    {
        /// <summary>命名共享段名（与游戏侧一致，<c>Local\</c> 前缀防止跨 Session 冲突）。</summary>
        public const string SegmentName = @"Local\JinguCheat.Cheat.Control";

        /// <summary>共享段魔数。值固定为 0x42434A43，与 design.md §9.2 一致。</summary>
        public const uint Magic = 0x42434A43;

        /// <summary>协议版本号。</summary>
        public const uint Version = 1;

        /// <summary>请求 ring payload 容量：2MB。</summary>
        public const uint ReqRingSize = 2u * 1024u * 1024u;

        /// <summary>响应 ring payload 容量：2MB。</summary>
        public const uint RespRingSize = 2u * 1024u * 1024u;

        /// <summary>事件 ring payload 容量：4MB。</summary>
        public const uint EventRingSize = 4u * 1024u * 1024u;

        /// <summary>
        /// 共享段总容量：9MB（三段 8MB payload + 元数据 + 余量，对齐到 1MB）。
        /// 与 Overlay 端 <c>CheatControlConstants.TotalSize</c> 保持一致。
        /// </summary>
        public const long TotalSize = 9L * 1024L * 1024L;

        /// <summary>CheatControlHeader 字节大小：13 个 uint × 4 + 6 个 reserved uint × 4 = 76。</summary>
        public const int ControlHeaderSize = 76;

        /// <summary>RingHeader 字节大小：8 + 8 + 4 + 4 = 24。</summary>
        public const int RingHeaderSize = 24;

        /// <summary>CheatFrameHeader 字节大小：4 × 4 = 16。</summary>
        public const int FrameHeaderSize = 16;

        /// <summary>请求 ring 在共享段中的起始偏移（包含 RingHeader）。</summary>
        public const uint ReqRingOffset = ControlHeaderSize;

        /// <summary>响应 ring 起始偏移：紧跟在请求 ring 之后。</summary>
        public const uint RespRingOffset = ReqRingOffset + RingHeaderSize + ReqRingSize;

        /// <summary>事件 ring 起始偏移：紧跟在响应 ring 之后。</summary>
        public const uint EventRingOffset = RespRingOffset + RingHeaderSize + RespRingSize;

        // ---- CheatControlHeader 字段绝对偏移（用于读取 batch / emergency 等共享标志） ----

        public const long Offset_Magic = 0;
        public const long Offset_Version = 4;
        public const long Offset_TotalSize = 8;
        public const long Offset_ReqRingOffset = 12;
        public const long Offset_ReqRingSize = 16;
        public const long Offset_RespRingOffset = 20;
        public const long Offset_RespRingSize = 24;
        public const long Offset_EventRingOffset = 28;
        public const long Offset_EventRingSize = 32;
        public const long Offset_BatchInProgress = 36;
        public const long Offset_BatchPercent = 40;
        public const long Offset_BatchCancelRequested = 44;
        public const long Offset_EmergencyDisable = 48;

        // ---- RingHeader 字段相对偏移 ----

        public const int RingOffset_WriteSeq = 0;
        public const int RingOffset_ReadSeq = 8;
        public const int RingOffset_Capacity = 16;
        public const int RingOffset_Reserved = 20;

        // ---- 帧 kind 值（与 CheatRequest 中 KindRequest / KindResponse / KindEvent 一致） ----

        /// <summary>请求帧。</summary>
        public const uint KindRequest = 0;

        /// <summary>响应帧。</summary>
        public const uint KindResponse = 1;

        /// <summary>事件帧（服务器主动推送）。</summary>
        public const uint KindEvent = 2;
    }
}
