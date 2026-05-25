using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Bridge;
using Xunit;

namespace JinguCheat.Overlay.Tests.Properties
{
    /// <summary>
    /// Property 3: 帧数据大小约束
    /// 验证有效分辨率范围内 width * height * 4 ≤ 8,294,400
    /// **Validates: Requirements 5.2**
    /// </summary>
    public class FrameDataSizePropertyTests
    {
        /// <summary>
        /// 生成有效分辨率范围内的宽度 [1280, 1920]
        /// </summary>
        private static Arbitrary<int> ValidWidth()
        {
            return Gen.Choose(1280, 1920).ToArbitrary();
        }

        /// <summary>
        /// 生成有效分辨率范围内的高度 [720, 1080]
        /// </summary>
        private static Arbitrary<int> ValidHeight()
        {
            return Gen.Choose(720, 1080).ToArbitrary();
        }

        /// <summary>
        /// Feature: jingu-cheat-overlay, Property 3: 帧数据大小约束
        /// 
        /// 对于任意有效分辨率 (width ∈ [1280, 1920], height ∈ [720, 1080])，
        /// 单帧 BGRA8 数据大小 width * height * 4 不超过 SingleBufferSize (8,294,400 bytes)。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(FrameDataSizeArbitraries) })]
        public Property FrameDataSize_NeverExceeds_SingleBufferSize(ValidResolution resolution)
        {
            var width = resolution.Width;
            var height = resolution.Height;
            var frameSize = (long)width * height * 4;

            return (frameSize <= OverlaySharedConstants.SingleBufferSize)
                .Label($"Feature: jingu-cheat-overlay, Property 3: 帧数据大小约束")
                .Label($"width={width}, height={height}, frameSize={frameSize}, limit={OverlaySharedConstants.SingleBufferSize}");
        }

        /// <summary>
        /// 验证最大分辨率 (1920x1080) 的帧数据大小恰好等于 SingleBufferSize。
        /// 这确认了缓冲区大小常量的正确性。
        /// </summary>
        [Fact]
        public void MaxResolution_FrameSize_Equals_SingleBufferSize()
        {
            const int maxWidth = 1920;
            const int maxHeight = 1080;
            const int bytesPerPixel = 4;

            var frameSize = maxWidth * maxHeight * bytesPerPixel;

            Assert.Equal((int)OverlaySharedConstants.SingleBufferSize, frameSize);
            Assert.Equal(8_294_400, frameSize);
        }
    }

    /// <summary>
    /// 表示有效分辨率范围内的分辨率值。
    /// </summary>
    public struct ValidResolution
    {
        public int Width { get; set; }
        public int Height { get; set; }

        public override string ToString() => $"({Width}x{Height})";
    }

    /// <summary>
    /// FsCheck Arbitrary 提供器，生成有效分辨率范围内的随机分辨率。
    /// </summary>
    public static class FrameDataSizeArbitraries
    {
        public static Arbitrary<ValidResolution> ValidResolution()
        {
            var gen = from width in Gen.Choose(1280, 1920)
                      from height in Gen.Choose(720, 1080)
                      select new ValidResolution { Width = width, Height = height };

            return gen.ToArbitrary();
        }
    }
}
