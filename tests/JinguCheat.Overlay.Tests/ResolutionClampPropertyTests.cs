using System;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Core;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// ResolutionHelper 分辨率 Clamp 属性测试。
    /// 使用 FsCheck 验证分辨率 Clamp 不变量。
    /// </summary>
    public class ResolutionClampPropertyTests
    {
        /// <summary>
        /// **Validates: Requirements 4.3, 4.7, 4.8**
        /// Property 1: 分辨率 Clamp 不变量
        /// 对任意输入分辨率 (width, height)，ClampResolution 输出始终满足：
        /// 1280 ≤ outWidth ≤ 1920 且 720 ≤ outHeight ≤ 1080。
        /// </summary>
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(ResolutionInputArbitrary) })]
        public Property OutputAlwaysWithinBounds(ResolutionInput input)
        {
            var (outWidth, outHeight) = ResolutionHelper.ClampResolution(input.Width, input.Height);

            bool widthInBounds = outWidth >= ResolutionHelper.MinWidth && outWidth <= ResolutionHelper.MaxWidth;
            bool heightInBounds = outHeight >= ResolutionHelper.MinHeight && outHeight <= ResolutionHelper.MaxHeight;

            return (widthInBounds && heightInBounds)
                .Label("Feature: jingu-cheat-overlay, Property 1: 分辨率 Clamp 不变量 — 输出边界")
                .Classify(input.Width < ResolutionHelper.MinWidth, "width below min")
                .Classify(input.Width > ResolutionHelper.MaxWidth, "width above max")
                .Classify(input.Width >= ResolutionHelper.MinWidth && input.Width <= ResolutionHelper.MaxWidth, "width in range")
                .Classify(input.Height < ResolutionHelper.MinHeight, "height below min")
                .Classify(input.Height > ResolutionHelper.MaxHeight, "height above max")
                .Classify(input.Height >= ResolutionHelper.MinHeight && input.Height <= ResolutionHelper.MaxHeight, "height in range");
        }

        /// <summary>
        /// **Validates: Requirements 4.3, 4.7, 4.8**
        /// Property 1: 分辨率 Clamp 不变量 — 恒等性
        /// 当输入在有效范围 [1280,1920] x [720,1080] 内时，输出应等于输入。
        /// </summary>
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(ValidResolutionInputArbitrary) })]
        public Property InputInRangePreserved(ValidResolutionInput input)
        {
            var (outWidth, outHeight) = ResolutionHelper.ClampResolution(input.Width, input.Height);

            bool preserved = outWidth == input.Width && outHeight == input.Height;

            return preserved
                .Label("Feature: jingu-cheat-overlay, Property 1: 分辨率 Clamp 不变量 — 范围内恒等");
        }
    }

    /// <summary>
    /// 表示一组分辨率输入参数（宽度和高度）。
    /// </summary>
    public class ResolutionInput
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public override string ToString() => $"({Width}, {Height})";
    }

    /// <summary>
    /// 表示有效范围内的分辨率输入参数。
    /// </summary>
    public class ValidResolutionInput
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public override string ToString() => $"({Width}, {Height})";
    }

    /// <summary>
    /// ResolutionInput 的 FsCheck Arbitrary 生成器。
    /// 宽度和高度分别在 [0, 4000] 范围内生成，覆盖低于最小值、有效范围内、高于最大值三种情况。
    /// </summary>
    public class ResolutionInputArbitrary
    {
        public static Arbitrary<ResolutionInput> ResolutionInputs()
        {
            var genWidth = Gen.Frequency(
                Tuple.Create(2, Gen.Choose(0, ResolutionHelper.MinWidth - 1)),
                Tuple.Create(3, Gen.Choose(ResolutionHelper.MinWidth, ResolutionHelper.MaxWidth)),
                Tuple.Create(2, Gen.Choose(ResolutionHelper.MaxWidth + 1, 4000))
            );

            var genHeight = Gen.Frequency(
                Tuple.Create(2, Gen.Choose(0, ResolutionHelper.MinHeight - 1)),
                Tuple.Create(3, Gen.Choose(ResolutionHelper.MinHeight, ResolutionHelper.MaxHeight)),
                Tuple.Create(2, Gen.Choose(ResolutionHelper.MaxHeight + 1, 4000))
            );

            var gen = from w in genWidth
                      from h in genHeight
                      select new ResolutionInput { Width = w, Height = h };

            return Arb.From(gen);
        }
    }

    /// <summary>
    /// ValidResolutionInput 的 FsCheck Arbitrary 生成器。
    /// 宽度在 [1280, 1920]，高度在 [720, 1080] 范围内生成，用于验证恒等性。
    /// </summary>
    public class ValidResolutionInputArbitrary
    {
        public static Arbitrary<ValidResolutionInput> ValidResolutionInputs()
        {
            var gen = from w in Gen.Choose(ResolutionHelper.MinWidth, ResolutionHelper.MaxWidth)
                      from h in Gen.Choose(ResolutionHelper.MinHeight, ResolutionHelper.MaxHeight)
                      select new ValidResolutionInput { Width = w, Height = h };

            return Arb.From(gen);
        }
    }
}
