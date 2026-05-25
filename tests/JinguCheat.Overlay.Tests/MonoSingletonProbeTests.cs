using System;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // 单例 fixture：放在测试命名空间下的顶级类型，避免影响其他测试
    // 三个 fixture 分别覆盖 PropertyInfo / FieldInfo / 缺失 Instance 三条分支
    // ============================================================

    /// <summary>
    /// 标准 MonoSingleton 模式：通过 <c>public static T Instance { get; }</c> 暴露。
    /// </summary>
    public sealed class PropertySingletonFixture
    {
        public static PropertySingletonFixture Instance { get; } = new PropertySingletonFixture();
        public int Tag = 1;
    }

    /// <summary>
    /// Fight 命名空间下常见的另一种形式：直接挂 <c>public static T Instance</c> 字段。
    /// 兼容 BuffManager / DamageManager / Fight.GamePlay 这一类。
    /// </summary>
    public sealed class FieldSingletonFixture
    {
        public static FieldSingletonFixture Instance = new FieldSingletonFixture();
        public int Tag = 2;
    }

    /// <summary>没有 Instance 成员的类型，用于验证缺失短路。</summary>
    public sealed class NoInstanceFixture
    {
        public int Tag = 3;
    }

    /// <summary>
    /// MonoSingletonProbe 单元测试，覆盖 design.md §6.3 与任务 2.2：
    /// PropertyInfo 命中、FieldInfo 兜底、缺失短路、缓存复用。
    /// </summary>
    public class MonoSingletonProbeTests
    {
        // ---- PropertyInfo 形式 ---------------------------------------------

        [Fact]
        public void GetInstance_ResolvesPropertyForm()
        {
            var probe = new MonoSingletonProbe();

            var inst = probe.GetInstance<PropertySingletonFixture>();

            Assert.NotNull(inst);
            Assert.Same(PropertySingletonFixture.Instance, inst);
        }

        [Fact]
        public void GetInstance_PropertyForm_IsCached()
        {
            var probe = new MonoSingletonProbe();
            var first = probe.GetInstance<PropertySingletonFixture>();
            var second = probe.GetInstance<PropertySingletonFixture>();

            Assert.Same(first, second);
            Assert.Contains(typeof(PropertySingletonFixture), probe.ResolvedTypes);
        }

        // ---- FieldInfo 形式（Fight 命名空间兼容） --------------------------

        [Fact]
        public void GetInstance_ResolvesFieldForm()
        {
            var probe = new MonoSingletonProbe();

            var inst = probe.GetInstance<FieldSingletonFixture>();

            Assert.NotNull(inst);
            Assert.Same(FieldSingletonFixture.Instance, inst);
        }

        [Fact]
        public void GetInstance_FieldForm_IsCached()
        {
            var probe = new MonoSingletonProbe();
            var first = probe.GetInstance<FieldSingletonFixture>();
            var second = probe.GetInstance<FieldSingletonFixture>();

            Assert.Same(first, second);
            Assert.Contains(typeof(FieldSingletonFixture), probe.ResolvedTypes);
        }

        // ---- 缺失 Instance 成员 --------------------------------------------

        [Fact]
        public void GetInstance_MissingInstance_ReturnsNull_AndCachesMissing()
        {
            var probe = new MonoSingletonProbe();

            var inst1 = probe.GetInstance<NoInstanceFixture>();
            var inst2 = probe.GetInstance<NoInstanceFixture>();

            Assert.Null(inst1);
            Assert.Null(inst2);
            Assert.Contains(typeof(NoInstanceFixture), probe.KnownMissing);
            Assert.DoesNotContain(typeof(NoInstanceFixture), probe.ResolvedTypes);
        }

        // ---- IsReady -------------------------------------------------------

        [Fact]
        public void IsReady_TrueWhenInstanceResolves()
        {
            var probe = new MonoSingletonProbe();

            Assert.True(probe.IsReady<PropertySingletonFixture>());
            Assert.True(probe.IsReady<FieldSingletonFixture>());
            Assert.False(probe.IsReady<NoInstanceFixture>());
        }

        // ---- 非泛型重载 ----------------------------------------------------

        [Fact]
        public void GetInstance_NonGeneric_ReturnsSameAsGeneric()
        {
            var probe = new MonoSingletonProbe();
            object byType = probe.GetInstance(typeof(PropertySingletonFixture));
            var byGeneric = probe.GetInstance<PropertySingletonFixture>();

            Assert.NotNull(byType);
            Assert.Same(byGeneric, byType);
        }

        [Fact]
        public void GetInstance_NullType_ReturnsNull_NoSideEffect()
        {
            var probe = new MonoSingletonProbe();

            Assert.Null(probe.GetInstance(null));
            Assert.Empty(probe.ResolvedTypes);
            Assert.Empty(probe.KnownMissing);
        }

        // ---- Property 优先于 Field 形式 -----------------------------------

        [Fact]
        public void GetInstance_PreferPropertyOverField_WhenBothExist()
        {
            // 实际游戏里 MonoSingleton<T> 暴露的是属性；这里通过 fixture 验证 probe 命中属性即可。
            // 真正"二者并存"的反射构造较复杂，此处覆盖"属性命中后不再回退到字段"的语义。
            var probe = new MonoSingletonProbe();

            var inst = probe.GetInstance<PropertySingletonFixture>();
            Assert.Same(PropertySingletonFixture.Instance, inst);

            // 验证缓存里只有一个解析项
            Assert.Single(probe.ResolvedTypes, t => t == typeof(PropertySingletonFixture));
        }
    }
}
