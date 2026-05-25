using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace JinguCheat.Overlay.Cheat.Config
{
    /// <summary>
    /// <see cref="CheatConfig"/> POCO 与 <see cref="JinguCheat.Overlay.Cheat.Ipc.MiniJson"/>
    /// 对象树（<see cref="Dictionary{TKey,TValue}"/> + <see cref="List{T}"/>）之间的手写映射。
    /// <para>
    /// 之所以手写而非反射：schema 字段固定，反射会把 .NET Framework 4.7.2 / Unity China 精简 mscorlib
    /// 上"哪些 BindingFlags 可用"的不确定性带进来，且单元测试 round-trip 的可读性远不如显式映射。
    /// </para>
    /// <para>
    /// 命名规则：C# 端 PascalCase ↔ JSON 端 camelCase。键名集中在本文件，
    /// 升级 schema 时只需改这里。
    /// </para>
    /// </summary>
    internal static class ConfigSerializer
    {
        // ---- JSON 键常量 ----------------------------------------------------
        private const string KeySchemaVersion = "schemaVersion";
        private const string KeyActiveProfile = "activeProfile";
        private const string KeyProfiles = "profiles";
        private const string KeyKnownAssemblyHashes = "knownAssemblyHashes";

        private const string KeyModules = "modules";
        private const string KeyHotkeys = "hotkeys";
        private const string KeyMapBookmarks = "mapBookmarks";
        private const string KeyReflectionShortcuts = "reflectionShortcuts";
        private const string KeyWatchList = "watchList";
        private const string KeyCurrencyIds = "currencyIds";

        private const string KeyPlayer = "player";
        private const string KeyInventory = "inventory";
        private const string KeyTime = "time";
        private const string KeyCombat = "combat";
        private const string KeyTeam = "team";
        private const string KeyEquipment = "equipment";
        private const string KeyWuXue = "wuxue";
        private const string KeyHunting = "hunting";
        private const string KeyShop = "shop";
        private const string KeyMinigame = "minigame";
        private const string KeyOther = "other";

        // ---- 公共 API -------------------------------------------------------

        /// <summary>把 <see cref="CheatConfig"/> 转为可被 MiniJson 序列化的对象树。</summary>
        public static object ToObjectTree(CheatConfig cfg)
        {
            if (cfg == null) cfg = new CheatConfig();
            var obj = new Dictionary<string, object>
            {
                { KeySchemaVersion, (long)cfg.SchemaVersion },
                { KeyActiveProfile, cfg.ActiveProfile ?? CheatConfig.DefaultProfileName },
                { KeyKnownAssemblyHashes, ToStringList(cfg.KnownAssemblyHashes) },
                { KeyProfiles, ProfilesToTree(cfg.Profiles) }
            };
            return obj;
        }

        /// <summary>把 MiniJson 反序列化结果转回 <see cref="CheatConfig"/>。</summary>
        /// <param name="root">期望为 <see cref="IDictionary"/>，否则返回默认配置。</param>
        public static CheatConfig FromObjectTree(object root)
        {
            var cfg = new CheatConfig();
            if (!(root is IDictionary dict)) return cfg;

            cfg.SchemaVersion = ReadInt(dict, KeySchemaVersion, CheatConfig.CurrentSchemaVersion);
            cfg.ActiveProfile = ReadString(dict, KeyActiveProfile, CheatConfig.DefaultProfileName);
            cfg.KnownAssemblyHashes = ReadStringList(dict, KeyKnownAssemblyHashes);
            cfg.Profiles = ReadProfiles(dict, KeyProfiles);

            // 兜底：保证 Profiles 至少含 default
            if (cfg.Profiles == null || cfg.Profiles.Count == 0)
            {
                cfg.Profiles = new Dictionary<string, ProfileConfig>
                {
                    { CheatConfig.DefaultProfileName, new ProfileConfig() }
                };
            }
            else if (!cfg.Profiles.ContainsKey(CheatConfig.DefaultProfileName))
            {
                cfg.Profiles[CheatConfig.DefaultProfileName] = new ProfileConfig();
            }

            // 兜底：ActiveProfile 必须命中 Profiles
            if (string.IsNullOrEmpty(cfg.ActiveProfile) || !cfg.Profiles.ContainsKey(cfg.ActiveProfile))
            {
                cfg.ActiveProfile = CheatConfig.DefaultProfileName;
            }

            return cfg;
        }

        // ---- Profiles -------------------------------------------------------

        private static Dictionary<string, object> ProfilesToTree(Dictionary<string, ProfileConfig> profiles)
        {
            var dict = new Dictionary<string, object>();
            if (profiles == null) return dict;
            foreach (var kv in profiles)
            {
                dict[kv.Key] = ProfileToTree(kv.Value);
            }
            return dict;
        }

        private static Dictionary<string, ProfileConfig> ReadProfiles(IDictionary dict, string key)
        {
            var result = new Dictionary<string, ProfileConfig>();
            if (!(dict[key] is IDictionary inner)) return result;
            foreach (DictionaryEntry e in inner)
            {
                if (e.Key == null) continue;
                string name = e.Key.ToString();
                result[name] = ReadProfile(e.Value);
            }
            return result;
        }

        private static object ProfileToTree(ProfileConfig p)
        {
            if (p == null) p = new ProfileConfig();
            return new Dictionary<string, object>
            {
                { KeyModules, ModulesToTree(p.Modules) },
                { KeyHotkeys, HotkeysToTree(p.Hotkeys) },
                { KeyMapBookmarks, MapBookmarksToTree(p.MapBookmarks) },
                { KeyReflectionShortcuts, ReflectionShortcutsToTree(p.ReflectionShortcuts) },
                { KeyWatchList, ToStringList(p.WatchList) },
                { KeyCurrencyIds, ToLongList(p.CurrencyIds) }
            };
        }

        private static ProfileConfig ReadProfile(object node)
        {
            var p = new ProfileConfig();
            if (!(node is IDictionary dict)) return p;

            p.Modules = ReadModules(dict[KeyModules]);
            p.Hotkeys = ReadHotkeys(dict[KeyHotkeys]);
            p.MapBookmarks = ReadMapBookmarks(dict[KeyMapBookmarks]);
            p.ReflectionShortcuts = ReadReflectionShortcuts(dict[KeyReflectionShortcuts]);
            p.WatchList = ReadStringList(dict, KeyWatchList);
            p.CurrencyIds = ReadIntList(dict, KeyCurrencyIds);
            return p;
        }

        // ---- Modules --------------------------------------------------------

        private static object ModulesToTree(ModuleConfigs m)
        {
            if (m == null) m = new ModuleConfigs();
            return new Dictionary<string, object>
            {
                { KeyPlayer, PlayerToTree(m.Player) },
                { KeyInventory, InventoryToTree(m.Inventory) },
                { KeyTime, TimeToTree(m.Time) },
                { KeyCombat, CombatToTree(m.Combat) },
                { KeyTeam, TeamToTree(m.Team) },
                { KeyEquipment, EquipmentToTree(m.Equipment) },
                { KeyWuXue, WuXueToTree(m.WuXue) },
                { KeyHunting, HuntingToTree(m.Hunting) },
                { KeyShop, ShopToTree(m.Shop) },
                { KeyMinigame, MinigameToTree(m.Minigame) },
                { KeyOther, ToStringMap(m.Other) }
            };
        }

        private static ModuleConfigs ReadModules(object node)
        {
            var m = new ModuleConfigs();
            if (!(node is IDictionary dict)) return m;

            m.Player = ReadPlayer(dict[KeyPlayer]);
            m.Inventory = ReadInventory(dict[KeyInventory]);
            m.Time = ReadTime(dict[KeyTime]);
            m.Combat = ReadCombat(dict[KeyCombat]);
            m.Team = ReadTeam(dict[KeyTeam]);
            m.Equipment = ReadEquipment(dict[KeyEquipment]);
            m.WuXue = ReadWuXue(dict[KeyWuXue]);
            m.Hunting = ReadHunting(dict[KeyHunting]);
            m.Shop = ReadShop(dict[KeyShop]);
            m.Minigame = ReadMinigame(dict[KeyMinigame]);
            m.Other = ReadStringMap(dict, KeyOther);
            return m;
        }

        // ---- Player ---------------------------------------------------------

        private static object PlayerToTree(PlayerConfig p)
        {
            if (p == null) p = new PlayerConfig();
            var effects = new Dictionary<string, object>();
            if (p.EffectOverrides != null)
            {
                foreach (var kv in p.EffectOverrides)
                {
                    // null 表示未覆写，原样写入 JSON null
                    effects[kv.Key] = kv.Value.HasValue ? (object)(double)kv.Value.Value : null;
                }
            }
            return new Dictionary<string, object>
            {
                { "lockHp", p.LockHp },
                { "lockMp", p.LockMp },
                { "lockJingLi", p.LockJingLi },
                { "lockTiLi", p.LockTiLi },
                { "hpTargetPercent", (double)p.HpTargetPercent },
                { "mpTargetPercent", (double)p.MpTargetPercent },
                { "jingLiTargetPercent", (double)p.JingLiTargetPercent },
                { "tiLiTarget", (long)p.TiLiTarget },
                { "removeUpperBound", p.RemoveUpperBound },
                { "noCost", p.NoCost },
                { "effectOverrides", effects }
            };
        }

        private static PlayerConfig ReadPlayer(object node)
        {
            var p = new PlayerConfig();
            if (!(node is IDictionary dict)) return p;

            p.LockHp = ReadBool(dict, "lockHp", false);
            p.LockMp = ReadBool(dict, "lockMp", false);
            p.LockJingLi = ReadBool(dict, "lockJingLi", false);
            p.LockTiLi = ReadBool(dict, "lockTiLi", false);
            p.HpTargetPercent = (float)ReadDouble(dict, "hpTargetPercent", 1.0);
            p.MpTargetPercent = (float)ReadDouble(dict, "mpTargetPercent", 1.0);
            p.JingLiTargetPercent = (float)ReadDouble(dict, "jingLiTargetPercent", 1.0);
            p.TiLiTarget = ReadInt(dict, "tiLiTarget", 999);
            p.RemoveUpperBound = ReadBool(dict, "removeUpperBound", false);
            p.NoCost = ReadBool(dict, "noCost", false);
            p.EffectOverrides = ReadFloatNullableMap(dict, "effectOverrides");
            return p;
        }

        // ---- Inventory ------------------------------------------------------

        private static object InventoryToTree(InventoryConfig inv)
        {
            if (inv == null) inv = new InventoryConfig();
            return new Dictionary<string, object>
            {
                { "infiniteUse", inv.InfiniteUse },
                { "giveAllLimit", (long)inv.GiveAllLimit },
                { "preservedTypes", ToLongList(inv.PreservedTypes) },
                { "sortByQuality", inv.SortByQuality },
                { "groupByType", inv.GroupByType },
                { "onlyOwned", inv.OnlyOwned },
                { "onlyMissing", inv.OnlyMissing }
            };
        }

        private static InventoryConfig ReadInventory(object node)
        {
            var inv = new InventoryConfig();
            if (!(node is IDictionary dict)) return inv;

            inv.InfiniteUse = ReadBool(dict, "infiniteUse", false);
            inv.GiveAllLimit = ReadInt(dict, "giveAllLimit", 999);
            inv.PreservedTypes = ReadIntList(dict, "preservedTypes");
            inv.SortByQuality = ReadBool(dict, "sortByQuality", false);
            inv.GroupByType = ReadBool(dict, "groupByType", false);
            inv.OnlyOwned = ReadBool(dict, "onlyOwned", false);
            inv.OnlyMissing = ReadBool(dict, "onlyMissing", false);
            return inv;
        }

        // ---- Time -----------------------------------------------------------

        private static object TimeToTree(TimeConfig t)
        {
            if (t == null) t = new TimeConfig();
            return new Dictionary<string, object>
            {
                { "freezeTime", t.FreezeTime },
                { "infiniteTiLi", t.InfiniteTiLi },
                { "skipBehaviorCost", t.SkipBehaviorCost }
            };
        }

        private static TimeConfig ReadTime(object node)
        {
            var t = new TimeConfig();
            if (!(node is IDictionary dict)) return t;

            t.FreezeTime = ReadBool(dict, "freezeTime", false);
            t.InfiniteTiLi = ReadBool(dict, "infiniteTiLi", false);
            t.SkipBehaviorCost = ReadBool(dict, "skipBehaviorCost", false);
            return t;
        }

        // ---- Combat ---------------------------------------------------------

        private static object CombatToTree(CombatConfig c)
        {
            if (c == null) c = new CombatConfig();
            var friendlyCamps = new List<object>();
            if (c.FriendlyCamps != null)
            {
                foreach (var camp in c.FriendlyCamps) friendlyCamps.Add((long)camp);
            }
            return new Dictionary<string, object>
            {
                { "playerInvincible", c.PlayerInvincible },
                { "enemyOneShot", c.EnemyOneShot },
                { "infiniteMp", c.InfiniteMp },
                { "noCooldown", c.NoCooldown },
                { "infiniteMove", c.InfiniteMove },
                { "guaranteedCrit", c.GuaranteedCrit },
                { "guaranteedEva", c.GuaranteedEva },
                { "critRate", (double)c.CritRate },
                { "evaRate", (double)c.EvaRate },
                { "noActionCost", c.NoActionCost },
                { "showCombatLog", c.ShowCombatLog },
                { "immuneAllDebuff", c.ImmuneAllDebuff },
                { "friendlyCamps", friendlyCamps },
            };
        }

        private static CombatConfig ReadCombat(object node)
        {
            var c = new CombatConfig();
            // 默认实例已经把 FriendlyCamps 设置为 [0]; 老配置或 node 缺失时保持默认。
            if (!(node is IDictionary dict)) return c;

            c.PlayerInvincible = ReadBool(dict, "playerInvincible", false);
            c.EnemyOneShot = ReadBool(dict, "enemyOneShot", false);
            c.InfiniteMp = ReadBool(dict, "infiniteMp", false);
            c.NoCooldown = ReadBool(dict, "noCooldown", false);
            c.InfiniteMove = ReadBool(dict, "infiniteMove", false);
            c.GuaranteedCrit = ReadBool(dict, "guaranteedCrit", false);
            c.GuaranteedEva = ReadBool(dict, "guaranteedEva", false);
            c.CritRate = (float)ReadDouble(dict, "critRate", 0d);
            c.EvaRate = (float)ReadDouble(dict, "evaRate", 0d);
            c.NoActionCost = ReadBool(dict, "noActionCost", false);
            c.ShowCombatLog = ReadBool(dict, "showCombatLog", false);
            c.ImmuneAllDebuff = ReadBool(dict, "immuneAllDebuff", false);

            // friendlyCamps:老配置缺失时不重置为空,保持默认 [0];
            // 显式给空数组的视为"用户清空了白名单"。
            if (dict.Contains("friendlyCamps"))
            {
                c.FriendlyCamps = ReadIntList(dict, "friendlyCamps");
            }
            return c;
        }

        // ---- Team -----------------------------------------------------------

        private static object TeamToTree(TeamConfig t)
        {
            if (t == null) t = new TeamConfig();
            return new Dictionary<string, object>
            {
                { "lockAllHp", t.LockAllHp }
            };
        }

        private static TeamConfig ReadTeam(object node)
        {
            var t = new TeamConfig();
            if (!(node is IDictionary dict)) return t;

            t.LockAllHp = ReadBool(dict, "lockAllHp", false);
            return t;
        }

        // ---- Equipment ------------------------------------------------------

        private static object EquipmentToTree(EquipmentConfig e)
        {
            if (e == null) e = new EquipmentConfig();
            var multipliers = new Dictionary<string, object>();
            if (e.EffectMultipliers != null)
            {
                foreach (var kv in e.EffectMultipliers)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    multipliers[kv.Key] = (double)kv.Value;
                }
            }
            // equipItemTypes:list<int>(默认 [3])。
            // MiniJson 不支持原生 int,统一序列化为 long;读端会做类型 normalize。
            var equipTypes = new List<object>();
            if (e.EquipItemTypes != null)
            {
                foreach (var t in e.EquipItemTypes) equipTypes.Add((long)t);
            }
            return new Dictionary<string, object>
            {
                { "equipItemTypes", equipTypes },
                { "effectMultipliers", multipliers }
            };
        }

        private static EquipmentConfig ReadEquipment(object node)
        {
            var e = new EquipmentConfig();
            // 默认实例已经把 EquipItemTypes 设置为 [3]; 老配置或 node 缺失时保持默认。
            if (!(node is IDictionary dict)) return e;

            // equipItemTypes:老配置缺失时不重置为空,仍保持 [3] 默认值;
            // 显式给空数组的视为"用户清空了白名单"——尊重用户配置,即使会让"装备列表"为空。
            if (dict.Contains("equipItemTypes"))
            {
                var rawTypes = dict["equipItemTypes"];
                if (rawTypes is IList typesList)
                {
                    e.EquipItemTypes = new List<int>(typesList.Count);
                    foreach (var item in typesList)
                    {
                        switch (item)
                        {
                            case long l: e.EquipItemTypes.Add((int)l); break;
                            case int i: e.EquipItemTypes.Add(i); break;
                            case double d: e.EquipItemTypes.Add((int)d); break;
                            case string s when int.TryParse(s,
                                    System.Globalization.NumberStyles.Integer,
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    out var parsed): e.EquipItemTypes.Add(parsed); break;
                        }
                    }
                }
            }

            // 兼容老配置:effectMultipliers 缺失视为空字典。
            var raw = dict["effectMultipliers"];
            if (raw is IDictionary rawDict)
            {
                foreach (DictionaryEntry kv in rawDict)
                {
                    if (!(kv.Key is string key) || string.IsNullOrEmpty(key)) continue;
                    double v;
                    switch (kv.Value)
                    {
                        case double d: v = d; break;
                        case long l: v = l; break;
                        case int i: v = i; break;
                        case string s when double.TryParse(s,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out var parsed): v = parsed; break;
                        default: continue;
                    }
                    e.EffectMultipliers[key] = (float)v;
                }
            }
            return e;
        }

        // ---- WuXue ----------------------------------------------------------

        private static object WuXueToTree(WuXueConfig w)
        {
            if (w == null) w = new WuXueConfig();
            return new Dictionary<string, object>
            {
                { "defaultExpValue", (long)w.DefaultExpValue },
            };
        }

        private static WuXueConfig ReadWuXue(object node)
        {
            var w = new WuXueConfig();
            if (!(node is IDictionary dict)) return w;

            w.DefaultExpValue = ReadInt(dict, "defaultExpValue", 999999);
            return w;
        }

        // ---- Hunting --------------------------------------------------------

        private static object HuntingToTree(HuntingConfig h)
        {
            if (h == null) h = new HuntingConfig();
            return new Dictionary<string, object>
            {
                { "fishMustCatch", h.FishMustCatch },
                { "huntMustHit", h.HuntMustHit },
                { "defaultAnimalExp", (long)h.DefaultAnimalExp },
            };
        }

        private static HuntingConfig ReadHunting(object node)
        {
            var h = new HuntingConfig();
            if (!(node is IDictionary dict)) return h;

            h.FishMustCatch = ReadBool(dict, "fishMustCatch", false);
            h.HuntMustHit = ReadBool(dict, "huntMustHit", false);
            h.DefaultAnimalExp = ReadInt(dict, "defaultAnimalExp", 999999);
            return h;
        }

        // ---- Shop -----------------------------------------------------------

        private static object ShopToTree(ShopConfig s)
        {
            if (s == null) s = new ShopConfig();
            return new Dictionary<string, object>
            {
                { "infiniteStock", s.InfiniteStock },
            };
        }

        private static ShopConfig ReadShop(object node)
        {
            var s = new ShopConfig();
            if (!(node is IDictionary dict)) return s;

            s.InfiniteStock = ReadBool(dict, "infiniteStock", false);
            return s;
        }

        // ---- Minigame -------------------------------------------------------

        private static object MinigameToTree(MinigameConfig m)
        {
            if (m == null) m = new MinigameConfig();
            return new Dictionary<string, object>
            {
                { "lianDanBestQuality", m.LianDanBestQuality },
                { "daZaoBestQuality", m.DaZaoBestQuality },
                { "eatNoCost", m.EatNoCost },
                { "xiuLianFinish", m.XiuLianFinish },
                { "chessAutoWin", m.ChessAutoWin },
                { "fishHuntMaxReward", m.FishHuntMaxReward },
            };
        }

        private static MinigameConfig ReadMinigame(object node)
        {
            var m = new MinigameConfig();
            if (!(node is IDictionary dict)) return m;

            m.LianDanBestQuality = ReadBool(dict, "lianDanBestQuality", false);
            m.DaZaoBestQuality = ReadBool(dict, "daZaoBestQuality", false);
            m.EatNoCost = ReadBool(dict, "eatNoCost", false);
            m.XiuLianFinish = ReadBool(dict, "xiuLianFinish", false);
            m.ChessAutoWin = ReadBool(dict, "chessAutoWin", false);
            m.FishHuntMaxReward = ReadBool(dict, "fishHuntMaxReward", false);
            return m;
        }

        // ---- Hotkeys --------------------------------------------------------

        private static object HotkeysToTree(HotkeyProfileConfig h)
        {
            if (h == null) h = new HotkeyProfileConfig();
            var actions = new List<object>();
            if (h.Actions != null)
            {
                foreach (var a in h.Actions)
                {
                    if (a == null) continue;
                    actions.Add(new Dictionary<string, object>
                    {
                        { "id", a.Id ?? string.Empty },
                        { "key", a.Key ?? string.Empty },
                        { "modifiers", a.Modifiers ?? "None" }
                    });
                }
            }
            var quickBar = new List<object>();
            if (h.QuickBar != null)
            {
                foreach (var s in h.QuickBar)
                {
                    if (s == null) continue;
                    quickBar.Add(new Dictionary<string, object>
                    {
                        { "slot", (long)s.Slot },
                        { "actionId", s.ActionId ?? string.Empty }
                    });
                }
            }
            return new Dictionary<string, object>
            {
                { "actions", actions },
                { "quickBar", quickBar },
                { "activeScheme", h.ActiveScheme ?? "default" }
            };
        }

        private static HotkeyProfileConfig ReadHotkeys(object node)
        {
            var h = new HotkeyProfileConfig();
            if (!(node is IDictionary dict)) return h;

            h.ActiveScheme = ReadString(dict, "activeScheme", "default");

            if (dict["actions"] is IList actionList)
            {
                foreach (var item in actionList)
                {
                    if (!(item is IDictionary a)) continue;
                    h.Actions.Add(new HotkeyActionConfig
                    {
                        Id = ReadString(a, "id", string.Empty),
                        Key = ReadString(a, "key", string.Empty),
                        Modifiers = ReadString(a, "modifiers", "None")
                    });
                }
            }
            if (dict["quickBar"] is IList slotList)
            {
                foreach (var item in slotList)
                {
                    if (!(item is IDictionary s)) continue;
                    h.QuickBar.Add(new QuickBarSlotConfig
                    {
                        Slot = ReadInt(s, "slot", 0),
                        ActionId = ReadString(s, "actionId", string.Empty)
                    });
                }
            }
            return h;
        }

        // ---- MapBookmark / ReflectionShortcut -------------------------------

        private static object MapBookmarksToTree(List<MapBookmark> list)
        {
            var arr = new List<object>();
            if (list == null) return arr;
            foreach (var b in list)
            {
                if (b == null) continue;
                arr.Add(new Dictionary<string, object>
                {
                    { "name", b.Name ?? string.Empty },
                    { "scene", b.Scene ?? string.Empty },
                    { "x", (double)b.X },
                    { "y", (double)b.Y },
                    { "description", b.Description ?? string.Empty }
                });
            }
            return arr;
        }

        private static List<MapBookmark> ReadMapBookmarks(object node)
        {
            var list = new List<MapBookmark>();
            if (!(node is IList arr)) return list;
            foreach (var item in arr)
            {
                if (!(item is IDictionary d)) continue;
                list.Add(new MapBookmark
                {
                    Name = ReadString(d, "name", string.Empty),
                    Scene = ReadString(d, "scene", string.Empty),
                    X = (float)ReadDouble(d, "x", 0.0),
                    Y = (float)ReadDouble(d, "y", 0.0),
                    Description = ReadString(d, "description", string.Empty)
                });
            }
            return list;
        }

        private static object ReflectionShortcutsToTree(List<ReflectionShortcut> list)
        {
            var arr = new List<object>();
            if (list == null) return arr;
            foreach (var s in list)
            {
                if (s == null) continue;
                arr.Add(new Dictionary<string, object>
                {
                    { "name", s.Name ?? string.Empty },
                    { "path", s.Path ?? string.Empty },
                    { "kind", string.IsNullOrEmpty(s.Kind) ? ReflectionShortcut.DefaultKind : s.Kind },
                });
            }
            return arr;
        }

        private static List<ReflectionShortcut> ReadReflectionShortcuts(object node)
        {
            var list = new List<ReflectionShortcut>();
            if (!(node is IList arr)) return list;
            foreach (var item in arr)
            {
                if (!(item is IDictionary d)) continue;
                list.Add(new ReflectionShortcut
                {
                    Name = ReadString(d, "name", string.Empty),
                    Path = ReadString(d, "path", string.Empty),
                    // kind 字段在老 schema 中不存在 → 回填默认 "read"
                    Kind = ReadString(d, "kind", ReflectionShortcut.DefaultKind),
                });
            }
            return list;
        }

        // ---- 基础类型读取 ----------------------------------------------------

        private static int ReadInt(IDictionary dict, string key, int fallback)
        {
            var v = dict[key];
            if (v == null) return fallback;
            switch (v)
            {
                case long l: return (int)l;
                case int i: return i;
                case double d: return (int)d;
                case float f: return (int)f;
                case bool b: return b ? 1 : 0;
                case string s:
                    return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : fallback;
                default:
                    try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
                    catch { return fallback; }
            }
        }

        private static double ReadDouble(IDictionary dict, string key, double fallback)
        {
            var v = dict[key];
            if (v == null) return fallback;
            switch (v)
            {
                case double d: return d;
                case float f: return f;
                case long l: return l;
                case int i: return i;
                case string s:
                    return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : fallback;
                default:
                    try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
                    catch { return fallback; }
            }
        }

        private static bool ReadBool(IDictionary dict, string key, bool fallback)
        {
            var v = dict[key];
            if (v == null) return fallback;
            switch (v)
            {
                case bool b: return b;
                case long l: return l != 0;
                case int i: return i != 0;
                case string s:
                    if (bool.TryParse(s, out var p)) return p;
                    return fallback;
                default: return fallback;
            }
        }

        private static string ReadString(IDictionary dict, string key, string fallback)
        {
            var v = dict[key];
            if (v == null) return fallback;
            return v as string ?? v.ToString();
        }

        private static List<string> ReadStringList(IDictionary dict, string key)
        {
            var list = new List<string>();
            if (!(dict[key] is IList arr)) return list;
            foreach (var item in arr)
            {
                if (item == null) continue;
                list.Add(item as string ?? item.ToString());
            }
            return list;
        }

        private static List<int> ReadIntList(IDictionary dict, string key)
        {
            var list = new List<int>();
            if (!(dict[key] is IList arr)) return list;
            foreach (var item in arr)
            {
                if (item == null) continue;
                switch (item)
                {
                    case long l: list.Add((int)l); break;
                    case int i: list.Add(i); break;
                    case double d: list.Add((int)d); break;
                    case string s:
                        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p))
                            list.Add(p);
                        break;
                    default:
                        try { list.Add(Convert.ToInt32(item, CultureInfo.InvariantCulture)); }
                        catch { /* skip */ }
                        break;
                }
            }
            return list;
        }

        private static Dictionary<string, float?> ReadFloatNullableMap(IDictionary dict, string key)
        {
            var result = new Dictionary<string, float?>();
            if (!(dict[key] is IDictionary inner)) return result;
            foreach (DictionaryEntry e in inner)
            {
                if (e.Key == null) continue;
                string k = e.Key.ToString();
                if (e.Value == null)
                {
                    result[k] = null;
                    continue;
                }
                switch (e.Value)
                {
                    case double d: result[k] = (float)d; break;
                    case float f: result[k] = f; break;
                    case long l: result[k] = l; break;
                    case int i: result[k] = i; break;
                    case string s:
                        if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
                            result[k] = p;
                        else
                            result[k] = null;
                        break;
                    default: result[k] = null; break;
                }
            }
            return result;
        }

        private static Dictionary<string, string> ReadStringMap(IDictionary dict, string key)
        {
            var result = new Dictionary<string, string>();
            if (!(dict[key] is IDictionary inner)) return result;
            foreach (DictionaryEntry e in inner)
            {
                if (e.Key == null) continue;
                string k = e.Key.ToString();
                result[k] = e.Value == null ? null : (e.Value as string ?? e.Value.ToString());
            }
            return result;
        }

        // ---- 序列化辅助 ------------------------------------------------------

        private static List<object> ToStringList(IEnumerable<string> source)
        {
            var arr = new List<object>();
            if (source == null) return arr;
            foreach (var s in source) arr.Add(s);
            return arr;
        }

        private static List<object> ToLongList(IEnumerable<int> source)
        {
            var arr = new List<object>();
            if (source == null) return arr;
            foreach (var i in source) arr.Add((long)i);
            return arr;
        }

        private static Dictionary<string, object> ToStringMap(Dictionary<string, string> source)
        {
            var dict = new Dictionary<string, object>();
            if (source == null) return dict;
            foreach (var kv in source) dict[kv.Key] = kv.Value;
            return dict;
        }
    }
}
