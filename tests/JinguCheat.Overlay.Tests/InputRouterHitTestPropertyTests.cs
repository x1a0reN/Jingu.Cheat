using System;
using FsCheck;
using FsCheck.Xunit;
using Xunit;
using JinguCheat.Overlay.Input;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// InputRouter 命中测试与坐标转换属性测试。
    /// 使用 FsCheck 验证 Property 4 的正确性。
    /// **Validates: Requirements 7.1, 7.2**
    /// </summary>
    public class InputRouterHitTestPropertyTests
    {
        /// <summary>
        /// Property 4: 输入命中测试与坐标转换
        /// 对任意鼠标屏幕坐标 (sx, sy) 和有效面板矩形 (left, top, right, bottom)，
        /// HitTest 结果应等价于 left ≤ sx ≤ right && top ≤ sy ≤ bottom。
        /// 当命中时，ScreenToLocal 应返回 (sx - left, sy - top)。
        /// **Validates: Requirements 7.1, 7.2**
        /// </summary>
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(HitTestInputArbitrary) })]
        public Property HitTestEqualsRectangleContainment(HitTestInput input)
        {
            return new Func<bool>(() =>
            {
                // 创建 InputRouter（webEngine 传 null，命中测试不需要它）
                var router = new InputRouter(null, 0);
                router.SetOverlayRect(input.Left, input.Top, input.Right, input.Bottom);

                // 计算期望的命中结果
                bool expectedHit = input.ScreenX >= input.Left && input.ScreenX <= input.Right
                                && input.ScreenY >= input.Top && input.ScreenY <= input.Bottom;

                // 实际命中测试结果
                bool actualHit = router.HitTest(input.ScreenX, input.ScreenY);

                // 属性 1: HitTest 结果等价于矩形包含检测
                if (actualHit != expectedHit)
                    return false;

                // 属性 2: 当命中时，ScreenToLocal 应返回 (sx - left, sy - top)
                if (actualHit)
                {
                    var (localX, localY) = router.ScreenToLocal(input.ScreenX, input.ScreenY);
                    float expectedX = input.ScreenX - input.Left;
                    float expectedY = input.ScreenY - input.Top;

                    // 浮点比较使用容差
                    if (Math.Abs(localX - expectedX) > 0.001f)
                        return false;
                    if (Math.Abs(localY - expectedY) > 0.001f)
                        return false;
                }

                return true;
            }).Invoke()
            .Label("Feature: jingu-cheat-overlay, Property 4: 输入命中测试与坐标转换");
        }
    }

    /// <summary>
    /// 命中测试输入参数。
    /// </summary>
    public class HitTestInput
    {
        /// <summary>鼠标屏幕坐标 X</summary>
        public float ScreenX { get; set; }

        /// <summary>鼠标屏幕坐标 Y</summary>
        public float ScreenY { get; set; }

        /// <summary>面板矩形左边界</summary>
        public float Left { get; set; }

        /// <summary>面板矩形上边界</summary>
        public float Top { get; set; }

        /// <summary>面板矩形右边界（保证 > Left）</summary>
        public float Right { get; set; }

        /// <summary>面板矩形下边界（保证 > Top）</summary>
        public float Bottom { get; set; }

        public override string ToString() =>
            $"HitTestInput(Screen=({ScreenX},{ScreenY}), Rect=[{Left},{Top},{Right},{Bottom}])";
    }

    /// <summary>
    /// HitTestInput 的 FsCheck Arbitrary 生成器。
    /// 生成随机屏幕坐标和有效矩形（left &lt; right, top &lt; bottom）。
    /// </summary>
    public class HitTestInputArbitrary
    {
        /// <summary>
        /// 生成有效的 HitTestInput。
        /// 坐标范围 [-500, 2500]（覆盖屏幕内外），
        /// 矩形范围 [0, 1920] x [0, 1080]，保证 left &lt; right 且 top &lt; bottom。
        /// </summary>
        public static Arbitrary<HitTestInput> HitTestInputs()
        {
            var gen = from sx in Gen.Choose(-500, 2500)
                      from sy in Gen.Choose(-500, 1500)
                      from left in Gen.Choose(0, 1800)
                      from top in Gen.Choose(0, 900)
                      from width in Gen.Choose(1, 400)
                      from height in Gen.Choose(1, 400)
                      select new HitTestInput
                      {
                          ScreenX = sx,
                          ScreenY = sy,
                          Left = left,
                          Top = top,
                          Right = left + width,   // 保证 right > left
                          Bottom = top + height   // 保证 bottom > top
                      };

            return Arb.From(gen);
        }
    }
}
