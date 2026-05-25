using System;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    // ---- 反射目标 fixture（顶级类型，确保只有"最后一个 . → +"一次回退即可命中）----
    /// <summary>
    /// 反射目标 fixture：放在测试命名空间下的顶级类型而非嵌套，
    /// 这样它的 <c>FullName</c> 形如 <c>JinguCheat.Overlay.Tests.ReflectionCacheOuter</c>，
    /// 嵌套类 <c>Inner</c> 的 CLR 名为 <c>...ReflectionCacheOuter+Inner</c>，
    /// 用户书写的 <c>...ReflectionCacheOuter.Inner</c> 只需替换一次最后的 <c>.</c>。
    /// </summary>
    public class ReflectionCacheOuter
    {
        public int PublicField = 7;

#pragma warning disable CS0414 // 字段已赋值但未使用：本字段就是要被反射读取
        private string _hidden = "h";
#pragma warning restore CS0414

        public static int StaticField = 42;

        public class Inner
        {
            public int Value;
        }

        public int Sum(int a, int b) => a + b;
        public void Sum() { /* 同名重载，arity = 0 */ }
        public static int Negate(int v) => -v;
    }

    /// <summary>
    /// ReflectionCache 三层 lazy resolve 单元测试。覆盖：命中 / 未命中 / 嵌套类型 fallback /
    /// KnownMissing 短路 / 字段与方法解析。详见 design.md §6.1，对应任务 2.1。
    /// </summary>
    public class ReflectionCacheTests
    {
        // ---- ResolveType ---------------------------------------------------

        [Fact]
        public void ResolveType_KnownType_ReturnsType_AndIsCached()
        {
            var cache = new ReflectionCache();
            string fullName = typeof(ReflectionCacheOuter).FullName;

            var first = cache.ResolveType(fullName);
            var second = cache.ResolveType(fullName);

            Assert.NotNull(first);
            Assert.Same(typeof(ReflectionCacheOuter), first);
            Assert.Same(first, second); // 引用相等 = 缓存命中
        }

        [Fact]
        public void ResolveType_UnknownType_ReturnsNull_AndShortCircuitsViaKnownMissing()
        {
            var cache = new ReflectionCache();
            const string ghost = "JinguCheat.Overlay.Tests.__DefinitelyDoesNotExist__";

            var first = cache.ResolveType(ghost);
            var second = cache.ResolveType(ghost);

            Assert.Null(first);
            Assert.Null(second);
            Assert.Contains(ghost, cache.KnownMissing);
            Assert.False(cache.IsAvailable(ghost));
        }

        [Fact]
        public void ResolveType_NestedType_FallsBackToPlusSeparator()
        {
            // 用户书写的 "Outer.Inner"（CLR 实际名为 "Outer+Inner"）
            // 缓存应通过最后一个 '.' → '+' 的回退完成解析
            var cache = new ReflectionCache();
            string nestedDotted = typeof(ReflectionCacheOuter).FullName + ".Inner";

            var resolved = cache.ResolveType(nestedDotted);

            Assert.NotNull(resolved);
            Assert.Same(typeof(ReflectionCacheOuter.Inner), resolved);
        }

        [Fact]
        public void ResolveType_NullOrEmpty_ReturnsNull_NoSideEffect()
        {
            var cache = new ReflectionCache();
            Assert.Null(cache.ResolveType(null));
            Assert.Null(cache.ResolveType(string.Empty));
            Assert.Empty(cache.KnownMissing);
        }

        // ---- ResolveField --------------------------------------------------

        [Fact]
        public void ResolveField_PublicAndPrivate_BothResolveAndCache()
        {
            var cache = new ReflectionCache();
            var pub = cache.ResolveField(typeof(ReflectionCacheOuter), "PublicField");
            var priv = cache.ResolveField(typeof(ReflectionCacheOuter), "_hidden");

            Assert.NotNull(pub);
            Assert.NotNull(priv);
            Assert.Same(pub, cache.ResolveField(typeof(ReflectionCacheOuter), "PublicField"));
            Assert.Same(priv, cache.ResolveField(typeof(ReflectionCacheOuter), "_hidden"));
        }

        [Fact]
        public void ResolveField_StaticField_Resolves()
        {
            var cache = new ReflectionCache();
            var fi = cache.ResolveField(typeof(ReflectionCacheOuter), "StaticField");
            Assert.NotNull(fi);
            Assert.True(fi.IsStatic);
        }

        [Fact]
        public void ResolveField_Missing_MarkedKnownMissing()
        {
            var cache = new ReflectionCache();
            var fi = cache.ResolveField(typeof(ReflectionCacheOuter), "NoSuchField");
            Assert.Null(fi);
            string symbol = typeof(ReflectionCacheOuter).FullName + ".NoSuchField";
            Assert.False(cache.IsAvailable(symbol));
        }

        [Fact]
        public void ResolveField_NullOwner_ReturnsNull()
        {
            var cache = new ReflectionCache();
            Assert.Null(cache.ResolveField(null, "X"));
            Assert.Null(cache.ResolveField(typeof(ReflectionCacheOuter), null));
        }

        // ---- ResolveMethod -------------------------------------------------

        [Fact]
        public void ResolveMethod_ExactSignature_ResolvesOverload()
        {
            var cache = new ReflectionCache();
            var twoArg = cache.ResolveMethod(typeof(ReflectionCacheOuter), "Sum", typeof(int), typeof(int));
            Assert.NotNull(twoArg);
            Assert.Equal(2, twoArg.GetParameters().Length);
        }

        [Fact]
        public void ResolveMethod_NoArgs_FindsZeroParamOverload()
        {
            var cache = new ReflectionCache();
            var zero = cache.ResolveMethod(typeof(ReflectionCacheOuter), "Sum");
            Assert.NotNull(zero);
            Assert.Empty(zero.GetParameters());
        }

        [Fact]
        public void ResolveMethod_StaticMethod_Resolves()
        {
            var cache = new ReflectionCache();
            var negate = cache.ResolveMethod(typeof(ReflectionCacheOuter), "Negate", typeof(int));
            Assert.NotNull(negate);
            Assert.True(negate.IsStatic);
        }

        [Fact]
        public void ResolveMethod_Missing_MarkedKnownMissing()
        {
            var cache = new ReflectionCache();
            var mi = cache.ResolveMethod(typeof(ReflectionCacheOuter), "Ghost", typeof(int));
            Assert.Null(mi);
            string symbol = typeof(ReflectionCacheOuter).FullName + ".Ghost(1)";
            Assert.False(cache.IsAvailable(symbol));
        }

        // ---- IsAvailable / MarkUnavailable ---------------------------------

        [Fact]
        public void MarkUnavailable_PreventsFutureResolves_OnSameSymbol()
        {
            var cache = new ReflectionCache();
            const string symbol = "Some.Made.Up.Type";
            cache.MarkUnavailable(symbol);

            Assert.False(cache.IsAvailable(symbol));
            // ResolveType 走的是 fullName 作为 key，与 symbol 同字符串则短路
            Assert.Null(cache.ResolveType(symbol));
        }

        [Fact]
        public void IsAvailable_UntouchedSymbol_ReturnsTrue()
        {
            // 设计：从未触碰的符号不强制预解析，IsAvailable 默认乐观返回 true
            var cache = new ReflectionCache();
            Assert.True(cache.IsAvailable("Anything.Not.Yet.Resolved"));
        }

        // ---- 测试程序集列表注入 -------------------------------------------

        [Fact]
        public void ResolveType_RestrictedAssemblyList_IgnoresOutsideAssemblies()
        {
            // 注入一份"几乎为空"的程序集列表（仅 mscorlib），ReflectionCacheOuter 应该解析不到
            var mscorlib = typeof(string).Assembly;
            var cache = new ReflectionCache(new[] { mscorlib });

            // string 仍可通过 Type.GetType 解析（mscorlib 直走 1 步）
            var s = cache.ResolveType("System.String");
            Assert.Same(typeof(string), s);

            // 测试程序集中的 ReflectionCacheOuter 没在列表里且 Type.GetType 也找不到
            var outer = cache.ResolveType(typeof(ReflectionCacheOuter).FullName);
            Assert.Null(outer);
        }
    }
}
