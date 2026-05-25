using System;
using FsCheck;
using FsCheck.Xunit;
using Xunit;
using JinguCheat.Overlay.Core;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// FrameRateLimiter 属性测试。
    /// 使用 FsCheck 验证帧率限制决策逻辑（Property 10）。
    /// </summary>
    public class FrameRateLimiterPropertyTests
    {
        // 把阈值常量绑定到生产代码，避免重复硬编码导致两边漂移。
        private static double Threshold => FrameRateLimiter.MinFrameIntervalMs;

        /// <summary>
        /// **Validates: Requirements 9.4**
        /// Property 10: 帧率限制决策
        /// 验证当时间间隔 &lt; 阈值时，应跳过帧更新（返回 false）。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(BelowThresholdElapsedArbitrary) })]
        public Property BelowThreshold_ShouldSkipUpdate(double elapsedMs)
        {
            bool result = FrameRateLimiter.ShouldUpdateAtElapsed(elapsedMs);
            return (!result)
                .Label($"Feature: jingu-cheat-overlay, Property 10: 间隔 {elapsedMs:F4}ms < {Threshold:F4}ms 时应跳过更新");
        }

        /// <summary>
        /// **Validates: Requirements 9.4**
        /// Property 10: 帧率限制决策
        /// 验证当时间间隔 >= 阈值时，应允许帧更新（返回 true）。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(AboveOrEqualThresholdElapsedArbitrary) })]
        public Property AboveOrEqualThreshold_ShouldAllowUpdate(double elapsedMs)
        {
            bool result = FrameRateLimiter.ShouldUpdateAtElapsed(elapsedMs);
            return result
                .Label($"Feature: jingu-cheat-overlay, Property 10: 间隔 {elapsedMs:F4}ms >= {Threshold:F4}ms 时应允许更新");
        }

        /// <summary>
        /// **Validates: Requirements 9.4**
        /// Property 10: 帧率限制决策
        /// 验证当 hasNewFrame 为 false 时，无论时间间隔如何，始终跳过更新。
        /// </summary>
        [Property(MaxTest = 100)]
        public Property NoNewFrame_AlwaysSkipsUpdate(PositiveInt elapsed)
        {
            double elapsedMs = (double)elapsed.Get;
            bool result = FrameRateLimiter.ShouldUpdateFrameAtElapsed(elapsedMs, hasNewFrame: false);
            return (!result)
                .Label($"Feature: jingu-cheat-overlay, Property 10: 无新帧时始终跳过更新 (elapsed={elapsedMs}ms)");
        }

        /// <summary>
        /// **Validates: Requirements 9.4**
        /// Property 10: 帧率限制决策
        /// 验证 MarkUpdated 后立即调用 ShouldUpdate 返回 false（间隔为 ~0ms &lt; 阈值）。
        /// </summary>
        [Fact]
        public void AfterMarkUpdated_ShouldUpdate_ReturnsFalse()
        {
            // 注入虚拟时钟,避免依赖 UnityEngine.Time 在 xUnit 进程内不可用。
            double fakeNowMs = 1000.0;
            var limiter = new FrameRateLimiter
            {
                NowMsProvider = () => fakeNowMs,
            };
            limiter.MarkUpdated();
            // 刚标记完成，间隔接近 0ms，应该跳过
            bool result = limiter.ShouldUpdate();
            Assert.False(result, "MarkUpdated 后立即调用 ShouldUpdate 应返回 false（间隔 ~0ms < 阈值）");
        }

        /// <summary>
        /// **Validates: Requirements 9.4**
        /// Property 10: 帧率限制决策
        /// 验证决策边界的精确性：阈值是允许更新的下限。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(BoundaryElapsedArbitrary) })]
        public Property BoundaryDecision_IsConsistentWithThreshold(double elapsedMs)
        {
            bool result = FrameRateLimiter.ShouldUpdateAtElapsed(elapsedMs);
            bool expected = elapsedMs >= FrameRateLimiter.MinFrameIntervalMs;
            return (result == expected)
                .Label($"Feature: jingu-cheat-overlay, Property 10: 边界决策一致性 (elapsed={elapsedMs:F4}ms, expected={expected})");
        }
    }

    /// <summary>
    /// 生成低于阈值的时间间隔 Arbitrary。
    /// 范围：[0, MinFrameIntervalMs) ms
    /// </summary>
    public class BelowThresholdElapsedArbitrary
    {
        public static Arbitrary<double> Double()
        {
            // 阈值以毫秒为基础生成 [0, threshold-0.001] 范围内的 double 值
            int upperBoundMicros = (int)(FrameRateLimiter.MinFrameIntervalMs * 1000) - 1;
            var gen = Gen.Choose(0, upperBoundMicros).Select(v => v / 1000.0);
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 生成大于等于阈值的时间间隔 Arbitrary。
    /// 范围：[MinFrameIntervalMs, 10000] ms
    /// </summary>
    public class AboveOrEqualThresholdElapsedArbitrary
    {
        public static Arbitrary<double> Double()
        {
            // 用 100x 比例做整数生成，再缩回 double，避免浮点 stress
            int lowerBoundCenti = (int)Math.Ceiling(FrameRateLimiter.MinFrameIntervalMs * 100);
            var gen = Gen.Choose(lowerBoundCenti, 10000000).Select(v => v / 100.0);
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 生成边界附近的时间间隔 Arbitrary。
    /// 在阈值附近 ±5ms 范围内生成值，用于验证边界决策。
    /// </summary>
    public class BoundaryElapsedArbitrary
    {
        public static Arbitrary<double> Double()
        {
            // 阈值 ±5ms 范围（用 microseconds 整数生成提高精度）
            int center = (int)(FrameRateLimiter.MinFrameIntervalMs * 1000);
            int low = Math.Max(0, center - 5000);
            int high = center + 5000;
            var gen = Gen.Choose(low, high).Select(v => v / 1000.0);
            return Arb.From(gen);
        }
    }
}
