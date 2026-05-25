using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 任务 2.5 / R24.8：MainThreadDispatcher 队列长度保护单元测试。
    ///
    /// 三条核心断言：
    /// <list type="number">
    /// <item><description><b>低于阈值正常通行</b>：队列计数 &lt;= <see cref="GameBridge.BusyThreshold"/>
    ///     时所有异步写 / Invoke 入口仍走 scheduler，行为与无保护一致。</description></item>
    /// <item><description><b>超过阈值早返 + 推送 toast</b>：队列计数 &gt; 阈值时四个写入口
    ///     （WriteField / WriteStaticField / Invoke / InvokeStatic）跳过 scheduler，
    ///     <c>busyToastSink</c> 收到一次本地化的"修改器繁忙"文案。</description></item>
    /// <item><description><b>BusyThreshold 可调</b>：把阈值临时改为 1，count == 2 立刻拒；
    ///     测试 try / finally 还原默认 200 不污染其它用例。</description></item>
    /// </list>
    ///
    /// 用纯 C# 反射 fixture（<see cref="GameBridgeFixture"/>）做目标，避免 Unity 运行时依赖。
    /// </summary>
    public class GameBridgeBusyTests
    {
        // ---- 工具 -----------------------------------------------------------

        /// <summary>构造一个内联 scheduler 的 GameBridge，并暴露 toast 捕获列表与 scheduler 调用次数。</summary>
        private static (GameBridge bridge, List<string> toasts, Func<int> hits) MakeBridgeWithProbes(Func<int> pendingCounter)
        {
            var captured = new List<string>();
            int hits = 0;
            var br = new GameBridge(
                scheduler: a => { hits++; a(); },
                pendingCounter: pendingCounter,
                log: null);
            br.SetBusyToastSink(text => captured.Add(text));
            return (br, captured, () => hits);
        }

        // ---- 1) 阈值以下正常执行 -------------------------------------------

        [Fact]
        public void WriteField_BelowThreshold_RunsNormally()
        {
            var (br, toasts, hits) = MakeBridgeWithProbes(() => 0);
            var fx = new GameBridgeFixture { Hp = 1 };

            br.WriteField(fx, "Hp", 42);

            Assert.Equal(42, fx.Hp);
            Assert.Equal(1, hits());
            Assert.Empty(toasts);
        }

        [Fact]
        public void WriteField_AtThreshold_StillRuns()
        {
            // 阈值是 strict greater-than：count == BusyThreshold 仍允许通过
            var (br, toasts, hits) = MakeBridgeWithProbes(() => GameBridge.BusyThreshold);
            var fx = new GameBridgeFixture { Hp = 1 };

            br.WriteField(fx, "Hp", 7);

            Assert.Equal(7, fx.Hp);
            Assert.Equal(1, hits());
            Assert.Empty(toasts);
        }

        // ---- 2) 阈值以上拒绝写入 -------------------------------------------

        [Fact]
        public void WriteField_AboveThreshold_SkipsAndPushesToast()
        {
            var (br, toasts, hits) = MakeBridgeWithProbes(() => GameBridge.BusyThreshold + 1);
            var fx = new GameBridgeFixture { Hp = 1 };

            br.WriteField(fx, "Hp", 9999);

            Assert.Equal(1, fx.Hp);                 // 字段未变更
            Assert.Equal(0, hits());                 // scheduler 没被调用
            Assert.Single(toasts);
            Assert.Equal("修改器繁忙，请稍后再试", toasts[0]);
        }

        [Fact]
        public void WriteStaticField_AboveThreshold_SkipsAndPushesToast()
        {
            var (br, toasts, hits) = MakeBridgeWithProbes(() => GameBridge.BusyThreshold + 50);
            GameBridgeFixture.StaticCounter = 11;

            br.WriteStaticField(typeof(GameBridgeFixture).FullName, "StaticCounter", 99);

            Assert.Equal(11, GameBridgeFixture.StaticCounter);
            Assert.Equal(0, hits());
            Assert.Single(toasts);
        }

        [Fact]
        public void Invoke_AboveThreshold_SkipsAndPushesToast()
        {
            var (br, toasts, hits) = MakeBridgeWithProbes(() => GameBridge.BusyThreshold + 1);
            var fx = new GameBridgeFixture();
            GameBridgeFixture.StaticCounter = 0;

            br.Invoke(fx, "Greet", "kiro");

            Assert.Equal(0, hits());
            Assert.Single(toasts);
        }

        [Fact]
        public void InvokeStatic_AboveThreshold_SkipsAndPushesToast()
        {
            var (br, toasts, hits) = MakeBridgeWithProbes(() => GameBridge.BusyThreshold + 1);

            br.InvokeStatic(typeof(GameBridgeFixture).FullName, "NegateStatic", 5);

            Assert.Equal(0, hits());
            Assert.Single(toasts);
        }

        // ---- 3) BusyThreshold 可调 ------------------------------------------

        [Fact]
        public void BusyThreshold_IsConfigurable()
        {
            int original = GameBridge.BusyThreshold;
            try
            {
                GameBridge.BusyThreshold = 1;
                var (br, toasts, hits) = MakeBridgeWithProbes(() => 2);
                var fx = new GameBridgeFixture { Hp = 5 };

                br.WriteField(fx, "Hp", 99);

                Assert.Equal(5, fx.Hp);
                Assert.Equal(0, hits());
                Assert.Single(toasts);
            }
            finally
            {
                GameBridge.BusyThreshold = original;
            }
        }

        [Fact]
        public void BusyThreshold_RaiseAllowsLargeQueues()
        {
            // 把阈值抬到 10000，模拟"很挤的队列"也能通行
            int original = GameBridge.BusyThreshold;
            try
            {
                GameBridge.BusyThreshold = 10_000;
                var (br, toasts, hits) = MakeBridgeWithProbes(() => 5_000);
                var fx = new GameBridgeFixture { Hp = 1 };

                br.WriteField(fx, "Hp", 12345);

                Assert.Equal(12345, fx.Hp);
                Assert.Equal(1, hits());
                Assert.Empty(toasts);
            }
            finally
            {
                GameBridge.BusyThreshold = original;
            }
        }

        // ---- 4) 鲁棒性：sink 缺失 / 计数器抛异常 ---------------------------

        [Fact]
        public void NoToastSink_AboveThreshold_StillSkipsWithoutCrash()
        {
            // 不挂 sink：拒绝写入但不应抛 NRE
            int hits = 0;
            var br = new GameBridge(
                scheduler: a => { hits++; a(); },
                pendingCounter: () => GameBridge.BusyThreshold + 1,
                log: null);
            var fx = new GameBridgeFixture { Hp = 7 };

            br.WriteField(fx, "Hp", 999);

            Assert.Equal(7, fx.Hp);
            Assert.Equal(0, hits);
        }

        [Fact]
        public void PendingCounterThrows_FallsBackToAllow()
        {
            // 计数器抛异常时按"未繁忙"处理，避免读 PendingCount 故障锁死所有写入
            var (br, toasts, hits) = MakeBridgeWithProbes(() => throw new InvalidOperationException("sim"));
            var fx = new GameBridgeFixture { Hp = 1 };

            br.WriteField(fx, "Hp", 88);

            Assert.Equal(88, fx.Hp);
            Assert.Equal(1, hits());
            Assert.Empty(toasts);
        }
    }
}
