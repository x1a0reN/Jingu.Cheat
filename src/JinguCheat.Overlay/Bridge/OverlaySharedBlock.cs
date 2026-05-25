using System.Runtime.InteropServices;

namespace JinguCheat.Overlay.Bridge
{
    /// <summary>
    /// Overlay 控制命令枚举。
    /// 由 C# 端写入共享内存，Native 端读取并执行对应操作。
    /// </summary>
    public enum OverlayCommand : uint
    {
        /// <summary>无操作</summary>
        None = 0,
        /// <summary>显示 Overlay</summary>
        Show = 1,
        /// <summary>隐藏 Overlay</summary>
        Hide = 2,
        /// <summary>关闭 Overlay 系统</summary>
        Shutdown = 3
    }

    /// <summary>
    /// 渲染状态枚举。
    /// 由 Native 端写入共享内存，C# 端读取以获知当前渲染管线状态。
    /// </summary>
    public enum RenderState : uint
    {
        /// <summary>未初始化</summary>
        Uninitialized = 0,
        /// <summary>Hook 正在安装</summary>
        HookInstalling = 1,
        /// <summary>Hook 就绪，可接受渲染指令</summary>
        Ready = 2,
        /// <summary>正在渲染</summary>
        Rendering = 3,
        /// <summary>发生错误</summary>
        Error = 4,
        /// <summary>不支持的渲染 API</summary>
        UnsupportedApi = 5,
        /// <summary>已禁用（异常恢复后）</summary>
        Disabled = 6
    }

    /// <summary>
    /// 共享内存头部区域 (64 bytes)。
    /// 包含魔数、版本号和缓冲区尺寸信息。
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    public struct OverlaySharedHeader
    {
        /// <summary>魔数 0x4A475549 ("JGUI")，用于验证内存块有效性</summary>
        [FieldOffset(0)]
        public uint Magic;

        /// <summary>协议版本号 = 1</summary>
        [FieldOffset(4)]
        public uint Version;

        /// <summary>共享内存总大小（字节）</summary>
        [FieldOffset(8)]
        public uint TotalSize;

        /// <summary>单个缓冲区大小（字节）</summary>
        [FieldOffset(12)]
        public uint SingleBufferSize;

        // [16, 64) 为保留填充区域，由 Size = 64 隐式覆盖
    }

    /// <summary>
    /// 共享内存控制区域 (64 bytes)。
    /// 包含双缓冲索引、命令、状态和帧元信息。
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    public struct OverlaySharedControl
    {
        /// <summary>写入端当前使用的缓冲区索引 (0 或 1)</summary>
        [FieldOffset(0)]
        public uint WriteIndex;

        /// <summary>读取端当前使用的缓冲区索引 (0 或 1)</summary>
        [FieldOffset(4)]
        public uint ReadIndex;

        /// <summary>OverlayCommand 枚举值</summary>
        [FieldOffset(8)]
        public uint Command;

        /// <summary>RenderState 枚举值</summary>
        [FieldOffset(12)]
        public uint RenderStateValue;

        /// <summary>当前帧宽度（像素）</summary>
        [FieldOffset(16)]
        public uint FrameWidth;

        /// <summary>当前帧高度（像素）</summary>
        [FieldOffset(20)]
        public uint FrameHeight;

        /// <summary>每行字节数 (width * 4)</summary>
        [FieldOffset(24)]
        public uint FrameStride;

        /// <summary>帧序列号（递增，用于检测新帧）</summary>
        [FieldOffset(28)]
        public uint FrameSequence;

        /// <summary>Overlay 是否可见 (0 = 隐藏, 1 = 可见)</summary>
        [FieldOffset(32)]
        public uint Visible;

        // [36, 64) 为 reserved[7]，由 Size = 64 隐式覆盖
    }

    /// <summary>
    /// 共享内存完整布局 (128 bytes 头部 + 控制区)。
    /// <para>
    /// 内存布局:
    ///   [0,   64)   - OverlaySharedHeader (头部)
    ///   [64,  128)  - OverlaySharedControl (控制区)
    ///   [128, 128 + singleBufferSize)                        - Buffer[0] 帧数据
    ///   [128 + singleBufferSize, 128 + singleBufferSize * 2) - Buffer[1] 帧数据
    /// </para>
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    public struct OverlaySharedBlock
    {
        /// <summary>头部区域 (64 bytes)</summary>
        [FieldOffset(0)]
        public OverlaySharedHeader Header;

        /// <summary>控制区域 (64 bytes)</summary>
        [FieldOffset(64)]
        public OverlaySharedControl Control;
    }

    /// <summary>
    /// 共享内存常量定义。
    /// </summary>
    public static class OverlaySharedConstants
    {
        /// <summary>共享内存魔数 "JGUI" (0x4A475549)</summary>
        public const uint Magic = 0x4A475549;

        /// <summary>协议版本号</summary>
        public const uint Version = 1;

        /// <summary>单个缓冲区大小 (1920 * 1080 * 4 = 8,294,400 bytes)</summary>
        public const uint SingleBufferSize = 1920 * 1080 * 4;

        /// <summary>共享内存总大小 (128 + 8,294,400 * 2 = 16,588,928 bytes, ~15.8 MB)</summary>
        public const uint TotalSize = DataOffset + SingleBufferSize * 2;

        /// <summary>帧数据区起始偏移量 (128 bytes)</summary>
        public const uint DataOffset = 128;
    }
}
