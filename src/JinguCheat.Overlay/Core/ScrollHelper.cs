using System;

namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// 滚动位置计算工具类。
    /// 提供 clamped scroll 逻辑，确保滚动位置始终在有效范围内。
    /// </summary>
    public static class ScrollHelper
    {
        /// <summary>
        /// 每个滚轮刻度的滚动像素数。
        /// </summary>
        public const int PixelsPerDelta = 48;

        /// <summary>
        /// 计算滚动后的新位置，结果被 clamp 到 [0, max(0, contentHeight - viewHeight)] 范围内。
        /// </summary>
        /// <param name="currentScrollY">当前滚动位置（像素）</param>
        /// <param name="contentHeight">内容总高度（像素）</param>
        /// <param name="viewHeight">可视区域高度（像素）</param>
        /// <param name="delta">滚轮方向（正值向下滚动，负值向上滚动）</param>
        /// <returns>clamp 后的新滚动位置</returns>
        public static double ComputeScrollPosition(double currentScrollY, double contentHeight, double viewHeight, int delta)
        {
            double newScrollY = currentScrollY + delta * PixelsPerDelta;
            double maxScroll = Math.Max(0.0, contentHeight - viewHeight);
            return Clamp(newScrollY, 0.0, maxScroll);
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
