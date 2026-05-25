using System;

namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// 共享内存桥接接口。
    /// 管理双缓冲共享内存，将位图帧写入供 Native 端读取。
    /// </summary>
    public interface ISharedMemoryBridge : IDisposable
    {
        /// <summary>
        /// 初始化共享内存区域。
        /// 分配双缓冲共享内存（maxWidth * maxHeight * 4 * 2 + 头部）。
        /// </summary>
        /// <param name="maxWidth">最大支持宽度</param>
        /// <param name="maxHeight">最大支持高度</param>
        /// <returns>初始化是否成功</returns>
        bool Initialize(int maxWidth, int maxHeight);

        /// <summary>
        /// 将 BGRA8 帧数据写入当前写缓冲区，并原子切换缓冲区索引。
        /// </summary>
        /// <param name="bgraData">指向 BGRA8 像素数据的指针</param>
        /// <param name="width">帧宽度</param>
        /// <param name="height">帧高度</param>
        /// <param name="stride">每行字节数（通常为 width * 4）</param>
        void WriteFrame(IntPtr bgraData, int width, int height, int stride);

        /// <summary>
        /// 设置控制命令（Show/Hide/Shutdown）。
        /// </summary>
        /// <param name="command">要发送的命令</param>
        void SetCommand(OverlayCommand command);

        /// <summary>
        /// 读取 Native 端当前渲染状态。
        /// </summary>
        /// <returns>当前渲染状态</returns>
        RenderState ReadState();
    }
}
