namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// 分辨率辅助工具类。
    /// 提供分辨率 Clamp 逻辑，确保渲染尺寸在支持范围内。
    /// </summary>
    public static class ResolutionHelper
    {
        /// <summary>最小支持宽度</summary>
        public const int MinWidth = 1280;

        /// <summary>最小支持高度</summary>
        public const int MinHeight = 720;

        /// <summary>最大支持宽度</summary>
        public const int MaxWidth = 1920;

        /// <summary>最大支持高度</summary>
        public const int MaxHeight = 1080;

        /// <summary>
        /// 将输入分辨率 Clamp 到支持范围内。
        /// 低于最小值使用最小值，高于最大值使用最大值，范围内保持原值。
        /// </summary>
        /// <param name="width">输入宽度</param>
        /// <param name="height">输入高度</param>
        /// <returns>Clamp 后的 (width, height)</returns>
        public static (int Width, int Height) ClampResolution(int width, int height)
        {
            int clampedWidth = Clamp(width, MinWidth, MaxWidth);
            int clampedHeight = Clamp(height, MinHeight, MaxHeight);
            return (clampedWidth, clampedHeight);
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
