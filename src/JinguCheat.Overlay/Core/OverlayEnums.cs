namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// Overlay 控制命令枚举。
    /// 用于 C# 端向 Native 端发送控制指令。
    /// </summary>
    public enum OverlayCommand : uint
    {
        None = 0,
        Show = 1,
        Hide = 2,
        Shutdown = 3
    }

    /// <summary>
    /// Native 渲染层状态枚举。
    /// 用于 Native 端向 C# 端报告当前渲染状态。
    /// </summary>
    public enum RenderState : uint
    {
        Uninitialized = 0,
        HookInstalling = 1,
        Ready = 2,
        Rendering = 3,
        Error = 4,
        UnsupportedApi = 5,
        Disabled = 6
    }

    /// <summary>
    /// 鼠标事件类型枚举。
    /// </summary>
    public enum MouseEventType
    {
        MouseDown,
        MouseUp,
        MouseMove,
        MouseWheel
    }

    /// <summary>
    /// 键盘事件类型枚举。
    /// </summary>
    public enum KeyEventType
    {
        KeyDown,
        KeyUp
    }

    /// <summary>
    /// 键盘事件路由决策结果。
    /// </summary>
    public enum KeyRouteResult
    {
        /// <summary>事件被插件捕获（如 Toggle 热键），不传递给游戏或 Web</summary>
        Captured,

        /// <summary>事件转发给 Web 渲染引擎处理</summary>
        ForwardToWeb,

        /// <summary>事件放行给游戏输入系统</summary>
        PassToGame
    }
}
