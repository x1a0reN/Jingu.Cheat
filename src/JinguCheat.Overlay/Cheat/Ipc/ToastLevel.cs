namespace JinguCheat.Overlay.Cheat.Ipc
{
    /// <summary>
    /// Toast 提示级别（IPC 事件 <c>topic = "toast"</c> 的 <c>payload.level</c>）。
    /// 详见 design.md §9.3 帧格式与 §9.4 事件流速率控制表。
    /// </summary>
    public enum ToastLevel
    {
        /// <summary>常规反馈：操作成功 / 状态切换提示。</summary>
        Info = 0,

        /// <summary>警告：可继续使用但需要用户注意（如"修改器繁忙"、"游戏版本可能不兼容"）。</summary>
        Warning = 1,

        /// <summary>错误：模块抛异常被熔断 / IPC 帧解析失败 / 反射符号缺失。</summary>
        Error = 2
    }
}
