using JinguCheat.Overlay.Core;

namespace JinguCheat.Overlay.Input
{
    /// <summary>
    /// 输入路由器实现。
    /// 负责命中测试、屏幕坐标到面板本地坐标的转换、焦点管理、键盘事件路由。
    /// </summary>
    public class InputRouter : IInputRouter
    {
        private float _left;
        private float _top;
        private float _right;
        private float _bottom;

        private readonly IWebRenderEngine _webEngine;
        private readonly int _toggleKeyCode;

        private bool _isVisible;

        /// <summary>Overlay 当前是否可见。设为 false 时自动清除焦点（Req 7.8）。</summary>
        public bool IsVisible
        {
            get => _isVisible;
            set
            {
                _isVisible = value;
                if (!value)
                {
                    ClearFocus();
                }
            }
        }

        /// <inheritdoc />
        public bool HasFocus { get; private set; }

        /// <summary>
        /// 创建 InputRouter 实例。
        /// </summary>
        /// <param name="webEngine">Web 渲染引擎引用，用于转发输入事件</param>
        /// <param name="toggleKeyCode">Toggle 热键的 keyCode 值</param>
        public InputRouter(IWebRenderEngine webEngine, int toggleKeyCode)
        {
            _webEngine = webEngine;
            _toggleKeyCode = toggleKeyCode;
        }

        /// <inheritdoc />
        public bool HitTest(float screenX, float screenY)
        {
            return screenX >= _left && screenX <= _right
                && screenY >= _top && screenY <= _bottom;
        }

        /// <inheritdoc />
        public (float x, float y) ScreenToLocal(float screenX, float screenY)
        {
            return (screenX - _left, screenY - _top);
        }

        /// <inheritdoc />
        public bool ProcessMouseEvent(MouseEventType type, float screenX, float screenY, int delta)
        {
            // 规则 1: Overlay 不可见时，所有鼠标事件放行给游戏（Req 7.4）
            if (!IsVisible)
            {
                return false;
            }

            // 规则 2: 命中测试
            bool hit = HitTest(screenX, screenY);

            if (hit)
            {
                // 命中面板区域：转换坐标并转发给 Web 引擎（Req 7.2, 7.3）
                var (localX, localY) = ScreenToLocal(screenX, screenY);
                _webEngine?.SendMouseEvent(type, (int)localX, (int)localY, delta);

                // MouseDown 命中面板时获取焦点（Req 7.7）
                if (type == MouseEventType.MouseDown)
                {
                    HasFocus = true;
                }

                // 事件被拦截，不传递给游戏（Req 7.3）
                return true;
            }
            else
            {
                // 未命中面板区域：MouseDown 时失去焦点（Req 7.7）
                if (type == MouseEventType.MouseDown)
                {
                    HasFocus = false;
                }

                // 事件放行给游戏（Req 7.1）
                return false;
            }
        }

        /// <inheritdoc />
        public KeyRouteResult ProcessKeyEvent(KeyEventType type, int keyCode)
        {
            // 规则 1: Toggle 热键始终由插件捕获，不传递给游戏或 Web
            if (keyCode == _toggleKeyCode)
            {
                return KeyRouteResult.Captured;
            }

            // 规则 2: Overlay 不可见时，所有按键放行给游戏
            if (!IsVisible)
            {
                return KeyRouteResult.PassToGame;
            }

            // 规则 3: Overlay 可见且面板有焦点时，转发给 Web 引擎
            if (HasFocus)
            {
                _webEngine?.SendKeyEvent(type, keyCode);
                return KeyRouteResult.ForwardToWeb;
            }

            // 规则 4: Overlay 可见但面板无焦点时，放行给游戏
            return KeyRouteResult.PassToGame;
        }

        /// <inheritdoc />
        public void SetOverlayRect(float left, float top, float right, float bottom)
        {
            _left = left;
            _top = top;
            _right = right;
            _bottom = bottom;
        }

        /// <inheritdoc />
        public void ClearFocus()
        {
            HasFocus = false;
        }

        /// <summary>
        /// 设置面板焦点状态。
        /// </summary>
        /// <param name="hasFocus">是否拥有焦点</param>
        internal void SetFocus(bool hasFocus)
        {
            HasFocus = hasFocus;
        }
    }
}
