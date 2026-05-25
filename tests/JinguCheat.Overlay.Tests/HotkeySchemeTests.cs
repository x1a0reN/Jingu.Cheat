using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Hotkey;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// HotkeyProfile 任务 8.4 方案切换单元测试。覆盖 R22.4 / R22.7 与 design.md §13:
    /// <list type="bullet">
    /// <item><description>DefineScheme 注册并可被 SwitchScheme 命中。</description></item>
    /// <item><description>SwitchScheme 把方案内列出的动作绑定全部应用。</description></item>
    /// <item><description>方案中未列出的动作保持原绑定不动。</description></item>
    /// <item><description>未知方案名 / 空名 → false,不修改 ActiveScheme。</description></item>
    /// <item><description>修饰键归一化:"Shift|Ctrl" 与 "Ctrl|Shift" 在方案里等价。</description></item>
    /// <item><description>切换不破坏 Handler 引用——TryDispatch 仍命中原回调。</description></item>
    /// <item><description>注入 ConfigStore 时,切换会 MarkDirty 并把方案名写入 Hotkeys.ActiveScheme。</description></item>
    /// <item><description>R22.4 性能预算:百量级动作的方案切换在 100ms 内完成。</description></item>
    /// <item><description>DefineScheme 同名重复调用为覆盖语义。</description></item>
    /// </list>
    /// </summary>
    public sealed class HotkeySchemeTests : IDisposable
    {
        private readonly string _tempDir;

        public HotkeySchemeTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(),
                "JinguCheat.HotkeySchemeTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
            catch { /* ignore */ }
        }

        // ---- helpers ------------------------------------------------------

        /// <summary>构造一个总是判定"游戏在前台"的 profile,避开 Win32 副作用。</summary>
        private static HotkeyProfile NewForeground() => new HotkeyProfile(() => true);

        private static IDictionary<string, (string Key, string Modifiers)> Bindings(
            params (string Id, string Key, string Modifiers)[] items)
        {
            var d = new Dictionary<string, (string Key, string Modifiers)>(StringComparer.Ordinal);
            foreach (var x in items) d[x.Id] = (x.Key, x.Modifiers);
            return d;
        }

        // ---- DefineScheme -------------------------------------------------

        [Fact]
        public void DefineScheme_NullOrEmptyName_ReturnsFalse()
        {
            var profile = NewForeground();

            Assert.False(profile.DefineScheme(null, Bindings()));
            Assert.False(profile.DefineScheme("", Bindings()));
            Assert.Empty(profile.DefinedSchemes);
        }

        [Fact]
        public void DefineScheme_NullBindings_RegistersEmptyScheme()
        {
            var profile = NewForeground();

            Assert.True(profile.DefineScheme("empty", null));
            Assert.Contains("empty", profile.DefinedSchemes);
        }

        [Fact]
        public void DefineScheme_SameName_OverwritesPreviousBindings()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));

            profile.DefineScheme("scheme", Bindings(("a", "F2", "None")));
            profile.DefineScheme("scheme", Bindings(("a", "F3", "Ctrl")));
            profile.SwitchScheme("scheme");

            // 第二次定义应当覆盖第一次
            Assert.Equal("F3", profile.GetAction("a").CurrentKey);
            Assert.Equal("Ctrl", profile.GetAction("a").CurrentModifiers);
        }

        // ---- SwitchScheme 基本路径 ---------------------------------------

        [Fact]
        public void ActiveScheme_DefaultsToDefault()
        {
            var profile = NewForeground();
            Assert.Equal(HotkeyProfile.SchemeDefault, profile.ActiveScheme);
        }

        [Fact]
        public void SwitchScheme_AppliesAllListedBindings()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.Register(new HotkeyAction("b", "", "F2", "None", null));
            profile.Register(new HotkeyAction("c", "", "F3", "None", null));

            profile.DefineScheme(HotkeyProfile.SchemeCombat, Bindings(
                ("a", "Q", "None"),
                ("b", "W", "Shift"),
                ("c", "E", "Ctrl|Alt")));

            Assert.True(profile.SwitchScheme(HotkeyProfile.SchemeCombat));

            Assert.Equal(HotkeyProfile.SchemeCombat, profile.ActiveScheme);
            Assert.Equal("Q", profile.GetAction("a").CurrentKey);
            Assert.Equal("None", profile.GetAction("a").CurrentModifiers);
            Assert.Equal("W", profile.GetAction("b").CurrentKey);
            Assert.Equal("Shift", profile.GetAction("b").CurrentModifiers);
            Assert.Equal("E", profile.GetAction("c").CurrentKey);
            Assert.Equal("Ctrl|Alt", profile.GetAction("c").CurrentModifiers);
        }

        [Fact]
        public void SwitchScheme_LeavesUnlistedActionsUntouched()
        {
            // 方案只列出 a,b 应当保留原绑定不动。
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.Register(new HotkeyAction("b", "", "F2", "Shift", null));

            profile.DefineScheme("partial", Bindings(("a", "Q", "None")));
            Assert.True(profile.SwitchScheme("partial"));

            Assert.Equal("Q", profile.GetAction("a").CurrentKey);
            Assert.Equal("F2", profile.GetAction("b").CurrentKey);
            Assert.Equal("Shift", profile.GetAction("b").CurrentModifiers);
        }

        [Fact]
        public void SwitchScheme_UnknownActionInScheme_IsSilentlyIgnored()
        {
            // 方案里写了一个尚未 Register 的 actionId,应被静默忽略,不影响其他绑定。
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));

            profile.DefineScheme("ghost", Bindings(
                ("a", "Q", "None"),
                ("ghost.action", "Z", "None")));
            Assert.True(profile.SwitchScheme("ghost"));

            Assert.Equal("Q", profile.GetAction("a").CurrentKey);
            Assert.Null(profile.GetAction("ghost.action"));
        }

        // ---- 失败路径 -----------------------------------------------------

        [Fact]
        public void SwitchScheme_NullOrEmpty_ReturnsFalse_DoesNotChangeActive()
        {
            var profile = NewForeground();
            Assert.False(profile.SwitchScheme(null));
            Assert.False(profile.SwitchScheme(""));
            Assert.Equal(HotkeyProfile.SchemeDefault, profile.ActiveScheme);
        }

        [Fact]
        public void SwitchScheme_UnknownScheme_ReturnsFalse_DoesNotChangeActive()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));

            Assert.False(profile.SwitchScheme("nope"));
            Assert.Equal(HotkeyProfile.SchemeDefault, profile.ActiveScheme);
            Assert.Equal("F1", profile.GetAction("a").CurrentKey);
        }

        // ---- Handler 引用稳定 --------------------------------------------

        [Fact]
        public void SwitchScheme_PreservesHandler_AndDispatchHitsNewKey()
        {
            var profile = NewForeground();
            int hits = 0;
            Action handler = () => hits++;
            var act = new HotkeyAction("a", "", "F1", "None", handler);
            profile.Register(act);

            profile.DefineScheme("combat", Bindings(("a", "Q", "Ctrl")));
            Assert.True(profile.SwitchScheme("combat"));

            // Handler 引用未被替换
            Assert.Same(handler, profile.GetAction("a").Handler);

            // 旧 F1+None 不再命中,新 Q+Ctrl 命中
            Assert.False(profile.TryDispatch("F1", "None"));
            Assert.True(profile.TryDispatch("Q", "Ctrl"));
            Assert.Equal(1, hits);
        }

        // ---- 修饰键归一化 -------------------------------------------------

        [Fact]
        public void DefineScheme_NormalizesModifierOrder()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));

            profile.DefineScheme("combat", Bindings(("a", "Q", "Alt|Shift|Ctrl")));
            Assert.True(profile.SwitchScheme("combat"));

            // 归一化后顺序:Ctrl < Shift < Alt
            Assert.Equal("Ctrl|Shift|Alt", profile.GetAction("a").CurrentModifiers);
        }

        [Fact]
        public void DefineScheme_NullModifiers_TreatedAsNone()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "Shift", null));

            profile.DefineScheme("clean", Bindings(("a", "Q", null)));
            Assert.True(profile.SwitchScheme("clean"));

            Assert.Equal("None", profile.GetAction("a").CurrentModifiers);
        }

        // ---- 与 ConfigStore 的集成(R22.7 持久化)-------------------------

        [Fact]
        public void SwitchScheme_WithStore_MarksDirty_AndUpdatesActiveSchemeInConfig()
        {
            var path = Path.Combine(_tempDir, "JinguCheat.Cheats.json");
            // 注入手动时钟,确保 MarkDirty 后 IsDirty=true 即可断言。
            long now = 0;
            var store = new ConfigStore(path, log: null, nowProvider: () => now, debounceMs: 500);
            store.Load();
            // 切换到 default profile 由 ConfigStore 默认就绪,无需额外构造。

            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.DefineScheme(HotkeyProfile.SchemeCombat, Bindings(("a", "Q", "None")));

            Assert.True(profile.SwitchScheme(HotkeyProfile.SchemeCombat, store));

            // 1) MarkDirty 已触发
            Assert.True(store.IsDirty);
            // 2) 配置树中的 ActiveScheme 已被更新
            var cfg = store.Current;
            var activeProfile = cfg.Profiles[cfg.ActiveProfile];
            Assert.Equal(HotkeyProfile.SchemeCombat, activeProfile.Hotkeys.ActiveScheme);
            // 3) HotkeyProfile 自身的状态也同步
            Assert.Equal(HotkeyProfile.SchemeCombat, profile.ActiveScheme);
        }

        [Fact]
        public void SwitchScheme_WithoutStore_StillUpdatesInMemoryActiveScheme()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.DefineScheme(HotkeyProfile.SchemeField, Bindings(("a", "T", "None")));

            // 不传 store:仍应切换内存映射,只是不触发持久化
            Assert.True(profile.SwitchScheme(HotkeyProfile.SchemeField));
            Assert.Equal(HotkeyProfile.SchemeField, profile.ActiveScheme);
            Assert.Equal("T", profile.GetAction("a").CurrentKey);
        }

        // ---- R22.4 性能预算 ----------------------------------------------

        [Fact]
        public void SwitchScheme_AppliesAllBindingsWithin100Ms()
        {
            // 100 个动作的方案切换应远低于 100ms 预算(单台机器实测 < 1ms)。
            // 测试只断言 "在 100ms 内完成",防止后续重构引入 O(N²) 等回归。
            var profile = NewForeground();
            var bindings = new Dictionary<string, (string Key, string Modifiers)>(StringComparer.Ordinal);
            for (int i = 0; i < 100; i++)
            {
                profile.Register(new HotkeyAction("act." + i, "", "F1", "None", null));
                bindings["act." + i] = ("Q", "Ctrl");
            }
            profile.DefineScheme("big", bindings);

            var sw = Stopwatch.StartNew();
            Assert.True(profile.SwitchScheme("big"));
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 100,
                "SwitchScheme 耗时 " + sw.ElapsedMilliseconds + "ms,超过 R22.4 的 100ms 预算");

            // 抽样验证应用到位
            Assert.Equal("Q", profile.GetAction("act.0").CurrentKey);
            Assert.Equal("Ctrl", profile.GetAction("act.99").CurrentModifiers);
        }

        // ---- DefinedSchemes 列表 -----------------------------------------

        [Fact]
        public void DefinedSchemes_ReturnsAllRegisteredNames_Sorted()
        {
            var profile = NewForeground();
            profile.DefineScheme(HotkeyProfile.SchemeCombat, Bindings());
            profile.DefineScheme(HotkeyProfile.SchemeDefault, Bindings());
            profile.DefineScheme(HotkeyProfile.SchemeField, Bindings());

            var names = profile.DefinedSchemes;

            Assert.Equal(3, names.Count);
            // OrdinalIgnoreCase 字典序:combat < default < field
            Assert.Equal(HotkeyProfile.SchemeCombat, names[0]);
            Assert.Equal(HotkeyProfile.SchemeDefault, names[1]);
            Assert.Equal(HotkeyProfile.SchemeField, names[2]);
        }
    }
}
