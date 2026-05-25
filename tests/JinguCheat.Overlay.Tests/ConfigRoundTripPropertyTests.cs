using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 配置 round-trip 属性测试。对应任务 5.5 / Property 6。
    ///
    /// 设计契约（design.md §12 + Requirements 23.1, 23.4, 23.5）：
    /// 对任意"满足 <see cref="CheatConfig.Validate"/> 的合法 <see cref="CheatConfig"/> c1"，
    /// 经过 Save → Load 一个完整往返后得到的 c2 SHALL 与 c1 字段级深相等。
    ///
    /// 两条子性质：
    /// <list type="bullet">
    /// <item><description>
    /// 6.A 对象树往返：<c>ToObjectTree → MiniJson.Serialize → UTF-8 bytes →
    /// MiniJson.Deserialize → FromObjectTree</c>，覆盖 schema 映射器 + JSON 序列化器。
    /// </description></item>
    /// <item><description>
    /// 6.B Store 级往返：<see cref="ConfigStore.Import"/> + <see cref="ConfigStore.Flush"/> 写入
    /// 临时文件后由全新 store 实例 <see cref="ConfigStore.Load"/> 读回，覆盖 UTF-8 无 BOM
    /// 编码 + 原子 rename + Load 路径上的迁移与兜底。
    /// </description></item>
    /// </list>
    ///
    /// 由于 <see cref="ConfigSerializer"/> 与 <see cref="MiniJson"/> 都是 internal，
    /// 测试程序集通过 <c>InternalsVisibleTo("JinguCheat.Overlay.Tests")</c> 直接访问。
    /// </summary>
    public class ConfigRoundTripPropertyTests
    {
        // ----------------------------------------------------------------
        // **Validates: Requirements 23.1, 23.4, 23.5**
        // Property 6.A — 对象树 + MiniJson 完整往返保留所有字段
        //
        // 步骤：
        //   1) 断言生成的 c1 满足 Validate（生成器契约自检，避免假阳）。
        //   2) ToObjectTree → MiniJson.Serialize 得到 JSON 文本。
        //   3) Encoding.UTF8.GetBytes / GetString 模拟 ConfigStore 的字节往返。
        //   4) MiniJson.Deserialize → FromObjectTree 得到 c2。
        //   5) DeepEqual(c1, c2) 必须为 true。
        // ----------------------------------------------------------------
        [Property(MaxTest = 50, Arbitrary = new[] { typeof(CheatConfigArbitrary) })]
        public Property ConfigRoundTrip_PreservesAllFields(CheatConfig c1)
        {
            return new Func<bool>(() =>
            {
                if (c1 == null) return false;

                // 6.A.1 生成器自检：避免我们因为生成了非法 config 反而把 round-trip 测试搞假阳。
                var validation = c1.Validate();
                if (!validation.IsValid) return false;

                // 6.A.2 ToObjectTree → MiniJson 文本
                object tree1 = ConfigSerializer.ToObjectTree(c1);
                string json = MiniJson.Serialize(tree1);

                // 6.A.3 模拟 ConfigStore 的 UTF-8 字节往返
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                string decoded = Encoding.UTF8.GetString(bytes);

                // 6.A.4 MiniJson 反序列化 + FromObjectTree
                object tree2 = MiniJson.Deserialize(decoded);
                CheatConfig c2 = ConfigSerializer.FromObjectTree(tree2);

                // 6.A.5 字段级深比较
                return ConfigDeepEquality.DeepEqual(c1, c2);
            }).Invoke()
              .Label("Feature: cheat-features, Property 6.A: 配置经 ObjectTree+MiniJson 往返字段级深相等");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 23.1, 23.4, 23.5**
        // Property 6.B — ConfigStore 文件级 Save → Load 往返
        //
        // 用 Import 把 c1 灌进 store（不绕过 schema 校验路径），Flush 落盘后由
        // 全新 store 实例 Load 回来。验证文件级往返的字段保真。
        // ----------------------------------------------------------------
        [Property(MaxTest = 30, Arbitrary = new[] { typeof(CheatConfigArbitrary) })]
        public Property ConfigStore_FlushLoad_RoundTrip(CheatConfig c1)
        {
            return new Func<bool>(() =>
            {
                if (c1 == null) return false;
                if (!c1.Validate().IsValid) return false;

                string tempDir = Path.Combine(
                    Path.GetTempPath(),
                    "JinguCheat.RoundTrip_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try
                {
                    string mainPath = Path.Combine(tempDir, "JinguCheat.Cheats.json");
                    string seedPath = Path.Combine(tempDir, "seed.json");

                    // 把 c1 序列化到 seed 文件（UTF-8 无 BOM），让 Import 走完整解析路径。
                    string seedJson = MiniJson.Serialize(ConfigSerializer.ToObjectTree(c1));
                    File.WriteAllBytes(seedPath, Encoding.UTF8.GetBytes(seedJson));

                    var s1 = new ConfigStore(mainPath);
                    s1.Load();
                    if (!s1.Import(seedPath)) return false;
                    if (!s1.Flush()) return false;
                    if (!File.Exists(mainPath)) return false;

                    var s2 = new ConfigStore(mainPath);
                    s2.Load();
                    return ConfigDeepEquality.DeepEqual(c1, s2.Current);
                }
                finally
                {
                    try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
                    catch { /* 容忍清理失败 */ }
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 6.B: ConfigStore Flush→Load 文件级字段保真");
        }
    }

    #region 字段级深比较

    /// <summary>
    /// <see cref="CheatConfig"/> 字段级深比较。schema 没有重写 <c>Equals</c>，
    /// 这里把 design.md §12 的 schema 拓扑显式展开成一组比较函数，等价于"按字段
    /// 逐个 == "。任何 schema 字段新增都需要同步更新这里。
    /// </summary>
    internal static class ConfigDeepEquality
    {
        public static bool DeepEqual(CheatConfig a, CheatConfig b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;

            if (a.SchemaVersion != b.SchemaVersion) return false;
            if (!StrEq(a.ActiveProfile, b.ActiveProfile)) return false;
            if (!ListEqStr(a.KnownAssemblyHashes, b.KnownAssemblyHashes)) return false;
            if (!DictEq(a.Profiles, b.Profiles, ProfilesEq)) return false;
            return true;
        }

        private static bool ProfilesEq(ProfileConfig a, ProfileConfig b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;

            if (!ModulesEq(a.Modules, b.Modules)) return false;
            if (!HotkeysEq(a.Hotkeys, b.Hotkeys)) return false;
            if (!ListEq(a.MapBookmarks, b.MapBookmarks, BookmarkEq)) return false;
            if (!ListEq(a.ReflectionShortcuts, b.ReflectionShortcuts, ShortcutEq)) return false;
            if (!ListEqStr(a.WatchList, b.WatchList)) return false;
            if (!ListEqInt(a.CurrencyIds, b.CurrencyIds)) return false;
            return true;
        }

        private static bool ModulesEq(ModuleConfigs a, ModuleConfigs b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;

            if (!PlayerEq(a.Player, b.Player)) return false;
            if (!InventoryEq(a.Inventory, b.Inventory)) return false;
            if (!TimeEq(a.Time, b.Time)) return false;
            if (!CombatEq(a.Combat, b.Combat)) return false;
            if (!DictEqStr(a.Other, b.Other)) return false;
            return true;
        }

        private static bool PlayerEq(PlayerConfig a, PlayerConfig b)
        {
            if (a.LockHp != b.LockHp) return false;
            if (a.LockMp != b.LockMp) return false;
            if (a.LockJingLi != b.LockJingLi) return false;
            if (a.LockTiLi != b.LockTiLi) return false;
            if (a.HpTargetPercent != b.HpTargetPercent) return false;
            if (a.MpTargetPercent != b.MpTargetPercent) return false;
            if (a.JingLiTargetPercent != b.JingLiTargetPercent) return false;
            if (a.TiLiTarget != b.TiLiTarget) return false;
            if (a.RemoveUpperBound != b.RemoveUpperBound) return false;
            if (!DictEq(a.EffectOverrides, b.EffectOverrides, NullableFloatEq)) return false;
            return true;
        }

        private static bool NullableFloatEq(float? a, float? b)
        {
            if (a.HasValue != b.HasValue) return false;
            if (!a.HasValue) return true;
            return a.Value == b.Value;
        }

        private static bool InventoryEq(InventoryConfig a, InventoryConfig b)
        {
            if (a.InfiniteUse != b.InfiniteUse) return false;
            if (a.GiveAllLimit != b.GiveAllLimit) return false;
            if (!ListEqInt(a.PreservedTypes, b.PreservedTypes)) return false;
            if (a.SortByQuality != b.SortByQuality) return false;
            if (a.GroupByType != b.GroupByType) return false;
            if (a.OnlyOwned != b.OnlyOwned) return false;
            if (a.OnlyMissing != b.OnlyMissing) return false;
            return true;
        }

        private static bool TimeEq(TimeConfig a, TimeConfig b)
        {
            return a.FreezeTime == b.FreezeTime
                && a.InfiniteTiLi == b.InfiniteTiLi
                && a.SkipBehaviorCost == b.SkipBehaviorCost;
        }

        private static bool CombatEq(CombatConfig a, CombatConfig b)
        {
            return a.PlayerInvincible == b.PlayerInvincible
                && a.EnemyOneShot == b.EnemyOneShot
                && a.InfiniteMp == b.InfiniteMp
                && a.NoCooldown == b.NoCooldown
                && a.InfiniteMove == b.InfiniteMove
                && a.GuaranteedCrit == b.GuaranteedCrit
                && a.GuaranteedEva == b.GuaranteedEva
                && a.NoActionCost == b.NoActionCost
                && a.ShowCombatLog == b.ShowCombatLog;
        }

        private static bool HotkeysEq(HotkeyProfileConfig a, HotkeyProfileConfig b)
        {
            if (a == null || b == null) return a == b;
            if (!StrEq(a.ActiveScheme, b.ActiveScheme)) return false;
            if (!ListEq(a.Actions, b.Actions, ActionEq)) return false;
            if (!ListEq(a.QuickBar, b.QuickBar, QuickBarEq)) return false;
            return true;
        }

        private static bool ActionEq(HotkeyActionConfig a, HotkeyActionConfig b)
            => StrEq(a.Id, b.Id) && StrEq(a.Key, b.Key) && StrEq(a.Modifiers, b.Modifiers);

        private static bool QuickBarEq(QuickBarSlotConfig a, QuickBarSlotConfig b)
            => a.Slot == b.Slot && StrEq(a.ActionId, b.ActionId);

        private static bool BookmarkEq(MapBookmark a, MapBookmark b)
            => StrEq(a.Name, b.Name) && StrEq(a.Scene, b.Scene)
                && a.X == b.X && a.Y == b.Y && StrEq(a.Description, b.Description);

        private static bool ShortcutEq(ReflectionShortcut a, ReflectionShortcut b)
            => StrEq(a.Name, b.Name) && StrEq(a.Path, b.Path);

        // ---- 通用集合 / 标量比较 -------------------------------------------------

        private static bool StrEq(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);

        private static bool ListEq<T>(List<T> a, List<T> b, Func<T, T, bool> cmp)
        {
            a = a ?? new List<T>();
            b = b ?? new List<T>();
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!cmp(a[i], b[i])) return false;
            }
            return true;
        }

        private static bool ListEqStr(List<string> a, List<string> b)
            => ListEq(a, b, StrEq);

        private static bool ListEqInt(List<int> a, List<int> b)
            => ListEq(a, b, (x, y) => x == y);

        private static bool DictEq<TK, TV>(
            Dictionary<TK, TV> a, Dictionary<TK, TV> b, Func<TV, TV, bool> cmp)
        {
            a = a ?? new Dictionary<TK, TV>();
            b = b ?? new Dictionary<TK, TV>();
            if (a.Count != b.Count) return false;
            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out var bv)) return false;
                // 同时容忍两边都 null 的引用类型场景
                if (kv.Value == null && bv == null) continue;
                if (kv.Value == null || bv == null) return false;
                if (!cmp(kv.Value, bv)) return false;
            }
            return true;
        }

        private static bool DictEqStr(Dictionary<string, string> a, Dictionary<string, string> b)
        {
            a = a ?? new Dictionary<string, string>();
            b = b ?? new Dictionary<string, string>();
            if (a.Count != b.Count) return false;
            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out var bv)) return false;
                if (!StrEq(kv.Value, bv)) return false;
            }
            return true;
        }
    }

    #endregion

    #region FsCheck Arbitrary：合法 CheatConfig 生成器

    /// <summary>
    /// 生成"满足 <see cref="CheatConfig.Validate"/> 的合法 <see cref="CheatConfig"/>"。
    ///
    /// 关键约束：
    /// <list type="bullet">
    /// <item>profiles 至少含 <c>default</c>，最多 3 个（<c>default</c> + <c>p0..p1</c>）。</item>
    /// <item>activeProfile 命中 profiles。</item>
    /// <item>mapBookmarks ≤ 20、reflectionShortcuts ≤ 50、watchList ≤ 16、currencyIds ≤ 5。</item>
    /// <item>quickBar 槽位 1..12 唯一。</item>
    /// <item>所有字符串字段 / 列表项均非 null（避免触发 serializer 的
    ///       <c>?? string.Empty</c> 兜底导致 round-trip 假阴性）。</item>
    /// <item>EffectOverrides 与 Modules.Other 允许 <c>null</c> 值，覆盖 nullable 路径。</item>
    /// </list>
    /// </summary>
    public static class CheatConfigArbitrary
    {
        public static Arbitrary<CheatConfig> Configs() => Arb.From(GenConfig());

        private static readonly string[] EffectNames =
            { "Atk", "Def", "Crt", "Eva", "Move", "Speed" };

        private static readonly string[] OtherKeys =
            { "team", "shop", "task", "wuxue" };

        private static readonly string[] SchemeNames =
            { "default", "combat", "field" };

        // ---- 基础生成器 -----------------------------------------------------
        private static Gen<bool> GBool() => Gen.Choose(0, 1).Select(i => i == 1);

        // 0..1 区间的 float，用 1/100 步长。这种值在 float / double 都精确可表示，
        // round-trip 经 "R" 格式后逐位保真。
        private static Gen<float> GUnitFloat() =>
            Gen.Choose(0, 100).Select(i => i / 100.0f);

        // 任意有限 float，用 1/10 步长，范围 ±10000，避开 NaN/Infinity。
        private static Gen<float> GFiniteFloat() =>
            Gen.Choose(-10000, 10000).Select(i => i / 10.0f);

        private static Gen<int> GSmallInt() => Gen.Choose(0, 999999);
        private static Gen<int> GShortInt() => Gen.Choose(0, 100);

        private static Gen<string> GString(string prefix) =>
            Gen.Choose(0, 9999).Select(i => prefix + i);

        private static Gen<string> GScheme() =>
            Gen.Choose(0, SchemeNames.Length - 1).Select(i => SchemeNames[i]);

        // ---- 顶层 Config ----------------------------------------------------
        private static Gen<CheatConfig> GenConfig()
        {
            // schemaVersion 固定为 CurrentSchemaVersion：
            // Property 6 只关心字段保真，schema 迁移的单调性由 Property 7（任务 5.6）覆盖。
            // 让生成器经过迁移路径会污染本性质，导致字段保真假阴。
            return from extraCount in Gen.Choose(0, 2)            // 0..2 个额外 profile（合计 1..3）
                   from defaultProfile in GenProfile()
                   from extras in Gen.ArrayOf(extraCount, GenProfile())
                   from activeIdx in Gen.Choose(0, extraCount)    // 0=default, 1..extraCount = p{idx-1}
                   from hashCount in Gen.Choose(0, 3)
                   from hashes in Gen.ArrayOf(hashCount, GString("hash"))
                   select BuildConfig(defaultProfile, extras, activeIdx, hashes,
                       CheatConfig.CurrentSchemaVersion);
        }

        private static CheatConfig BuildConfig(
            ProfileConfig defaultProfile,
            ProfileConfig[] extras,
            int activeIdx,
            string[] hashes,
            int schemaVersion)
        {
            var profiles = new Dictionary<string, ProfileConfig>
            {
                { CheatConfig.DefaultProfileName, defaultProfile }
            };
            for (int i = 0; i < extras.Length; i++)
            {
                profiles["p" + i] = extras[i];
            }

            string activeName = activeIdx == 0
                ? CheatConfig.DefaultProfileName
                : ("p" + (activeIdx - 1));

            return new CheatConfig
            {
                SchemaVersion = schemaVersion,
                ActiveProfile = activeName,
                Profiles = profiles,
                KnownAssemblyHashes = hashes.ToList()
            };
        }

        // ---- ProfileConfig --------------------------------------------------
        private static Gen<ProfileConfig> GenProfile()
        {
            return from modules in GenModules()
                   from hotkeys in GenHotkeys()
                   from bmCount in Gen.Choose(0, CheatConfig.MaxMapBookmarks)
                   from bms in Gen.ArrayOf(bmCount, GenBookmark())
                   from scCount in Gen.Choose(0, CheatConfig.MaxReflectionShortcuts)
                   from scs in Gen.ArrayOf(scCount, GenShortcut())
                   from wlCount in Gen.Choose(0, CheatConfig.MaxWatchList)
                   from wl in Gen.ArrayOf(wlCount, GString("path"))
                   from ciCount in Gen.Choose(0, CheatConfig.MaxCurrencyIds)
                   from cis in Gen.ArrayOf(ciCount, GSmallInt())
                   select new ProfileConfig
                   {
                       Modules = modules,
                       Hotkeys = hotkeys,
                       MapBookmarks = bms.ToList(),
                       ReflectionShortcuts = scs.ToList(),
                       WatchList = wl.ToList(),
                       CurrencyIds = cis.ToList()
                   };
        }

        // ---- ModuleConfigs --------------------------------------------------
        private static Gen<ModuleConfigs> GenModules()
        {
            return from p in GenPlayer()
                   from inv in GenInventory()
                   from t in GenTime()
                   from c in GenCombat()
                   from other in GenOther()
                   select new ModuleConfigs
                   {
                       Player = p,
                       Inventory = inv,
                       Time = t,
                       Combat = c,
                       Other = other
                   };
        }

        private static Gen<PlayerConfig> GenPlayer()
        {
            return from lockHp in GBool()
                   from lockMp in GBool()
                   from lockJL in GBool()
                   from lockTL in GBool()
                   from hpT in GUnitFloat()
                   from mpT in GUnitFloat()
                   from jlT in GUnitFloat()
                   from tlT in GSmallInt()
                   from ru in GBool()
                   from effects in GenEffectOverrides()
                   select new PlayerConfig
                   {
                       LockHp = lockHp,
                       LockMp = lockMp,
                       LockJingLi = lockJL,
                       LockTiLi = lockTL,
                       HpTargetPercent = hpT,
                       MpTargetPercent = mpT,
                       JingLiTargetPercent = jlT,
                       TiLiTarget = tlT,
                       RemoveUpperBound = ru,
                       EffectOverrides = effects
                   };
        }

        // EffectOverrides：固定 6 种 effect 名，逐项决定是否包含 + 是否有值（覆盖 null 路径）。
        private static Gen<Dictionary<string, float?>> GenEffectOverrides()
        {
            var perSlot = from include in GBool()
                          from hasValue in GBool()
                          from val in GUnitFloat()
                          select new EffectSlot { Include = include, HasValue = hasValue, Value = val };

            return Gen.ArrayOf(EffectNames.Length, perSlot)
                .Select(arr =>
                {
                    var d = new Dictionary<string, float?>();
                    for (int i = 0; i < EffectNames.Length && i < arr.Length; i++)
                    {
                        if (arr[i].Include)
                        {
                            d[EffectNames[i]] = arr[i].HasValue ? (float?)arr[i].Value : null;
                        }
                    }
                    return d;
                });
        }

        private static Gen<InventoryConfig> GenInventory()
        {
            return from inf in GBool()
                   from limit in GSmallInt()
                   from cnt in Gen.Choose(0, 8)
                   from preserved in Gen.ArrayOf(cnt, GShortInt())
                   from sortQ in GBool()
                   from groupT in GBool()
                   from oo in GBool()
                   from om in GBool()
                   select new InventoryConfig
                   {
                       InfiniteUse = inf,
                       GiveAllLimit = limit,
                       PreservedTypes = preserved.ToList(),
                       SortByQuality = sortQ,
                       GroupByType = groupT,
                       OnlyOwned = oo,
                       OnlyMissing = om
                   };
        }

        private static Gen<TimeConfig> GenTime()
        {
            return from f in GBool()
                   from i in GBool()
                   from s in GBool()
                   select new TimeConfig
                   {
                       FreezeTime = f,
                       InfiniteTiLi = i,
                       SkipBehaviorCost = s
                   };
        }

        private static Gen<CombatConfig> GenCombat()
        {
            return from a in GBool()
                   from b in GBool()
                   from c in GBool()
                   from d in GBool()
                   from e in GBool()
                   from f in GBool()
                   from g in GBool()
                   from h in GBool()
                   from i in GBool()
                   select new CombatConfig
                   {
                       PlayerInvincible = a,
                       EnemyOneShot = b,
                       InfiniteMp = c,
                       NoCooldown = d,
                       InfiniteMove = e,
                       GuaranteedCrit = f,
                       GuaranteedEva = g,
                       NoActionCost = h,
                       ShowCombatLog = i
                   };
        }

        // Modules.Other：从固定 4 个 key 中按 include flag 选取，value 允许 null（覆盖 null 路径）。
        private static Gen<Dictionary<string, string>> GenOther()
        {
            var perSlot = from include in GBool()
                          from hasValue in GBool()
                          from value in GString("v")
                          select new OtherSlot { Include = include, HasValue = hasValue, Value = value };

            return Gen.ArrayOf(OtherKeys.Length, perSlot)
                .Select(arr =>
                {
                    var d = new Dictionary<string, string>();
                    for (int i = 0; i < OtherKeys.Length && i < arr.Length; i++)
                    {
                        if (arr[i].Include)
                        {
                            d[OtherKeys[i]] = arr[i].HasValue ? arr[i].Value : null;
                        }
                    }
                    return d;
                });
        }

        // ---- Hotkeys --------------------------------------------------------
        private static Gen<HotkeyProfileConfig> GenHotkeys()
        {
            return from scheme in GScheme()
                   from actCount in Gen.Choose(0, 5)
                   from actions in Gen.ArrayOf(actCount, GenAction())
                   from quickBar in GenQuickBar()
                   select new HotkeyProfileConfig
                   {
                       ActiveScheme = scheme,
                       Actions = actions.ToList(),
                       QuickBar = quickBar
                   };
        }

        private static Gen<HotkeyActionConfig> GenAction()
        {
            return from id in GString("act.")
                   from key in GString("F")
                   from modIdx in Gen.Choose(0, 3)
                   select new HotkeyActionConfig
                   {
                       Id = id,
                       Key = key,
                       Modifiers = ModName(modIdx)
                   };
        }

        private static string ModName(int idx)
        {
            switch (idx)
            {
                case 0: return "None";
                case 1: return "Shift";
                case 2: return "Ctrl";
                default: return "Alt";
            }
        }

        // QuickBar：对 12 个槽位逐位决定是否启用，保证 Slot ∈ [1,12] 唯一。
        private static Gen<List<QuickBarSlotConfig>> GenQuickBar()
        {
            int slotCount = CheatConfig.QuickBarMaxSlot - CheatConfig.QuickBarMinSlot + 1;
            var perSlot = from include in GBool()
                          from action in GString("qb.")
                          select new QuickBarSlot { Include = include, ActionId = action };

            return Gen.ArrayOf(slotCount, perSlot)
                .Select(arr =>
                {
                    var list = new List<QuickBarSlotConfig>();
                    for (int i = 0; i < slotCount && i < arr.Length; i++)
                    {
                        if (arr[i].Include)
                        {
                            list.Add(new QuickBarSlotConfig
                            {
                                Slot = CheatConfig.QuickBarMinSlot + i,
                                ActionId = arr[i].ActionId
                            });
                        }
                    }
                    return list;
                });
        }

        // ---- 列表元素 -------------------------------------------------------
        private static Gen<MapBookmark> GenBookmark()
        {
            return from name in GString("bm")
                   from scene in GString("Scene")
                   from x in GFiniteFloat()
                   from y in GFiniteFloat()
                   from desc in GString("desc")
                   select new MapBookmark
                   {
                       Name = name,
                       Scene = scene,
                       X = x,
                       Y = y,
                       Description = desc
                   };
        }

        private static Gen<ReflectionShortcut> GenShortcut()
        {
            return from name in GString("sc")
                   from path in GString("Type.field")
                   select new ReflectionShortcut
                   {
                       Name = name,
                       Path = path
                   };
        }

        // ---- 内部 helper 类型 ------------------------------------------------
        private sealed class EffectSlot
        {
            public bool Include;
            public bool HasValue;
            public float Value;
        }

        private sealed class OtherSlot
        {
            public bool Include;
            public bool HasValue;
            public string Value;
        }

        private sealed class QuickBarSlot
        {
            public bool Include;
            public string ActionId;
        }
    }

    #endregion
}
