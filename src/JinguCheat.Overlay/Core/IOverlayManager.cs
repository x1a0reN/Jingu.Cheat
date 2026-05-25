using System;

namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// Overlay 系统管理器接口。
    /// 负责协调所有子系统的初始化、帧更新和资源释放。
    /// </summary>
    public interface IOverlayManager : IDisposable
    {
        /// <summary>Overlay 当前是否可见</summary>
        bool IsVisible { get; }

        /// <summary>
        /// 初始化所有子系统。
        /// </summary>
        /// <param name="pluginDirectory">插件所在目录路径</param>
        /// <returns>初始化是否成功</returns>
        bool Initialize(string pluginDirectory);

        /// <summary>
        /// 切换 Overlay 显示/隐藏状态。
        /// </summary>
        /// <param name="visible">是否可见</param>
        void SetVisible(bool visible);

        /// <summary>
        /// 每帧更新，由 Unity Update 驱动。
        /// 检查热键 → 更新 Web 引擎 → 写入共享内存。
        /// </summary>
        void UpdateFrame();
    }
}
