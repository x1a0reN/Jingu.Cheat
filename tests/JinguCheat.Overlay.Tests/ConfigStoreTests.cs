using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// <see cref="ConfigStore"/> 持久化与 debounce 行为的单元测试。
    /// 覆盖：默认配置、Load 失败回退、UTF-8 BOM 剥离、写文件无 BOM、debounce 时序、
    /// Import / Export / ResetAll、Dispose 兜底 flush。
    /// </summary>
    public class ConfigStoreTests : IDisposable
    {
        private readonly string _tempDir;

        public ConfigStoreTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "JinguCheat.ConfigStoreTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
            }
            catch { /* 容忍清理失败 */ }
        }

        private string Path1(string name = "JinguCheat.Cheats.json") => Path.Combine(_tempDir, name);

        // ---- Load -----------------------------------------------------------

        [Fact]
        public void Load_When_File_Missing_Returns_Default_Config()
        {
            var store = new ConfigStore(Path1());
            store.Load();

            var cfg = store.Current;
            Assert.NotNull(cfg);
            Assert.Equal(CheatConfig.CurrentSchemaVersion, cfg.SchemaVersion);
            Assert.Equal(CheatConfig.DefaultProfileName, cfg.ActiveProfile);
            Assert.True(cfg.Profiles.ContainsKey(CheatConfig.DefaultProfileName));
            Assert.False(store.IsDirty);
        }

        [Fact]
        public void Load_When_File_Malformed_Falls_Back_To_Default_Without_Throw()
        {
            File.WriteAllText(Path1(), "{ this is not valid json ", Encoding.UTF8);

            var store = new ConfigStore(Path1());
            store.Load(); // 不抛异常

            var cfg = store.Current;
            Assert.NotNull(cfg);
            Assert.Equal(CheatConfig.DefaultProfileName, cfg.ActiveProfile);
            Assert.True(cfg.Profiles.ContainsKey(CheatConfig.DefaultProfileName));
        }

        [Fact]
        public void Load_Strips_Utf8_Bom_From_Existing_File()
        {
            // 手工拼一份带 BOM 的 JSON 写出来
            var cfg = BuildSampleConfig();
            string json = MiniJson.Serialize(InvokeToObjectTree(cfg));
            byte[] bodyBytes = Encoding.UTF8.GetBytes(json);
            byte[] withBom = new byte[bodyBytes.Length + 3];
            withBom[0] = 0xEF; withBom[1] = 0xBB; withBom[2] = 0xBF;
            Buffer.BlockCopy(bodyBytes, 0, withBom, 3, bodyBytes.Length);
            File.WriteAllBytes(Path1(), withBom);

            var store = new ConfigStore(Path1());
            store.Load();

            // 校验关键字段还原回来
            var loaded = store.Current;
            Assert.Equal(cfg.ActiveProfile, loaded.ActiveProfile);
            Assert.Equal(cfg.Profiles[CheatConfig.DefaultProfileName].Modules.Player.LockHp,
                         loaded.Profiles[CheatConfig.DefaultProfileName].Modules.Player.LockHp);
        }

        // ---- Flush / round-trip --------------------------------------------

        [Fact]
        public void Flush_Writes_File_Without_Utf8_Bom()
        {
            var store = new ConfigStore(Path1());
            store.Load();

            bool ok = store.Flush();
            Assert.True(ok);
            Assert.True(File.Exists(Path1()));

            byte[] bytes = File.ReadAllBytes(Path1());
            Assert.True(bytes.Length >= 3, "file must have content");
            // 不允许出现 UTF-8 BOM
            Assert.False(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                "ConfigStore.Flush 写出的文件不应包含 UTF-8 BOM");
            // 第一个字符必须是 '{'
            Assert.Equal((byte)'{', bytes[0]);
        }

        [Fact]
        public void Flush_Then_Load_Roundtrips_Config()
        {
            var path = Path1();
            var sample = BuildSampleConfig();

            // 直接把 Current 替换为样本（通过 ResetAll + Import 模拟）
            string sampleJson = MiniJson.Serialize(InvokeToObjectTree(sample));
            string externalPath = Path1("external.json");
            File.WriteAllBytes(externalPath, Encoding.UTF8.GetBytes(sampleJson));

            var s1 = new ConfigStore(path);
            Assert.True(s1.Import(externalPath));
            Assert.True(s1.Flush());

            var s2 = new ConfigStore(path);
            s2.Load();

            AssertConfigsEqual(sample, s2.Current);
        }

        // ---- MarkDirty + Tick (debounce) -----------------------------------

        [Fact]
        public void MarkDirty_Then_Tick_Before_Debounce_Does_Not_Flush()
        {
            long now = 1000;
            var store = new ConfigStore(Path1(), nowProvider: () => now, debounceMs: 500);
            store.Load();

            store.MarkDirty();
            Assert.True(store.IsDirty);

            // 时钟前进 499ms，未到 debounce 阈值
            now += 499;
            store.Tick(now);

            Assert.True(store.IsDirty);
            Assert.False(File.Exists(Path1()));
        }

        [Fact]
        public void MarkDirty_Then_Tick_After_Debounce_Triggers_Flush()
        {
            long now = 1000;
            var store = new ConfigStore(Path1(), nowProvider: () => now, debounceMs: 500);
            store.Load();

            store.MarkDirty();
            now += 500;
            store.Tick(now);

            Assert.False(store.IsDirty);
            Assert.True(File.Exists(Path1()));
        }

        [Fact]
        public void MarkDirty_Twice_Resets_Debounce_Timer()
        {
            long now = 1000;
            var store = new ConfigStore(Path1(), nowProvider: () => now, debounceMs: 500);
            store.Load();

            // 第一次脏
            store.MarkDirty();
            now += 400;
            // 第二次脏：重新计时
            store.MarkDirty();

            now += 400; // 距第二次脏只有 400ms
            store.Tick(now);
            Assert.True(store.IsDirty);
            Assert.False(File.Exists(Path1()));

            now += 100; // 累计 500ms
            store.Tick(now);
            Assert.False(store.IsDirty);
            Assert.True(File.Exists(Path1()));
        }

        [Fact]
        public void Tick_Without_MarkDirty_Does_Not_Flush()
        {
            long now = 1000;
            var store = new ConfigStore(Path1(), nowProvider: () => now);
            store.Load();

            now += 10000;
            store.Tick(now);

            Assert.False(File.Exists(Path1()));
        }

        // ---- Import / Export -----------------------------------------------

        [Fact]
        public void Import_Loads_From_Arbitrary_Path_And_Marks_Dirty()
        {
            var sample = BuildSampleConfig();
            string sampleJson = MiniJson.Serialize(InvokeToObjectTree(sample));
            string externalPath = Path1("backup.json");
            File.WriteAllBytes(externalPath, Encoding.UTF8.GetBytes(sampleJson));

            long now = 5000;
            var store = new ConfigStore(Path1(), nowProvider: () => now, debounceMs: 500);
            store.Load();

            Assert.True(store.Import(externalPath));
            AssertConfigsEqual(sample, store.Current);
            Assert.True(store.IsDirty); // 导入后 500ms 内会 flush 到主文件
        }

        [Fact]
        public void Import_When_File_Missing_Returns_False()
        {
            var store = new ConfigStore(Path1());
            store.Load();

            Assert.False(store.Import(Path1("ghost.json")));
        }

        [Fact]
        public void Import_When_Schema_Invalid_Returns_False_And_Keeps_Current()
        {
            // 构造一个能解析但 schema 校验失败的 JSON：mapBookmarks 数量超过上限。
            // 注意 FromObjectTree 会兜底修复 Profiles / ActiveProfile，所以必须用集合超限
            // 这种 ReadProfile 不会修复的字段触发 Validate 失败。
            var sample = new CheatConfig();
            var p = sample.Profiles[CheatConfig.DefaultProfileName];
            for (int i = 0; i <= CheatConfig.MaxMapBookmarks; i++)
            {
                p.MapBookmarks.Add(new MapBookmark { Name = "m" + i, Scene = "S" });
            }
            string badJson = MiniJson.Serialize(InvokeToObjectTree(sample));
            string externalPath = Path1("bad.json");
            File.WriteAllBytes(externalPath, Encoding.UTF8.GetBytes(badJson));

            var store = new ConfigStore(Path1());
            store.Load();
            var beforeBookmarks = store.Current.Profiles[CheatConfig.DefaultProfileName].MapBookmarks.Count;

            Assert.False(store.Import(externalPath));
            Assert.Equal(beforeBookmarks,
                store.Current.Profiles[CheatConfig.DefaultProfileName].MapBookmarks.Count);
        }

        [Fact]
        public void Export_Writes_Json_Without_Bom_To_Arbitrary_Path()
        {
            var store = new ConfigStore(Path1());
            store.Load();

            string outPath = Path1("export.json");
            Assert.True(store.Export(outPath));
            Assert.True(File.Exists(outPath));

            byte[] bytes = File.ReadAllBytes(outPath);
            Assert.False(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                "Export 写出的文件不应包含 UTF-8 BOM");
            Assert.Equal((byte)'{', bytes[0]);
        }

        [Fact]
        public void Import_Then_Export_Roundtrips_Bytes_Logically()
        {
            var sample = BuildSampleConfig();
            string sampleJson = MiniJson.Serialize(InvokeToObjectTree(sample));
            string srcPath = Path1("src.json");
            File.WriteAllBytes(srcPath, Encoding.UTF8.GetBytes(sampleJson));

            var store = new ConfigStore(Path1());
            Assert.True(store.Import(srcPath));

            string dstPath = Path1("dst.json");
            Assert.True(store.Export(dstPath));

            // 重新 Load 一遍校验等价（直接字节比较不够稳，因为字典顺序可能不同）
            var s2 = new ConfigStore(dstPath);
            s2.Load();

            AssertConfigsEqual(sample, s2.Current);
        }

        // ---- ResetAll -------------------------------------------------------

        [Fact]
        public void ResetAll_Restores_Default_And_Marks_Dirty()
        {
            long now = 1000;
            var store = new ConfigStore(Path1(), nowProvider: () => now, debounceMs: 500);
            // 先塞一个非默认配置
            var sample = BuildSampleConfig();
            string sampleJson = MiniJson.Serialize(InvokeToObjectTree(sample));
            string srcPath = Path1("src.json");
            File.WriteAllBytes(srcPath, Encoding.UTF8.GetBytes(sampleJson));
            Assert.True(store.Import(srcPath));

            store.ResetAll();
            var cfg = store.Current;
            Assert.Equal(CheatConfig.DefaultProfileName, cfg.ActiveProfile);
            Assert.False(cfg.Profiles[CheatConfig.DefaultProfileName].Modules.Player.LockHp);
            Assert.True(store.IsDirty);
        }

        // ---- Dispose --------------------------------------------------------

        [Fact]
        public void Dispose_Flushes_Pending_Changes()
        {
            long now = 1000;
            var store = new ConfigStore(Path1(), nowProvider: () => now, debounceMs: 500);
            store.Load();
            store.MarkDirty();

            Assert.False(File.Exists(Path1()));
            store.Dispose();
            Assert.True(File.Exists(Path1()));
        }

        [Fact]
        public void Dispose_Without_Dirty_Does_Not_Write()
        {
            var store = new ConfigStore(Path1());
            store.Load();
            store.Dispose();
            Assert.False(File.Exists(Path1()));
        }

        // ---- helpers --------------------------------------------------------

        private static CheatConfig BuildSampleConfig()
        {
            var cfg = new CheatConfig
            {
                ActiveProfile = "default",
                KnownAssemblyHashes = new List<string> { "hash-a", "hash-b" }
            };
            var p = cfg.Profiles[CheatConfig.DefaultProfileName];
            p.Modules.Player.LockHp = true;
            p.Modules.Player.HpTargetPercent = 0.75f;
            p.Modules.Player.TiLiTarget = 555;
            p.Modules.Player.RemoveUpperBound = true;
            p.Modules.Player.EffectOverrides["Crt"] = 0.5f;
            p.Modules.Player.EffectOverrides["Atk"] = null;
            p.Modules.Inventory.InfiniteUse = true;
            p.Modules.Inventory.GiveAllLimit = 99;
            p.Modules.Inventory.PreservedTypes.Add(7);
            p.Modules.Inventory.PreservedTypes.Add(11);
            p.Modules.Inventory.SortByQuality = true;
            p.Modules.Time.FreezeTime = true;
            p.Modules.Time.SkipBehaviorCost = true;
            p.Modules.Combat.PlayerInvincible = true;
            p.Modules.Combat.NoCooldown = true;
            p.Modules.Other["team"] = "{\"customJson\":1}";
            p.Hotkeys.ActiveScheme = "combat";
            p.Hotkeys.Actions.Add(new HotkeyActionConfig { Id = "player.toggleLockHp", Key = "F1", Modifiers = "None" });
            p.Hotkeys.Actions.Add(new HotkeyActionConfig { Id = "global.emergencyDisable", Key = "Home", Modifiers = "Shift" });
            p.Hotkeys.QuickBar.Add(new QuickBarSlotConfig { Slot = 1, ActionId = "player.toggleLockHp" });
            p.Hotkeys.QuickBar.Add(new QuickBarSlotConfig { Slot = 12, ActionId = "combat.healAll" });
            p.MapBookmarks.Add(new MapBookmark { Name = "杭州", Scene = "HangZhou", X = 12.5f, Y = 8.0f, Description = "测试" });
            p.ReflectionShortcuts.Add(new ReflectionShortcut { Name = "我的血量", Path = "SaveManager.Instance.m_saveData.m_hp" });
            p.WatchList.Add("SaveManager.Instance.m_saveData.m_turn");
            p.WatchList.Add("Fight.GamePlay.Instance.m_actionRole.m_curHp");
            p.CurrencyIds.Add(40001);
            p.CurrencyIds.Add(40002);

            return cfg;
        }

        // ConfigSerializer 是 internal，本测试程序集通过 InternalsVisibleTo 已拥有访问权。
        // 这里通过反射桥到内部，避免在测试层引入 IPC.MiniJson 的耦合更深。
        private static object InvokeToObjectTree(CheatConfig cfg)
        {
            var t = typeof(CheatConfig).Assembly.GetType("JinguCheat.Overlay.Cheat.Config.ConfigSerializer", true);
            var m = t.GetMethod("ToObjectTree", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            return m.Invoke(null, new object[] { cfg });
        }

        private static void AssertConfigsEqual(CheatConfig expected, CheatConfig actual)
        {
            Assert.Equal(expected.SchemaVersion, actual.SchemaVersion);
            Assert.Equal(expected.ActiveProfile, actual.ActiveProfile);
            Assert.Equal(expected.KnownAssemblyHashes ?? new List<string>(),
                         actual.KnownAssemblyHashes ?? new List<string>());

            Assert.Equal(expected.Profiles.Count, actual.Profiles.Count);
            foreach (var key in expected.Profiles.Keys)
            {
                Assert.True(actual.Profiles.ContainsKey(key), "missing profile key: " + key);
                AssertProfilesEqual(expected.Profiles[key], actual.Profiles[key]);
            }
        }

        private static void AssertProfilesEqual(ProfileConfig expected, ProfileConfig actual)
        {
            // Modules.Player
            var ep = expected.Modules.Player; var ap = actual.Modules.Player;
            Assert.Equal(ep.LockHp, ap.LockHp);
            Assert.Equal(ep.LockMp, ap.LockMp);
            Assert.Equal(ep.LockJingLi, ap.LockJingLi);
            Assert.Equal(ep.LockTiLi, ap.LockTiLi);
            Assert.Equal(ep.HpTargetPercent, ap.HpTargetPercent, 5);
            Assert.Equal(ep.MpTargetPercent, ap.MpTargetPercent, 5);
            Assert.Equal(ep.JingLiTargetPercent, ap.JingLiTargetPercent, 5);
            Assert.Equal(ep.TiLiTarget, ap.TiLiTarget);
            Assert.Equal(ep.RemoveUpperBound, ap.RemoveUpperBound);
            AssertEffectsEqual(ep.EffectOverrides, ap.EffectOverrides);

            // Modules.Inventory
            var ei = expected.Modules.Inventory; var ai = actual.Modules.Inventory;
            Assert.Equal(ei.InfiniteUse, ai.InfiniteUse);
            Assert.Equal(ei.GiveAllLimit, ai.GiveAllLimit);
            Assert.Equal(ei.PreservedTypes ?? new List<int>(), ai.PreservedTypes ?? new List<int>());
            Assert.Equal(ei.SortByQuality, ai.SortByQuality);
            Assert.Equal(ei.GroupByType, ai.GroupByType);
            Assert.Equal(ei.OnlyOwned, ai.OnlyOwned);
            Assert.Equal(ei.OnlyMissing, ai.OnlyMissing);

            // Modules.Time
            Assert.Equal(expected.Modules.Time.FreezeTime, actual.Modules.Time.FreezeTime);
            Assert.Equal(expected.Modules.Time.InfiniteTiLi, actual.Modules.Time.InfiniteTiLi);
            Assert.Equal(expected.Modules.Time.SkipBehaviorCost, actual.Modules.Time.SkipBehaviorCost);

            // Modules.Combat
            var ec = expected.Modules.Combat; var ac = actual.Modules.Combat;
            Assert.Equal(ec.PlayerInvincible, ac.PlayerInvincible);
            Assert.Equal(ec.EnemyOneShot, ac.EnemyOneShot);
            Assert.Equal(ec.InfiniteMp, ac.InfiniteMp);
            Assert.Equal(ec.NoCooldown, ac.NoCooldown);
            Assert.Equal(ec.InfiniteMove, ac.InfiniteMove);
            Assert.Equal(ec.GuaranteedCrit, ac.GuaranteedCrit);
            Assert.Equal(ec.GuaranteedEva, ac.GuaranteedEva);
            Assert.Equal(ec.NoActionCost, ac.NoActionCost);
            Assert.Equal(ec.ShowCombatLog, ac.ShowCombatLog);

            // Modules.Other
            Assert.Equal(expected.Modules.Other ?? new Dictionary<string, string>(),
                         actual.Modules.Other ?? new Dictionary<string, string>());

            // Hotkeys
            Assert.Equal(expected.Hotkeys.ActiveScheme, actual.Hotkeys.ActiveScheme);
            AssertActionsEqual(expected.Hotkeys.Actions, actual.Hotkeys.Actions);
            AssertQuickBarEqual(expected.Hotkeys.QuickBar, actual.Hotkeys.QuickBar);

            // Bookmarks / Shortcuts / Watch / Currency
            AssertBookmarksEqual(expected.MapBookmarks, actual.MapBookmarks);
            AssertShortcutsEqual(expected.ReflectionShortcuts, actual.ReflectionShortcuts);
            Assert.Equal(expected.WatchList ?? new List<string>(), actual.WatchList ?? new List<string>());
            Assert.Equal(expected.CurrencyIds ?? new List<int>(), actual.CurrencyIds ?? new List<int>());
        }

        private static void AssertEffectsEqual(Dictionary<string, float?> e, Dictionary<string, float?> a)
        {
            e = e ?? new Dictionary<string, float?>();
            a = a ?? new Dictionary<string, float?>();
            Assert.Equal(e.Count, a.Count);
            foreach (var kv in e)
            {
                Assert.True(a.ContainsKey(kv.Key), "missing effect key: " + kv.Key);
                if (kv.Value.HasValue)
                    Assert.Equal(kv.Value.Value, a[kv.Key].Value, 5);
                else
                    Assert.False(a[kv.Key].HasValue);
            }
        }

        private static void AssertActionsEqual(List<HotkeyActionConfig> e, List<HotkeyActionConfig> a)
        {
            e = e ?? new List<HotkeyActionConfig>();
            a = a ?? new List<HotkeyActionConfig>();
            Assert.Equal(e.Count, a.Count);
            for (int i = 0; i < e.Count; i++)
            {
                Assert.Equal(e[i].Id, a[i].Id);
                Assert.Equal(e[i].Key, a[i].Key);
                Assert.Equal(e[i].Modifiers, a[i].Modifiers);
            }
        }

        private static void AssertQuickBarEqual(List<QuickBarSlotConfig> e, List<QuickBarSlotConfig> a)
        {
            e = e ?? new List<QuickBarSlotConfig>();
            a = a ?? new List<QuickBarSlotConfig>();
            Assert.Equal(e.Count, a.Count);
            for (int i = 0; i < e.Count; i++)
            {
                Assert.Equal(e[i].Slot, a[i].Slot);
                Assert.Equal(e[i].ActionId, a[i].ActionId);
            }
        }

        private static void AssertBookmarksEqual(List<MapBookmark> e, List<MapBookmark> a)
        {
            e = e ?? new List<MapBookmark>();
            a = a ?? new List<MapBookmark>();
            Assert.Equal(e.Count, a.Count);
            for (int i = 0; i < e.Count; i++)
            {
                Assert.Equal(e[i].Name, a[i].Name);
                Assert.Equal(e[i].Scene, a[i].Scene);
                Assert.Equal(e[i].X, a[i].X, 5);
                Assert.Equal(e[i].Y, a[i].Y, 5);
                Assert.Equal(e[i].Description, a[i].Description);
            }
        }

        private static void AssertShortcutsEqual(List<ReflectionShortcut> e, List<ReflectionShortcut> a)
        {
            e = e ?? new List<ReflectionShortcut>();
            a = a ?? new List<ReflectionShortcut>();
            Assert.Equal(e.Count, a.Count);
            for (int i = 0; i < e.Count; i++)
            {
                Assert.Equal(e[i].Name, a[i].Name);
                Assert.Equal(e[i].Path, a[i].Path);
            }
        }
    }
}
