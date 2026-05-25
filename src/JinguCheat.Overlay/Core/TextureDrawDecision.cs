using System;

namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// 纹理绘制决策工具类。
    /// 判断当前纹理状态是否满足绘制条件，不满足时应跳过绘制以避免修改 GPU 状态。
    /// </summary>
    public static class TextureDrawDecision
    {
        /// <summary>
        /// 判断是否应执行纹理绘制。
        /// 当纹理指针为空、宽度为 0 或高度为 0 时返回 false（跳过绘制）。
        /// </summary>
        /// <param name="texturePtr">纹理资源指针</param>
        /// <param name="width">纹理宽度（像素）</param>
        /// <param name="height">纹理高度（像素）</param>
        /// <returns>true 表示应执行绘制，false 表示应跳过</returns>
        public static bool ShouldDraw(IntPtr texturePtr, uint width, uint height)
        {
            if (texturePtr == IntPtr.Zero)
                return false;

            if (width == 0)
                return false;

            if (height == 0)
                return false;

            return true;
        }
    }
}
