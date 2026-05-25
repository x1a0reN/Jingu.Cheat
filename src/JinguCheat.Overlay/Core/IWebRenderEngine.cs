using System;

namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// Web 离屏渲染引擎接口。
    /// 负责加载 HTML、执行 JS、生成 BGRA8 位图帧。
    /// </summary>
    public interface IWebRenderEngine : IDisposable
    {
        /// <summary>当前渲染宽度（像素）</summary>
        int Width { get; }

        /// <summary>当前渲染高度（像素）</summary>
        int Height { get; }

        /// <summary>自上次获取后是否有新帧可用</summary>
        bool HasNewFrame { get; }

        /// <summary>
        /// 初始化渲染引擎并加载 HTML 文件。
        /// </summary>
        /// <param name="htmlPath">HTML 文件路径</param>
        /// <param name="width">初始渲染宽度</param>
        /// <param name="height">初始渲染高度</param>
        /// <returns>初始化是否成功</returns>
        bool Initialize(string htmlPath, int width, int height);

        /// <summary>
        /// 调整离屏渲染尺寸。
        /// </summary>
        /// <param name="width">新宽度</param>
        /// <param name="height">新高度</param>
        void Resize(int width, int height);

        /// <summary>
        /// 获取当前帧 BGRA8 数据指针。
        /// </summary>
        /// <returns>指向 BGRA8 像素数据的非托管内存指针</returns>
        IntPtr GetFrameBuffer();

        /// <summary>
        /// 向 Web 引擎发送鼠标事件。
        /// </summary>
        /// <param name="type">鼠标事件类型</param>
        /// <param name="x">本地坐标 X</param>
        /// <param name="y">本地坐标 Y</param>
        /// <param name="delta">滚轮增量（仅 MouseWheel 时有效）</param>
        void SendMouseEvent(MouseEventType type, int x, int y, int delta);

        /// <summary>
        /// 向 Web 引擎发送键盘事件。
        /// </summary>
        /// <param name="type">键盘事件类型</param>
        /// <param name="keyCode">按键码</param>
        void SendKeyEvent(KeyEventType type, int keyCode);
    }
}
