using System;
using FsCheck;
using FsCheck.Xunit;
using Xunit;
using JinguCheat.Overlay.Core;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 滚动位置边界不变量属性测试。
    /// 使用 FsCheck 验证滚动后位置始终在有效范围内。
    /// </summary>
    public class ScrollPositionPropertyTests
    {
        /// <summary>
        /// **Validates: Requirements 7.5**
        /// Property 5: 滚动位置边界不变量
        /// 对于任意当前滚动位置 scrollY、内容总高度 contentHeight、可视高度 viewHeight 和滚轮方向 delta，
        /// 滚动操作后的新位置 newScrollY 应满足：0 ≤ newScrollY ≤ max(0, contentHeight - viewHeight)。
        /// </summary>
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(ScrollInputArbitrary) })]
        public Property ScrollPositionAlwaysWithinBounds(ScrollInput input)
        {
            double newScrollY = ScrollHelper.ComputeScrollPosition(
                input.CurrentScrollY,
                input.ContentHeight,
                input.ViewHeight,
                input.Delta);

            double maxScroll = Math.Max(0.0, input.ContentHeight - input.ViewHeight);

            bool withinLowerBound = newScrollY >= 0.0;
            bool withinUpperBound = newScrollY <= maxScroll;

            return (withinLowerBound && withinUpperBound)
                .Label($"Feature: jingu-cheat-overlay, Property 5: 滚动位置边界不变量")
                .Classify(input.Delta > 0, "scroll down")
                .Classify(input.Delta < 0, "scroll up")
                .Classify(input.Delta == 0, "no scroll")
                .Classify(input.ContentHeight <= input.ViewHeight, "content fits in view");
        }
    }

    /// <summary>
    /// 表示一次滚动操作的输入参数。
    /// </summary>
    public class ScrollInput
    {
        /// <summary>当前滚动位置（像素）</summary>
        public double CurrentScrollY { get; set; }

        /// <summary>内容总高度（像素）</summary>
        public double ContentHeight { get; set; }

        /// <summary>可视区域高度（像素）</summary>
        public double ViewHeight { get; set; }

        /// <summary>滚轮方向（正值向下，负值向上）</summary>
        public int Delta { get; set; }

        public override string ToString() =>
            $"ScrollInput(ScrollY={CurrentScrollY:F1}, ContentH={ContentHeight:F1}, ViewH={ViewHeight:F1}, Delta={Delta})";
    }

    /// <summary>
    /// ScrollInput 的 FsCheck Arbitrary 生成器。
    /// 生成合理范围内的随机滚动输入参数。
    /// </summary>
    public class ScrollInputArbitrary
    {
        /// <summary>
        /// 生成有效的 ScrollInput 实例。
        /// contentHeight: [0, 10000]，viewHeight: [100, 2000]，
        /// currentScrollY: 任意值（包括越界值以测试 clamp），delta: [-20, 20]。
        /// </summary>
        public static Arbitrary<ScrollInput> ScrollInputs()
        {
            var gen = from contentHeight in Gen.Choose(0, 10000).Select(x => (double)x)
                      from viewHeight in Gen.Choose(100, 2000).Select(x => (double)x)
                      from scrollY in Gen.Choose(-500, 11000).Select(x => (double)x)
                      from delta in Gen.Choose(-20, 20)
                      select new ScrollInput
                      {
                          CurrentScrollY = scrollY,
                          ContentHeight = contentHeight,
                          ViewHeight = viewHeight,
                          Delta = delta
                      };

            return Arb.From(gen);
        }
    }
}
