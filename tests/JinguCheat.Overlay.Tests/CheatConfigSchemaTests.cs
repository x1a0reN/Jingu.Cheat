using System.Collections.Generic;
using System.Linq;
using JinguCheat.Overlay.Cheat.Config;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// <see cref="CheatConfig"/> schema 的单元测试，覆盖默认状态、约束校验与深拷贝。
    /// </summary>
    public class CheatConfigSchemaTests
    {
        [Fact]
        public void Default_Constructor_Produces_Valid_Schema()
        {
            var cfg = new CheatConfig();

            Assert.Equal(CheatConfig.CurrentSchemaVersion, cfg.SchemaVersion);
            Assert.Equal(CheatConfig.DefaultProfileName, cfg.ActiveProfile);
            Assert.True(cfg.Profiles.ContainsKey(CheatConfig.DefaultProfileName));
            Assert.NotNull(cfg.Profiles[CheatConfig.DefaultProfileName].Modules);
            Assert.NotNull(cfg.Profiles[CheatConfig.DefaultProfileName].Hotkeys);

            var result = cfg.Validate();
            Assert.True(result.IsValid, "默认 schema 必须通过校验：" + string.Join("; ", result.Errors));
        }

        [Fact]
        public void Validate_Fails_When_Default_Profile_Missing()
        {
            var cfg = new CheatConfig
            {
                ActiveProfile = "p1",
                Profiles = new Dictionary<string, ProfileConfig>
                {
                    { "p1", new ProfileConfig() }
                }
            };

            var result = cfg.Validate();
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.Contains("default"));
        }

        [Fact]
        public void Validate_Fails_When_ActiveProfile_Not_In_Profiles()
        {
            var cfg = new CheatConfig
            {
                ActiveProfile = "ghost"
            };

            var result = cfg.Validate();
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.Contains("activeProfile"));
        }

        [Fact]
        public void Validate_Fails_When_MapBookmarks_Exceed_Limit()
        {
            var cfg = new CheatConfig();
            for (int i = 0; i <= CheatConfig.MaxMapBookmarks; i++)
            {
                cfg.Profiles[CheatConfig.DefaultProfileName].MapBookmarks.Add(
                    new MapBookmark { Name = "m" + i, Scene = "S", X = 0, Y = 0 });
            }

            var result = cfg.Validate();
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.Contains("mapBookmarks"));
        }

        [Fact]
        public void Validate_Fails_When_ReflectionShortcuts_Exceed_Limit()
        {
            var cfg = new CheatConfig();
            for (int i = 0; i <= CheatConfig.MaxReflectionShortcuts; i++)
            {
                cfg.Profiles[CheatConfig.DefaultProfileName].ReflectionShortcuts.Add(
                    new ReflectionShortcut { Name = "r" + i, Path = "x" });
            }

            var result = cfg.Validate();
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.Contains("reflectionShortcuts"));
        }

        [Fact]
        public void Validate_Fails_When_WatchList_Exceed_Limit()
        {
            var cfg = new CheatConfig();
            for (int i = 0; i <= CheatConfig.MaxWatchList; i++)
            {
                cfg.Profiles[CheatConfig.DefaultProfileName].WatchList.Add("path" + i);
            }

            var result = cfg.Validate();
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.Contains("watchList"));
        }

        [Fact]
        public void Validate_Fails_When_CurrencyIds_Exceed_Limit()
        {
            var cfg = new CheatConfig();
            for (int i = 0; i <= CheatConfig.MaxCurrencyIds; i++)
            {
                cfg.Profiles[CheatConfig.DefaultProfileName].CurrencyIds.Add(40000 + i);
            }

            var result = cfg.Validate();
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.Contains("currencyIds"));
        }

        [Fact]
        public void Validate_Fails_When_QuickBar_Slot_Out_Of_Range()
        {
            var cfg = new CheatConfig();
            cfg.Profiles[CheatConfig.DefaultProfileName].Hotkeys.QuickBar.Add(
                new QuickBarSlotConfig { Slot = 0, ActionId = "x" });
            cfg.Profiles[CheatConfig.DefaultProfileName].Hotkeys.QuickBar.Add(
                new QuickBarSlotConfig { Slot = 13, ActionId = "y" });

            var result = cfg.Validate();
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.Contains("越界"));
        }

        [Fact]
        public void Validate_Fails_When_QuickBar_Slot_Duplicated()
        {
            var cfg = new CheatConfig();
            cfg.Profiles[CheatConfig.DefaultProfileName].Hotkeys.QuickBar.Add(
                new QuickBarSlotConfig { Slot = 3, ActionId = "x" });
            cfg.Profiles[CheatConfig.DefaultProfileName].Hotkeys.QuickBar.Add(
                new QuickBarSlotConfig { Slot = 3, ActionId = "y" });

            var result = cfg.Validate();
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.Contains("重复"));
        }

        [Fact]
        public void Validate_Passes_At_Maximum_Limits()
        {
            var cfg = new CheatConfig();
            var p = cfg.Profiles[CheatConfig.DefaultProfileName];
            for (int i = 0; i < CheatConfig.MaxMapBookmarks; i++)
                p.MapBookmarks.Add(new MapBookmark { Name = "m" + i, Scene = "S" });
            for (int i = 0; i < CheatConfig.MaxReflectionShortcuts; i++)
                p.ReflectionShortcuts.Add(new ReflectionShortcut { Name = "r" + i, Path = "x" });
            for (int i = 0; i < CheatConfig.MaxWatchList; i++)
                p.WatchList.Add("w" + i);
            for (int i = 0; i < CheatConfig.MaxCurrencyIds; i++)
                p.CurrencyIds.Add(40000 + i);
            for (int s = CheatConfig.QuickBarMinSlot; s <= CheatConfig.QuickBarMaxSlot; s++)
                p.Hotkeys.QuickBar.Add(new QuickBarSlotConfig { Slot = s, ActionId = "a" + s });

            var result = cfg.Validate();
            Assert.True(result.IsValid, string.Join("; ", result.Errors));
        }

        [Fact]
        public void Clone_Produces_Independent_Deep_Copy()
        {
            var cfg = new CheatConfig
            {
                ActiveProfile = "default",
                KnownAssemblyHashes = new List<string> { "hash1" }
            };
            var p = cfg.Profiles[CheatConfig.DefaultProfileName];
            p.Modules.Player.LockHp = true;
            p.Modules.Player.HpTargetPercent = 0.5f;
            p.Modules.Inventory.PreservedTypes.Add(7);
            p.Modules.Time.FreezeTime = true;
            p.Modules.Combat.PlayerInvincible = true;
            p.MapBookmarks.Add(new MapBookmark { Name = "city", Scene = "HangZhou", X = 1, Y = 2 });
            p.ReflectionShortcuts.Add(new ReflectionShortcut { Name = "hp", Path = "SaveManager.Instance.m_saveData.m_hp" });
            p.WatchList.Add("path1");
            p.CurrencyIds.Add(40001);
            p.Hotkeys.Actions.Add(new HotkeyActionConfig { Id = "a", Key = "F1" });
            p.Hotkeys.QuickBar.Add(new QuickBarSlotConfig { Slot = 1, ActionId = "a" });

            var copy = cfg.Clone();

            // 修改原对象，副本应不受影响
            cfg.ActiveProfile = "modified";
            cfg.KnownAssemblyHashes.Add("hash2");
            p.Modules.Player.LockHp = false;
            p.Modules.Player.HpTargetPercent = 0.1f;
            p.Modules.Inventory.PreservedTypes.Clear();
            p.Modules.Time.FreezeTime = false;
            p.Modules.Combat.PlayerInvincible = false;
            p.MapBookmarks[0].Name = "changed";
            p.ReflectionShortcuts[0].Name = "changed";
            p.WatchList[0] = "changed";
            p.CurrencyIds[0] = 99999;
            p.Hotkeys.Actions[0].Key = "F2";
            p.Hotkeys.QuickBar[0].ActionId = "changed";

            var cp = copy.Profiles[CheatConfig.DefaultProfileName];
            Assert.Equal("default", copy.ActiveProfile);
            Assert.Single(copy.KnownAssemblyHashes);
            Assert.True(cp.Modules.Player.LockHp);
            Assert.Equal(0.5f, cp.Modules.Player.HpTargetPercent);
            Assert.Equal(new List<int> { 7 }, cp.Modules.Inventory.PreservedTypes.ToList());
            Assert.True(cp.Modules.Time.FreezeTime);
            Assert.True(cp.Modules.Combat.PlayerInvincible);
            Assert.Equal("city", cp.MapBookmarks[0].Name);
            Assert.Equal("hp", cp.ReflectionShortcuts[0].Name);
            Assert.Equal("path1", cp.WatchList[0]);
            Assert.Equal(40001, cp.CurrencyIds[0]);
            Assert.Equal("F1", cp.Hotkeys.Actions[0].Key);
            Assert.Equal("a", cp.Hotkeys.QuickBar[0].ActionId);
        }

        [Fact]
        public void CurrentSchemaVersion_Is_One()
        {
            Assert.Equal(1, CheatConfig.CurrentSchemaVersion);
        }
    }
}
