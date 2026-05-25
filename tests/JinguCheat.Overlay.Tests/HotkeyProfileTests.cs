using System;
using JinguCheat.Overlay.Cheat.Hotkey;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// HotkeyProfile 任务 8.1 单元测试。覆盖 design.md §13.1 与 R22.1 / R22.2 / R22.3 / R22.7 / R22.8:
    /// <list type="bullet">
    /// <item><description>Register / RegisterAction 双别名都把动作写入 Actions 字典。</description></item>
    /// <item><description>Rebind 修改 CurrentKey + CurrentModifiers,Handler 引用不变。</description></item>
    /// <item><description>Rebind 未注册的 actionId → false。</description></item>
    /// <item><description>TryDispatch 命中时同步调 Handler 并返回 true。</description></item>
    /// <item><description>TryDispatch 未命中时返回 false 且不调 Handler。</description></item>
    /// <item><description>修饰键归一化:"Ctrl|Shift" 与 "Shift|Ctrl" 等价。</description></item>
    /// <item><description>主键大小写无关:"home" 命中 "Home"。</description></item>
    /// <item><description>R22.8 前台窗口非游戏进程 → TryDispatch 一律返回 false 且不调 Handler。</description></item>
    /// <item><description>Handler 抛异常:返回 true(已消费),不向上冒泡。</description></item>
    /// <item><description>Rebind 后旧绑定立即失效,新绑定立即生效。</description></item>
    /// </list>
    /// </summary>
    public sealed class HotkeyProfileTests
    {
        // ---- 工厂 ---------------------------------------------------------

        /// <summary>构造一个总是判定"游戏在前台"的 profile,避开 Win32 副作用。</summary>
        private static HotkeyProfile NewForeground() => new HotkeyProfile(() => true);

        /// <summary>构造一个总是判定"游戏不在前台"的 profile,用于 R22.8 验证。</summary>
        private static HotkeyProfile NewBackground() => new HotkeyProfile(() => false);

        // ---- 注册 ---------------------------------------------------------

        [Fact]
        public void Register_AddsActionIntoDictionary()
        {
            var profile = NewForeground();
            var act = new HotkeyAction("test.toggle", "Toggle", "F1", "None", () => { });

            profile.Register(act);

            Assert.True(profile.Actions.ContainsKey("test.toggle"));
            Assert.Same(act, profile.Actions["test.toggle"]);
            Assert.Same(act, profile.GetAction("test.toggle"));
        }

        [Fact]
        public void RegisterAction_AndRegister_AreEquivalent()
        {
            var profile = NewForeground();
            var a = new HotkeyAction("a", "", "F1", "None", null);
            var b = new HotkeyAction("b", "", "F2", "None", null);

            profile.RegisterAction(a);
            profile.Register(b);

            Assert.Equal(2, profile.Actions.Count);
        }

        [Fact]
        public void Register_SameId_OverwritesPreviousAction()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("dup", "", "F1", "None", null));
            var second = new HotkeyAction("dup", "", "F2", "None", null);

            profile.Register(second);

            Assert.Same(second, profile.GetAction("dup"));
        }

        [Fact]
        public void Register_NullAction_Throws()
        {
            var profile = NewForeground();
            Assert.Throws<ArgumentNullException>(() => profile.Register(null));
        }

        // ---- HotkeyAction 默认值 -----------------------------------------

        [Fact]
        public void HotkeyAction_Constructor_InitializesCurrentToDefaults()
        {
            var act = new HotkeyAction("x", "X", "Home", "Shift", null);

            Assert.Equal("Home", act.DefaultKey);
            Assert.Equal("Shift", act.Modifiers);
            Assert.Equal("Home", act.CurrentKey);
            Assert.Equal("Shift", act.CurrentModifiers);
        }

        [Fact]
        public void HotkeyAction_Constructor_NormalizesModifiers()
        {
            // "Shift|Ctrl" 归一化为 "Ctrl|Shift"
            var act = new HotkeyAction("x", "", "F1", "Shift|Ctrl", null);
            Assert.Equal("Ctrl|Shift", act.Modifiers);
            Assert.Equal("Ctrl|Shift", act.CurrentModifiers);
        }

        // ---- Rebind -------------------------------------------------------

        [Fact]
        public void Rebind_UpdatesCurrentKeyAndModifiers_PreservesHandler()
        {
            var profile = NewForeground();
            int hits = 0;
            Action handler = () => hits++;
            var act = new HotkeyAction("rebind", "", "F1", "None", handler);
            profile.Register(act);

            var ok = profile.Rebind("rebind", "F2", "Ctrl");

            Assert.True(ok);
            Assert.Equal("F2", act.CurrentKey);
            Assert.Equal("Ctrl", act.CurrentModifiers);
            // Handler 引用不变
            Assert.Same(handler, act.Handler);
            // DefaultKey / Modifiers 仍是构造时的值
            Assert.Equal("F1", act.DefaultKey);
            Assert.Equal("None", act.Modifiers);
        }

        [Fact]
        public void Rebind_UnknownActionId_ReturnsFalse()
        {
            var profile = NewForeground();

            var ok = profile.Rebind("nope", "F1", "None");

            Assert.False(ok);
        }

        [Fact]
        public void Rebind_NullOrEmptyActionId_ReturnsFalse()
        {
            var profile = NewForeground();
            Assert.False(profile.Rebind(null, "F1", "None"));
            Assert.False(profile.Rebind("", "F1", "None"));
        }

        [Fact]
        public void Rebind_NormalizesModifiersOrder()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("x", "", "F1", "None", null));

            profile.Rebind("x", "F2", "Alt|Ctrl|Shift");

            Assert.Equal("Ctrl|Shift|Alt", profile.GetAction("x").CurrentModifiers);
        }

        [Fact]
        public void Rebind_NullKey_ClearsBindingSoTryDispatchMisses()
        {
            var profile = NewForeground();
            int hits = 0;
            profile.Register(new HotkeyAction("x", "", "F1", "None", () => hits++));

            profile.Rebind("x", null, "None");

            Assert.False(profile.TryDispatch("F1", "None"));
            Assert.Equal(0, hits);
        }

        // ---- TryDispatch --------------------------------------------------

        [Fact]
        public void TryDispatch_HitsRegisteredAction_AndInvokesHandler()
        {
            var profile = NewForeground();
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));

            var dispatched = profile.TryDispatch("F1", "None");

            Assert.True(dispatched);
            Assert.Equal(1, hits);
        }

        [Fact]
        public void TryDispatch_NonMatchingKey_ReturnsFalse_NoHandler()
        {
            var profile = NewForeground();
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));

            var dispatched = profile.TryDispatch("F2", "None");

            Assert.False(dispatched);
            Assert.Equal(0, hits);
        }

        [Fact]
        public void TryDispatch_NonMatchingModifiers_ReturnsFalse()
        {
            var profile = NewForeground();
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));

            var dispatched = profile.TryDispatch("F1", "Ctrl");

            Assert.False(dispatched);
            Assert.Equal(0, hits);
        }

        [Fact]
        public void TryDispatch_KeyComparison_IsCaseInsensitive()
        {
            var profile = NewForeground();
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "Home", "None", () => hits++));

            Assert.True(profile.TryDispatch("home", "None"));
            Assert.True(profile.TryDispatch("HOME", "None"));
            Assert.Equal(2, hits);
        }

        [Fact]
        public void TryDispatch_ModifiersAreOrderInsensitive()
        {
            var profile = NewForeground();
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "Home", "Ctrl|Shift", () => hits++));

            Assert.True(profile.TryDispatch("Home", "Shift|Ctrl"));
            Assert.True(profile.TryDispatch("Home", "Ctrl|Shift"));
            Assert.Equal(2, hits);
        }

        [Fact]
        public void TryDispatch_EmptyKey_ReturnsFalse()
        {
            var profile = NewForeground();
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));

            Assert.False(profile.TryDispatch(null, "None"));
            Assert.False(profile.TryDispatch("", "None"));
            Assert.Equal(0, hits);
        }

        [Fact]
        public void TryDispatch_NullModifiers_TreatedAsNone()
        {
            var profile = NewForeground();
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));

            Assert.True(profile.TryDispatch("F1", null));
            Assert.Equal(1, hits);
        }

        // ---- R22.8 前台窗口检查 ------------------------------------------

        [Fact]
        public void TryDispatch_NotForeground_ReturnsFalse_NoHandler()
        {
            var profile = NewBackground();
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));

            var dispatched = profile.TryDispatch("F1", "None");

            Assert.False(dispatched);
            Assert.Equal(0, hits);
        }

        [Fact]
        public void TryDispatch_ForegroundProbeThrows_TreatedAsBackground()
        {
            var profile = new HotkeyProfile(() => throw new InvalidOperationException("probe broken"));
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));

            // 探针抛异常 → 视为非前台,不应抛出到调用方,不应调 Handler
            var dispatched = profile.TryDispatch("F1", "None");

            Assert.False(dispatched);
            Assert.Equal(0, hits);
        }

        // ---- 命中后 Rebind / 多动作 --------------------------------------

        [Fact]
        public void Rebind_OldBindingReleased_NewBindingActive()
        {
            var profile = NewForeground();
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));

            // 重绑到 F2
            Assert.True(profile.Rebind("a", "F2", "None"));

            // 旧 F1 不再命中
            Assert.False(profile.TryDispatch("F1", "None"));
            // 新 F2 命中
            Assert.True(profile.TryDispatch("F2", "None"));
            Assert.Equal(1, hits);
        }

        [Fact]
        public void TryDispatch_OnlyFirstMatchInvoked_WhenDuplicateBindings()
        {
            // 当两个动作绑到同一 (key, modifiers) 时,实现选 first-match 后立即返回。
            // 测试只保证"恰好一个"被调用,不约束具体哪一个——避免依赖 Dictionary 枚举顺序。
            var profile = NewForeground();
            int totalHits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => totalHits++));
            profile.Register(new HotkeyAction("b", "", "F1", "None", () => totalHits++));

            Assert.True(profile.TryDispatch("F1", "None"));
            Assert.Equal(1, totalHits);
        }

        // ---- Handler 异常隔离 --------------------------------------------

        [Fact]
        public void TryDispatch_HandlerThrows_StillReturnsTrue_DoesNotPropagate()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None",
                () => throw new InvalidOperationException("boom")));

            // 不应抛出,且仍视为已消费
            var dispatched = profile.TryDispatch("F1", "None");

            Assert.True(dispatched);
        }

        [Fact]
        public void TryDispatch_NullHandler_StillReturnsTrue()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));

            var dispatched = profile.TryDispatch("F1", "None");

            Assert.True(dispatched);
        }

        // ---- 默认前台探针(集成保证)-------------------------------------

        [Fact]
        public void DefaultForegroundProbe_DoesNotThrow_OnConstruction()
        {
            // 不注入桩函数:确保默认 P/Invoke 路径在 xUnit 进程内至少不会因
            // user32.dll 缺失或类型加载失败抛异常。具体返回值不做断言——
            // CI 上当前进程通常不是前台,期望 false;但本测试只验证"调用安全"。
            var profile = new HotkeyProfile();
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => { }));

            var ex = Record.Exception(() => profile.TryDispatch("F1", "None"));

            Assert.Null(ex);
        }
    }
}
