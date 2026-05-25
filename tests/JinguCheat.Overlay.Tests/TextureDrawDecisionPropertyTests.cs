using System;
using FsCheck;
using FsCheck.Xunit;
using Xunit;
using JinguCheat.Overlay.Core;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// TextureDrawDecision 属性测试。
    /// 使用 FsCheck 验证纹理不可用时跳过绘制的决策逻辑。
    /// </summary>
    public class TextureDrawDecisionPropertyTests
    {
        /// <summary>
        /// **Validates: Requirements 3.5**
        /// Property 9: 纹理不可用时跳过绘制
        /// 验证当纹理指针为 null 时，无论宽高如何，决策结果均为跳过绘制。
        /// </summary>
        [Property(MaxTest = 100)]
        public Property NullPointer_AlwaysSkipsDraw(uint width, uint height)
        {
            bool result = TextureDrawDecision.ShouldDraw(IntPtr.Zero, width, height);
            return (!result)
                .Label("Feature: jingu-cheat-overlay, Property 9: 纹理指针为 null 时跳过绘制");
        }

        /// <summary>
        /// **Validates: Requirements 3.5**
        /// Property 9: 纹理不可用时跳过绘制
        /// 验证当宽度为 0 时，无论指针和高度如何，决策结果均为跳过绘制。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(NonZeroPointerArbitrary) })]
        public Property ZeroWidth_AlwaysSkipsDraw(IntPtr texturePtr, uint height)
        {
            bool result = TextureDrawDecision.ShouldDraw(texturePtr, 0, height);
            return (!result)
                .Label("Feature: jingu-cheat-overlay, Property 9: 宽度为 0 时跳过绘制");
        }

        /// <summary>
        /// **Validates: Requirements 3.5**
        /// Property 9: 纹理不可用时跳过绘制
        /// 验证当高度为 0 时，无论指针和宽度如何，决策结果均为跳过绘制。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(NonZeroPointerArbitrary) })]
        public Property ZeroHeight_AlwaysSkipsDraw(IntPtr texturePtr, uint width)
        {
            bool result = TextureDrawDecision.ShouldDraw(texturePtr, width, 0);
            return (!result)
                .Label("Feature: jingu-cheat-overlay, Property 9: 高度为 0 时跳过绘制");
        }

        /// <summary>
        /// **Validates: Requirements 3.5**
        /// Property 9: 纹理不可用时跳过绘制
        /// 验证当任意不可用条件组合存在时，决策结果均为跳过绘制。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(UnavailableTextureArbitrary) })]
        public Property AnyUnavailableCondition_AlwaysSkipsDraw(TextureState state)
        {
            bool result = TextureDrawDecision.ShouldDraw(state.TexturePtr, state.Width, state.Height);
            return (!result)
                .Label("Feature: jingu-cheat-overlay, Property 9: 任意不可用条件组合时跳过绘制");
        }

        /// <summary>
        /// **Validates: Requirements 3.5**
        /// Property 9: 纹理不可用时跳过绘制（反向验证）
        /// 验证当所有条件均有效（指针非空、宽高均大于 0）时，决策结果为执行绘制。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ValidTextureArbitrary) })]
        public Property AllValid_ShouldDraw(TextureState state)
        {
            bool result = TextureDrawDecision.ShouldDraw(state.TexturePtr, state.Width, state.Height);
            return result
                .Label("Feature: jingu-cheat-overlay, Property 9: 所有条件有效时执行绘制");
        }
    }

    /// <summary>
    /// 纹理状态数据类，用于属性测试的输入生成。
    /// </summary>
    public class TextureState
    {
        public IntPtr TexturePtr { get; set; }
        public uint Width { get; set; }
        public uint Height { get; set; }

        public override string ToString() =>
            $"TextureState(Ptr={TexturePtr}, Width={Width}, Height={Height})";
    }

    /// <summary>
    /// 生成非零 IntPtr 的 Arbitrary。
    /// </summary>
    public class NonZeroPointerArbitrary
    {
        public static Arbitrary<IntPtr> IntPtr()
        {
            var gen = Gen.Choose(1, int.MaxValue).Select(v => new IntPtr(v));
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 生成至少有一个不可用条件的纹理状态 Arbitrary。
    /// 确保 texturePtr == Zero 或 width == 0 或 height == 0（至少一个成立）。
    /// </summary>
    public class UnavailableTextureArbitrary
    {
        public static Arbitrary<TextureState> TextureState()
        {
            // 生成三种不可用场景并随机选择
            var genNullPtr = from width in Gen.Choose(0, 4096).Select(v => (uint)v)
                            from height in Gen.Choose(0, 4096).Select(v => (uint)v)
                            select new Tests.TextureState
                            {
                                TexturePtr = IntPtr.Zero,
                                Width = width,
                                Height = height
                            };

            var genZeroWidth = from ptr in Gen.Choose(1, int.MaxValue).Select(v => new IntPtr(v))
                              from height in Gen.Choose(0, 4096).Select(v => (uint)v)
                              select new Tests.TextureState
                              {
                                  TexturePtr = ptr,
                                  Width = 0,
                                  Height = height
                              };

            var genZeroHeight = from ptr in Gen.Choose(1, int.MaxValue).Select(v => new IntPtr(v))
                               from width in Gen.Choose(0, 4096).Select(v => (uint)v)
                               select new Tests.TextureState
                               {
                                   TexturePtr = ptr,
                                   Width = width,
                                   Height = 0
                               };

            var gen = Gen.OneOf(genNullPtr, genZeroWidth, genZeroHeight);
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 生成所有条件均有效的纹理状态 Arbitrary。
    /// 确保 texturePtr != Zero 且 width > 0 且 height > 0。
    /// </summary>
    public class ValidTextureArbitrary
    {
        public static Arbitrary<TextureState> TextureState()
        {
            var gen = from ptr in Gen.Choose(1, int.MaxValue).Select(v => new IntPtr(v))
                      from width in Gen.Choose(1, 4096).Select(v => (uint)v)
                      from height in Gen.Choose(1, 4096).Select(v => (uint)v)
                      select new Tests.TextureState
                      {
                          TexturePtr = ptr,
                          Width = width,
                          Height = height
                      };
            return Arb.From(gen);
        }
    }
}
