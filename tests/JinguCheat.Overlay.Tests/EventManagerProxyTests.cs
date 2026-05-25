using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // Fake 游戏类型：模拟 EventManager.Send(EventEnum, params object[])
    // 让 EventManagerProxy 在 xUnit 进程内可以不依赖 Assembly-CSharp.dll
    // 跑通"按类型名解析 + 单例 + EnumValue + Invoke"全链路。
    // ============================================================

    /// <summary>
    /// 模拟 <c>EventManager</c> 单例。<see cref="MonoSingletonProbe"/> 同时支持
    /// PropertyInfo 与 FieldInfo 两种 <c>Instance</c> 暴露形式 —— 这里用静态字段，
    /// 走 FieldInfo 兜底分支（与 FakeSaveManager 保持一致）。
    /// </summary>
    public sealed class FakeEventManager
    {
        public static FakeEventManager Instance;

        /// <summary>每次 <c>Send</c> 的实参快照（kind + args 副本），按时间顺序保存。</summary>
        public List<(FakeEventEnum kind, object[] args)> Calls = new List<(FakeEventEnum, object[])>();

        public void Send(FakeEventEnum kind, params object[] args)
        {
            // 拷贝一份 args 避免外部数组复用让断言看到错误的最新值
            object[] copy = args == null ? Array.Empty<object>() : (object[])args.Clone();
            Calls.Add((kind, copy));
        }
    }

    public enum FakeEventEnum
    {
        NpcChange,
        NpcShowChange,
        NpcRefresh,
        EquipChange,
        UseItem,
    }

    // ============================================================
    // EventManagerProxy 单元测试（任务 3.4）
    // ============================================================

    /// <summary>
    /// 验证 <see cref="EventManagerProxy"/>：
    /// <list type="bullet">
    /// <item><description><c>TrySend</c>：合法 enum 名分发到 <c>EventManager.Send</c>，参数透传；</description></item>
    /// <item><description>异常路径（enum / 单例 / 类型缺失）一律静默返回 false 不抛；</description></item>
    /// <item><description><c>TrySendAny</c>：候选名按序首个成功即返回，全部失败返回 false；</description></item>
    /// <item><description>params 反射语义：<c>args</c> 原样作为 <c>object[]</c> 形参传入，不被摊平。</description></item>
    /// </list>
    /// </summary>
    public class EventManagerProxyTests
    {
        // 生产 proxy：用 fake 类型名替换游戏类型名，scheduler 内联同步执行，
        // Invoke 立即落到 FakeEventManager.Send 上（无需等真实主线程）。
        private static EventManagerProxy MakeProxy(GameBridge bridge = null)
        {
            bridge ??= new GameBridge(action => action(), null);
            return new EventManagerProxy(
                bridge,
                eventManagerTypeName: typeof(FakeEventManager).FullName,
                eventEnumTypeName: typeof(FakeEventEnum).FullName);
        }

        private static FakeEventManager Arm()
        {
            var em = new FakeEventManager();
            FakeEventManager.Instance = em;
            return em;
        }

        private static void Disarm()
        {
            FakeEventManager.Instance = null;
        }

        // ---- TrySend：成功路径 -------------------------------------------

        [Fact]
        public void TrySend_DispatchesWithBoxedEnumAndArgs()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                bool ok = proxy.TrySend("NpcChange", 1001, "extra");

                Assert.True(ok);
                Assert.Single(em.Calls);
                Assert.Equal(FakeEventEnum.NpcChange, em.Calls[0].kind);
                Assert.Equal(new object[] { 1001, "extra" }, em.Calls[0].args);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySend_AcceptsCaseInsensitiveEnumName()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                bool ok = proxy.TrySend("npcchange");

                Assert.True(ok);
                Assert.Single(em.Calls);
                Assert.Equal(FakeEventEnum.NpcChange, em.Calls[0].kind);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySend_NoVarargs_PassesEmptyArray()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                bool ok = proxy.TrySend("EquipChange");

                Assert.True(ok);
                Assert.Single(em.Calls);
                Assert.Equal(FakeEventEnum.EquipChange, em.Calls[0].kind);
                // 关键断言：游戏方法的 params object[] 形参收到的是空数组而非 null,
                // 否则游戏侧 args.Length 等访问会 NRE。
                Assert.NotNull(em.Calls[0].args);
                Assert.Empty(em.Calls[0].args);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySend_PreservesArgOrderAndTypes()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                bool ok = proxy.TrySend("UseItem", 42, true, 3.14f, "name");

                Assert.True(ok);
                Assert.Equal(new object[] { 42, true, 3.14f, "name" }, em.Calls[0].args);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySend_MultipleCallsAccumulate()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                Assert.True(proxy.TrySend("NpcChange", 1));
                Assert.True(proxy.TrySend("NpcRefresh", 2));
                Assert.True(proxy.TrySend("EquipChange"));

                Assert.Equal(3, em.Calls.Count);
                Assert.Equal(FakeEventEnum.NpcChange, em.Calls[0].kind);
                Assert.Equal(FakeEventEnum.NpcRefresh, em.Calls[1].kind);
                Assert.Equal(FakeEventEnum.EquipChange, em.Calls[2].kind);
            }
            finally { Disarm(); }
        }

        // ---- TrySend：失败路径（全部静默返回 false） -----------------------

        [Fact]
        public void TrySend_UnknownEnumName_ReturnsFalseSilently()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                bool ok = proxy.TrySend("DefinitelyNotInEnum", 1);

                Assert.False(ok);
                Assert.Empty(em.Calls);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySend_NullOrEmptyEnumName_ReturnsFalseSilently()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                Assert.False(proxy.TrySend(null, 1));
                Assert.False(proxy.TrySend(string.Empty, 1));
                Assert.Empty(em.Calls);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySend_SingletonNull_ReturnsFalseSilently()
        {
            FakeEventManager.Instance = null;
            var proxy = MakeProxy();

            bool ok = proxy.TrySend("NpcChange", 1);

            // 单例未就绪时静默跳过，符合 Boot 阶段 / 场景未加载的语义
            Assert.False(ok);
        }

        [Fact]
        public void TrySend_UnresolvableEventManagerType_ReturnsFalseSilently()
        {
            var bridge = new GameBridge(action => action(), null);
            var proxy = new EventManagerProxy(
                bridge,
                eventManagerTypeName: "Definitely.Not.Exists.EventManager",
                eventEnumTypeName: typeof(FakeEventEnum).FullName);

            bool ok = proxy.TrySend("NpcChange", 1);

            Assert.False(ok);
        }

        [Fact]
        public void TrySend_UnresolvableEventEnumType_ReturnsFalseSilently()
        {
            var em = Arm();
            try
            {
                var bridge = new GameBridge(action => action(), null);
                var proxy = new EventManagerProxy(
                    bridge,
                    eventManagerTypeName: typeof(FakeEventManager).FullName,
                    eventEnumTypeName: "Definitely.Not.Exists.EventEnum");

                bool ok = proxy.TrySend("NpcChange", 1);

                Assert.False(ok);
                Assert.Empty(em.Calls);
            }
            finally { Disarm(); }
        }

        // ---- TrySendAny：候选重试 ---------------------------------------

        [Fact]
        public void TrySendAny_FirstValidCandidate_Wins()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                bool ok = proxy.TrySendAny(
                    new[] { "NpcChange", "NpcShowChange", "NpcRefresh" },
                    1001);

                Assert.True(ok);
                // 命中后立刻返回，后续候选不再尝试
                Assert.Single(em.Calls);
                Assert.Equal(FakeEventEnum.NpcChange, em.Calls[0].kind);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySendAny_SkipsUnknownNamesAndSucceedsOnValid()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                bool ok = proxy.TrySendAny(
                    new[] { "NotAnEnum", "AnotherMiss", "NpcRefresh" },
                    9);

                Assert.True(ok);
                Assert.Single(em.Calls);
                Assert.Equal(FakeEventEnum.NpcRefresh, em.Calls[0].kind);
                Assert.Equal(new object[] { 9 }, em.Calls[0].args);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySendAny_AllCandidatesFail_ReturnsFalse()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                bool ok = proxy.TrySendAny(
                    new[] { "Bogus1", "Bogus2", "Bogus3" },
                    1);

                Assert.False(ok);
                Assert.Empty(em.Calls);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySendAny_NullOrEmptyCandidates_ReturnsFalse()
        {
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                Assert.False(proxy.TrySendAny(null, 1));
                Assert.False(proxy.TrySendAny(Array.Empty<string>(), 1));
                Assert.Empty(em.Calls);
            }
            finally { Disarm(); }
        }

        [Fact]
        public void TrySendAny_PassesArgsThroughUnflattened()
        {
            // 防回归：TrySendAny 把 args 转发到 TrySend 时，不能再被 params 摊平一次包成
            // 二维 object[][]，否则游戏侧 Send(EventEnum, params object[]) 收到的是 [object[]]
            // 而不是 [a, b, c]。
            var em = Arm();
            try
            {
                var proxy = MakeProxy();

                bool ok = proxy.TrySendAny(new[] { "NpcChange" }, "a", "b", 3);

                Assert.True(ok);
                Assert.Single(em.Calls);
                Assert.Equal(new object[] { "a", "b", 3 }, em.Calls[0].args);
            }
            finally { Disarm(); }
        }
    }
}
