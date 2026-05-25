using System;
using System.Collections.Generic;
using System.Reflection;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// <see cref="PathResolver"/> 单元测试(任务 9.4 - PathResolver 部分)。
    /// </summary>
    /// <remarks>
    /// 测试场景:
    /// <list type="bullet">
    /// <item><description>静态字段直接命中(<c>FakeStaticHost.s_value</c>)。</description></item>
    /// <item><description>实例字段链 (<c>FakeStaticHost.Inst.m_value</c>) —— 通过 <c>Instance</c> 取实例后逐段下钻。</description></item>
    /// <item><description>属性命中(static / instance)。</description></item>
    /// <item><description>贪心匹配最长 Type 前缀:含命名空间的 <c>Outer.Inner</c>。</description></item>
    /// <item><description>路径以 <c>Instance</c> 结尾时自动取单例。</description></item>
    /// <item><description>失败路径:Type 不存在 / 中段 null / 最末段不存在。</description></item>
    /// </list>
    /// </remarks>
    public sealed class PathResolverTests
    {
        // ---- 测试 fixture(本进程类型,不依赖 Assembly-CSharp) ---------------

        public sealed class FakeRoot
        {
            public int m_value = 42;
            public FakeChild m_child = new FakeChild();
            public string m_name = "root";
        }

        public sealed class FakeChild
        {
            public int m_inner = 7;
            public string m_label = "child";
        }

        public static class FakeStaticHost
        {
            public static int s_value = 100;
            public static FakeRoot Inst = new FakeRoot();

            // 模拟 MonoSingleton<T>.Instance 模式
            public static FakeRoot Instance => Inst;

            public static string Greeting { get; set; } = "hello";
        }

        // 模拟带命名空间的嵌套 Type:Outer.Inner 整个串作为类型名
        public sealed class OuterInner
        {
            public int m_field = 1;
        }

        // ---- 帮手 ---------------------------------------------------------

        private static PathResolver MakeResolver()
        {
            // ReflectionCache 在测试中默认走 AppDomain.CurrentDomain.GetAssemblies(),
            // 但需要按 PathResolver 中"无命名空间"的字符串去找 FakeStaticHost / FakeRoot。
            // FakeRoot / FakeStaticHost / FakeChild 都在 namespace JinguCheat.Overlay.Tests 下,
            // 所以测试用全限定名访问。
            var cache = new ReflectionCache();
            var probe = new MonoSingletonProbe();
            return new PathResolver(cache, probe);
        }

        // ---- 静态字段 ------------------------------------------------------

        [Fact]
        public void Resolve_StaticField_ReturnsFieldInfo_AndIsStatic()
        {
            var r = MakeResolver();
            string path = typeof(FakeStaticHost).FullName + ".s_value";

            Assert.True(r.TryResolve(path, out var res, out var err), err);
            Assert.IsAssignableFrom<FieldInfo>(res.FinalMember);
            Assert.Null(res.FinalInstance);
            Assert.True(res.IsStatic);
            Assert.Equal(typeof(int), res.ValueType);

            // 通过 ReadValue 取值
            Assert.Equal(100, res.ReadValue());
        }

        // ---- 静态属性 ------------------------------------------------------

        [Fact]
        public void Resolve_StaticProperty_ReturnsPropertyInfo()
        {
            var r = MakeResolver();
            string path = typeof(FakeStaticHost).FullName + ".Greeting";

            Assert.True(r.TryResolve(path, out var res, out var err), err);
            Assert.IsAssignableFrom<PropertyInfo>(res.FinalMember);
            Assert.True(res.IsStatic);
            Assert.Equal(typeof(string), res.ValueType);
            Assert.Equal("hello", res.ReadValue());
        }

        // ---- 实例链 + Instance 自动取 -----------------------------------

        [Fact]
        public void Resolve_InstanceChainViaInstance_ResolvesFinalField()
        {
            var r = MakeResolver();
            // FakeStaticHost.Instance 是单例风格属性,PathResolver 应该能直接走属性 getter
            string path = typeof(FakeStaticHost).FullName + ".Instance.m_child.m_inner";

            Assert.True(r.TryResolve(path, out var res, out var err), err);
            Assert.IsAssignableFrom<FieldInfo>(res.FinalMember);
            Assert.Equal("m_inner", res.FinalMember.Name);
            Assert.Equal(typeof(int), res.ValueType);
            Assert.False(res.IsStatic);

            Assert.Equal(7, res.ReadValue());
        }

        // ---- 路径以 Instance 结尾 -----------------------------------------

        [Fact]
        public void Resolve_PathEndsWithInstance_ReturnsSingletonInstance()
        {
            var r = MakeResolver();
            string path = typeof(FakeStaticHost).FullName + ".Instance";

            Assert.True(r.TryResolve(path, out var res, out var err), err);
            // 该路径以 Instance 属性结尾 —— 对应 PropertyInfo
            Assert.IsAssignableFrom<PropertyInfo>(res.FinalMember);
            Assert.Equal(typeof(FakeRoot), res.ValueType);
            // PropertyInfo 走静态属性
            Assert.True(res.IsStatic);
        }

        // ---- 贪心匹配最长 Type 前缀 ---------------------------------------

        [Fact]
        public void Resolve_GreedyTypePrefix_MatchesLongest()
        {
            var r = MakeResolver();
            // PathResolver.TryResolve 应当把 "JinguCheat.Overlay.Tests.PathResolverTests+OuterInner" 这种
            // 嵌套类型名也识别出来。FullName 中的 + 是 CLR 嵌套分隔符,
            // ReflectionCache 内部的 LookupNestedFallback 把最后一个 . 替换为 + 就能命中。
            string path = typeof(OuterInner).FullName.Replace('+', '.') + ".m_field";

            Assert.True(r.TryResolve(path, out var res, out var err), err);
            Assert.Equal("m_field", res.FinalMember.Name);
            Assert.Equal(typeof(int), res.ValueType);
        }

        // ---- 失败路径:Type 不存在 -----------------------------------------

        [Fact]
        public void Resolve_TypeNotFound_ReturnsFalseWithError()
        {
            var r = MakeResolver();

            bool ok = r.TryResolve("This.Type.Does.Not.Exist", out _, out var err);
            Assert.False(ok);
            Assert.Contains("无法解析 Type 前缀", err);
        }

        // ---- 失败路径:整路径只到 Type ---------------------------------------

        [Fact]
        public void Resolve_PathOnlyType_ReturnsFalse()
        {
            var r = MakeResolver();
            string path = typeof(FakeRoot).FullName;
            bool ok = r.TryResolve(path, out _, out var err);
            Assert.False(ok);
            Assert.Contains("缺少成员名", err);
        }

        // ---- 失败路径:中段 null -----------------------------------------

        [Fact]
        public void Resolve_NullInTheMiddle_ReturnsFalse()
        {
            var r = MakeResolver();

            // 把 Inst.m_child 临时清成 null,然后再恢复
            var saved = FakeStaticHost.Inst.m_child;
            try
            {
                FakeStaticHost.Inst.m_child = null;
                string path = typeof(FakeStaticHost).FullName + ".Instance.m_child.m_inner";
                bool ok = r.TryResolve(path, out _, out var err);
                Assert.False(ok);
                Assert.Contains("当前为 null", err);
            }
            finally
            {
                FakeStaticHost.Inst.m_child = saved;
            }
        }

        // ---- 失败路径:最末段不存在 ---------------------------------------

        [Fact]
        public void Resolve_LastSegmentNotFound_ReturnsFalse()
        {
            var r = MakeResolver();
            string path = typeof(FakeStaticHost).FullName + ".Instance.m_doesNotExist";

            bool ok = r.TryResolve(path, out _, out var err);
            Assert.False(ok);
            Assert.Contains("找不到字段", err);
        }

        // ---- 边界:path 为 null / 空 ---------------------------------------

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Resolve_EmptyPath_ReturnsFalse(string path)
        {
            var r = MakeResolver();
            bool ok = r.TryResolve(path, out _, out var err);
            Assert.False(ok);
            Assert.NotNull(err);
        }

        // ---- 失败路径:依赖为空 -----------------------------------------

        [Fact]
        public void Ctor_NullDeps_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => new PathResolver(null, new MonoSingletonProbe()));
            Assert.Throws<ArgumentNullException>(() => new PathResolver(new ReflectionCache(), null));
        }
    }
}
