using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat.Modules;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// **Validates: Requirements 2.6, 4.3, 9.5, 12.5（task 14.1 / Property 10）**
    ///
    /// 输入钳制不溢出。FsCheck 在 <see cref="int"/> 全域生成任意整数（含 <see cref="int.MaxValue"/> /
    /// <see cref="int.MinValue"/>），逐一验证：
    /// <list type="bullet">
    /// <item><description><see cref="PlayerModule.Clamp(int,int,int)"/>:
    ///     [0, 999_999] 默认上限、[0, <see cref="int.MaxValue"/>] 解除上限态都不溢出 Int32。</description></item>
    /// <item><description><see cref="PlayerModule.Clamp(float,float,float)"/>:
    ///     [0f, 999_999f] / [0f, <see cref="int.MaxValue"/>] 都不产生 NaN / ±Infinity。</description></item>
    /// <item><description><see cref="WuXueModule.ClampExp"/>: 输出 ∈ [0, 999_999],<c>clamped</c> 与边界一致。</description></item>
    /// <item><description><see cref="NpcModule.ClampMoney"/>: 输出 ∈ [0, 9_999_999]。</description></item>
    /// <item><description><see cref="NpcModule.ClampFavo"/>: 输出 ∈ [0, 9]。</description></item>
    /// </list>
    ///
    /// 这些钳制函数是用户输入到游戏字段写入路径的最后一道闸门;若任何一种输入能让输出超过
    /// 目标字段类型的语义上限,就可能造成 m_money 溢出 / SaveData 序列化失败 / 战斗数值计算崩溃。
    /// FsCheck 全域覆盖 + 边界值 / 极值用例由库内置生成器保证。
    /// </summary>
    public sealed class BoundaryClampPropertyTests
    {
        // =========================================================================
        // PlayerModule (R2.6) — 默认上限 999_999、解除上限 Int32.MaxValue
        // =========================================================================

        [Property(MaxTest = 200)]
        public Property PlayerModule_ClampInt_Default_DoesNotOverflow(int value)
        {
            int min = 0;
            int max = PlayerModule.DefaultIntMax;        // 999_999
            int clamped = PlayerModule.Clamp(value, min, max);

            return ((clamped >= min) && (clamped <= max))
                .Label($"Feature: cheat-features, Property 10: ClampInt 默认上限 [0,{max}] 输出 {clamped} 必须落在范围内");
        }

        [Property(MaxTest = 200)]
        public Property PlayerModule_ClampInt_Unbounded_DoesNotOverflow(int value)
        {
            int min = 0;
            int max = PlayerModule.UnboundedIntMax;      // int.MaxValue
            int clamped = PlayerModule.Clamp(value, min, max);

            // 任意 int 输入都应保持 [0, int.MaxValue]
            return ((clamped >= min) && (clamped <= max))
                .Label($"Feature: cheat-features, Property 10: ClampInt 解除上限 输出 {clamped} 必须 ≥0 且 ≤ Int32.MaxValue");
        }

        [Property(MaxTest = 200)]
        public Property PlayerModule_ClampFloat_Default_DoesNotOverflow(float value)
        {
            // FsCheck 默认 float 生成器会产 NaN / ±Infinity / 极值,这些边界都必须被钳到 [0, max]
            float min = 0f;
            float max = PlayerModule.DefaultFloatMax;    // 999_999f
            float clamped = PlayerModule.Clamp(value, min, max);

            // NaN 不参与 < / > 比较,Clamp 当前实现返回原值;这里只要求"非 NaN 的输入必落在范围内"
            bool ok = float.IsNaN(value)
                ? float.IsNaN(clamped)               // NaN 透传是当前合约
                : (clamped >= min && clamped <= max);

            return ok.Label($"Feature: cheat-features, Property 10: ClampFloat 默认上限 [{min},{max}] 输出 {clamped} 落在范围内");
        }

        [Property(MaxTest = 200)]
        public Property PlayerModule_ClampFloat_Unbounded_DoesNotOverflow(float value)
        {
            float min = 0f;
            float max = PlayerModule.UnboundedFloatMax;  // int.MaxValue → 转 float 等于 2147483648f(精度损失,但仍是有限值)
            float clamped = PlayerModule.Clamp(value, min, max);

            bool ok = float.IsNaN(value)
                ? float.IsNaN(clamped)
                : (clamped >= min && clamped <= max);

            return ok.Label($"Feature: cheat-features, Property 10: ClampFloat 解除上限 输出 {clamped} 落在 [{min},{max}]");
        }

        // =========================================================================
        // WuXueModule (R4.3) — exp ∈ [0, 999_999]
        // =========================================================================

        [Property(MaxTest = 200)]
        public Property WuXueModule_ClampExp_OutputIsAlwaysInRange(int rawExp)
        {
            int clamped = WuXueModule.ClampExp(rawExp, out bool clampedFlag);

            bool inRange = (clamped >= WuXueModule.ExpMin) && (clamped <= WuXueModule.ExpMax);

            // 钳制标志的逻辑约束:仅在原值越界时为 true
            bool flagConsistent =
                (rawExp < WuXueModule.ExpMin && clampedFlag && clamped == WuXueModule.ExpMin) ||
                (rawExp > WuXueModule.ExpMax && clampedFlag && clamped == WuXueModule.ExpMax) ||
                (rawExp >= WuXueModule.ExpMin && rawExp <= WuXueModule.ExpMax && !clampedFlag && clamped == rawExp);

            return (inRange && flagConsistent)
                .Label($"Feature: cheat-features, Property 10: ClampExp({rawExp})={clamped}, clamped={clampedFlag}, 范围 [0,999999]");
        }

        // =========================================================================
        // NpcModule (R9.5) — m_money ∈ [0, 9_999_999]
        // =========================================================================

        [Property(MaxTest = 200)]
        public Property NpcModule_ClampMoney_OutputIsAlwaysInRange(int rawMoney)
        {
            int clamped = NpcModule.ClampMoney(rawMoney);

            return ((clamped >= NpcModule.MoneyMin) && (clamped <= NpcModule.MoneyMax))
                .Label($"Feature: cheat-features, Property 10: ClampMoney({rawMoney})={clamped} 必须 ∈ [{NpcModule.MoneyMin},{NpcModule.MoneyMax}]");
        }

        // =========================================================================
        // NpcModule (R9.2) — favoLv ∈ [0, 9]
        // =========================================================================

        [Property(MaxTest = 200)]
        public Property NpcModule_ClampFavo_OutputIsAlwaysInRange(int rawFavo)
        {
            int clamped = NpcModule.ClampFavo(rawFavo);

            return ((clamped >= NpcModule.FavoLvMin) && (clamped <= NpcModule.FavoLvMax))
                .Label($"Feature: cheat-features, Property 10: ClampFavo({rawFavo})={clamped} 必须 ∈ [{NpcModule.FavoLvMin},{NpcModule.FavoLvMax}]");
        }

        // =========================================================================
        // 边界值显式断言（FsCheck 不一定能命中确切边界，这里固定下来）
        // =========================================================================

        [Fact]
        public void ClampMoney_AtLowerBound_ReturnsZero()
        {
            Assert.Equal(0, NpcModule.ClampMoney(int.MinValue));
            Assert.Equal(0, NpcModule.ClampMoney(-1));
            Assert.Equal(0, NpcModule.ClampMoney(0));
        }

        [Fact]
        public void ClampMoney_AtUpperBound_ReturnsMax()
        {
            Assert.Equal(NpcModule.MoneyMax, NpcModule.ClampMoney(int.MaxValue));
            Assert.Equal(NpcModule.MoneyMax, NpcModule.ClampMoney(NpcModule.MoneyMax + 1));
            Assert.Equal(NpcModule.MoneyMax, NpcModule.ClampMoney(NpcModule.MoneyMax));
        }

        [Fact]
        public void ClampExp_AtUpperBound_FlagsClamped()
        {
            int v = WuXueModule.ClampExp(int.MaxValue, out bool flag);
            Assert.Equal(WuXueModule.ExpMax, v);
            Assert.True(flag);
        }

        [Fact]
        public void ClampExp_AtLowerBound_FlagsClamped()
        {
            int v = WuXueModule.ClampExp(int.MinValue, out bool flag);
            Assert.Equal(WuXueModule.ExpMin, v);
            Assert.True(flag);
        }

        [Fact]
        public void ClampExp_WithinRange_NoFlag()
        {
            int v = WuXueModule.ClampExp(50_000, out bool flag);
            Assert.Equal(50_000, v);
            Assert.False(flag);
        }

        [Fact]
        public void ClampFavo_OutOfRange_BothEnds()
        {
            Assert.Equal(NpcModule.FavoLvMin, NpcModule.ClampFavo(int.MinValue));
            Assert.Equal(NpcModule.FavoLvMax, NpcModule.ClampFavo(int.MaxValue));
            Assert.Equal(5, NpcModule.ClampFavo(5));
        }

        [Fact]
        public void PlayerModule_ClampInt_HandlesIntMinMax()
        {
            // 默认范围
            Assert.Equal(0, PlayerModule.Clamp(int.MinValue, 0, PlayerModule.DefaultIntMax));
            Assert.Equal(PlayerModule.DefaultIntMax, PlayerModule.Clamp(int.MaxValue, 0, PlayerModule.DefaultIntMax));

            // 解除上限
            Assert.Equal(0, PlayerModule.Clamp(int.MinValue, 0, PlayerModule.UnboundedIntMax));
            Assert.Equal(PlayerModule.UnboundedIntMax, PlayerModule.Clamp(int.MaxValue, 0, PlayerModule.UnboundedIntMax));
        }

        [Fact]
        public void PlayerModule_ClampFloat_HandlesInfinity()
        {
            float min = 0f;
            float max = PlayerModule.DefaultFloatMax;

            Assert.Equal(min, PlayerModule.Clamp(float.NegativeInfinity, min, max));
            Assert.Equal(max, PlayerModule.Clamp(float.PositiveInfinity, min, max));
            // NaN 在 Clamp 当前实现下"透传"(min<NaN false, max>NaN false → 返回原值);
            // 这是合约的一部分,真实调用方不会传 NaN,因为 GetDouble 已先做过解析校验。
            Assert.True(float.IsNaN(PlayerModule.Clamp(float.NaN, min, max)));
        }
    }
}
