namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// 输入路由接口。
    /// 负责命中测试、坐标转换、输入事件拦截与转发。
    /// </summary>
    public interface IInputRouter
    {
        /// <summary>Cheat_Panel 当前是否拥有焦点</summary>
        bool HasFocus { get; }

        /// <summary>
        /// 命中测试：判断屏幕坐标是否落在 Overlay 面板区域内。
        /// </summary>
        /// <param name="screenX">屏幕坐标 X</param>
        /// <param name="screenY">屏幕坐标 Y</param>
        /// <returns>坐标是否在面板区域内</returns>
        bool HitTest(float screenX, float screenY);

        /// <summary>
        /// 将屏幕坐标转换为面板本地坐标（原点为面板左上角）。
        /// </summary>
        /// <param name="screenX">屏幕坐标 X</param>
        /// <param name="screenY">屏幕坐标 Y</param>
        /// <returns>面板本地坐标 (x, y)</returns>
        (float x, float y) ScreenToLocal(float screenX, float screenY);

        /// <summary>
        /// 处理鼠标事件：命中时转发给 Web 引擎并拦截，未命中时放行给游戏。
        /// </summary>
        /// <param name="type">鼠标事件类型</param>
        /// <param name="screenX">屏幕坐标 X</param>
        /// <param name="screenY">屏幕坐标 Y</param>
        /// <param name="delta">滚轮增量</param>
        /// <returns>true 表示事件已被拦截（命中面板），false 表示事件应传递给游戏</returns>
        bool ProcessMouseEvent(MouseEventType type, float screenX, float screenY, int delta);

        /// <summary>
        /// 处理键盘事件：根据可见状态、焦点状态和 toggleKey 决定路由。
        /// </summary>
        /// <param name="type">键盘事件类型</param>
        /// <param name="keyCode">按键码</param>
        /// <returns>路由决策结果</returns>
        KeyRouteResult ProcessKeyEvent(KeyEventType type, int keyCode);

        /// <summary>
        /// 设置 Overlay 面板的屏幕矩形区域。
        /// </summary>
        /// <param name="left">左边界</param>
        /// <param name="top">上边界</param>
        /// <param name="right">右边界</param>
        /// <param name="bottom">下边界</param>
        void SetOverlayRect(float left, float top, float right, float bottom);

        /// <summary>
        /// 清除面板焦点状态。
        /// </summary>
        void ClearFocus();
    }
}
