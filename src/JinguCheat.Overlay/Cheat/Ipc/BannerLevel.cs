namespace JinguCheat.Overlay.Cheat.Ipc
{
    /// <summary>
    /// 顶部 Banner 级别（IPC 事件 <c>topic = "banner"</c> 的 <c>payload.level</c>）。
    /// 与 <see cref="ToastLevel"/> 区别：Banner 常驻显示直至用户关闭，Toast 自动消失。
    /// 详见 design.md §9.3 与 R24.5 健康面板告警。
    /// </summary>
    public enum BannerLevel
    {
        /// <summary>常规通知：版本信息 / 新功能提醒。</summary>
        Info = 0,

        /// <summary>警告：游戏版本未在已知 hash 列表，部分功能可能失效。</summary>
        Warning = 1,

        /// <summary>错误：核心反射目标缺失，修改器整体降级。</summary>
        Error = 2
    }
}
