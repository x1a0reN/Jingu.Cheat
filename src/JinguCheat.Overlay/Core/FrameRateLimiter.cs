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
        // R9.4 / R5.4：Web 渲染帧率上限 30fps，间隔 33.33ms。
        // 之前误写成 16.67（60fps）导致间隔 < 33.33 也允许更新，与需求不一致。
        public const double MinFrameIntervalMs = 33.33;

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
