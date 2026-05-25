using System;

namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// 帧率限制器。
    /// <para>
    /// 16.67ms 间隔 = 60fps；UI 拖拽要保证跟手，30fps 视觉粘滞明显。
    /// </para>
    /// <para>
    /// <b>不使用 <see cref="System.Diagnostics.Stopwatch"/></b>：Unity China 精简版
    /// 把它的 <c>Stop</c> / <c>Reset</c> / <c>Restart</c> / <c>StartNew</c> / <c>IsRunning</c>
    /// 都 strip 了，留下的 API 不足以正确驱动一个秒表。改用
    /// <see cref="UnityEngine.Time.realtimeSinceStartup"/>。
    /// </para>
    /// </summary>
    public class FrameRateLimiter
    {
        // 16.67ms 间隔 = 60fps。这是 CefSharp 126 / CEF 内核对离屏渲染的硬上限,
        // BrowserSettings.WindowlessFrameRate 与 IBrowserHost.WindowlessFrameRate 都不能突破。
        // 游戏侧帧拷贝节奏与 web 端实际帧率对齐,避免主线程空转或漏帧。
        // 想要更高刷新率必须切换渲染管线（如 D3D11 直接命令缓冲），不在本期范围。
        public const double MinFrameIntervalMs = 16.67;

        private double _lastUpdateTimeMs = -MinFrameIntervalMs; // 首帧立即允许

        /// <summary>
        /// 时钟提供器，单元测试通过此注入虚拟时钟避免依赖 <c>UnityEngine.Time</c>。
        /// 默认走 <see cref="UnityEngine.Time.realtimeSinceStartup"/>，需在游戏内运行。
        /// </summary>
        internal Func<double> NowMsProvider { get; set; } = DefaultNowMs;

        public bool ShouldUpdate()
        {
            double currentTimeMs = NowMsProvider();
            return (currentTimeMs - _lastUpdateTimeMs) >= MinFrameIntervalMs;
        }

        public void MarkUpdated()
        {
            _lastUpdateTimeMs = NowMsProvider();
        }

        public bool ShouldUpdateFrame(bool hasNewFrame)
        {
            if (!hasNewFrame) return false;
            return ShouldUpdate();
        }

        public void Reset()
        {
            _lastUpdateTimeMs = -MinFrameIntervalMs;
        }

        private static double DefaultNowMs()
        {
            // realtimeSinceStartup 是 float 秒值；× 1000 转毫秒
            return UnityEngine.Time.realtimeSinceStartup * 1000.0;
        }

        public static bool ShouldUpdateAtElapsed(double elapsedMs) => elapsedMs >= MinFrameIntervalMs;

        public static bool ShouldUpdateFrameAtElapsed(double elapsedMs, bool hasNewFrame)
        {
            if (!hasNewFrame) return false;
            return elapsedMs >= MinFrameIntervalMs;
        }
    }
}
