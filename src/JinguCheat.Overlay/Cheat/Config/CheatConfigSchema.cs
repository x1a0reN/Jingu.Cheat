using System.Collections.Generic;

namespace JinguCheat.Overlay.Cheat.Config
{
    /// <summary>
    /// JinguCheat.Cheats.json 顶层 schema。
    /// <para>
    /// 详见 design.md §12 "配置文件 schema"：每个 profile 持有一份完整的模块配置，
    /// 顶层只持有 <see cref="ActiveProfile"/> 指针、<see cref="Profiles"/> 字典与
    /// <see cref="KnownAssemblyHashes"/> 列表。
    /// </para>
    /// <para>
    /// 本类是纯 POCO，序列化由 <see cref="ConfigStore"/>（任务 5.2）通过
    /// <see cref="JinguCheat.Overlay.Cheat.Ipc.MiniJson"/> 完成；类内仅保留 schema 自洽的
    /// <see cref="Validate"/> 与 <see cref="Clone"/>，不依赖任何序列化框架。
    /// </para>
    /// </summary>
    /// <remarks>
    /// 字段命名规则：C# 端用 PascalCase（CLR 习惯），JSON 端用 camelCase。
    /// 二者的映射在 <see cref="ConfigStore"/> 内部一次性完成，schema 类自身不感知。
    /// </remarks>
    public sealed class CheatConfig
    {
        /// <summary>
        /// 当前编译时的 schema 版本号。
        /// 升级时同步更新此值，并在 <c>ConfigMigrator</c> 中追加迁移分支（任务 5.4）。
        /// </summary>
        public const int CurrentSchemaVersion = 1;

        // ---- 约束常量 ----------------------------------------------------
        // 全部对外暴露 const，方便 UI 端、文档以及单元测试共享同一份上限。

        /// <summary>地图坐标书签上限（R14.8）。</summary>
        public const int MaxMapBookmarks = 20;

        /// <summary>反射控制台快捷路径上限（R20.7）。</summary>
        public const int MaxReflectionShortcuts = 50;

        /// <summary>反射控制台 LiveWatch 列表上限（R20.5）。</summary>
        public const int MaxWatchList = 16;

        /// <summary>货币 ID 白名单上限（R12.3）。</summary>
        public const int MaxCurrencyIds = 5;

        /// <summary>快捷条最小槽位编号（含）。对应物理键 Alpha1。</summary>
        public const int QuickBarMinSlot = 1;

        /// <summary>快捷条最大槽位编号（含）。1..10 → Alpha1..Alpha0；11 → Minus；12 → Equals。</summary>
        public const int QuickBarMaxSlot = 12;

        /// <summary>默认 profile 的固定键名，永远不允许从 <see cref="Profiles"/> 中移除。</summary>
        public const string DefaultProfileName = "default";

        /// <summary>
        /// schema 版本号。读盘时若小于 <see cref="CurrentSchemaVersion"/> 由迁移器升级；
        /// 大于当前版本时被视为来自更新版本，<see cref="ConfigStore"/> 应回退默认配置。
        /// </summary>
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        /// <summary>当前激活的 profile 键名，必须存在于 <see cref="Profiles"/>。</summary>
        public string ActiveProfile { get; set; } = DefaultProfileName;

        /// <summary>
        /// profile 字典：键为 profile 名（如 <c>default</c> / <c>Profile1</c> ...），
        /// 值为完整的模块配置快照。至少包含 <see cref="DefaultProfileName"/>。
        /// </summary>
        public Dictionary<string, ProfileConfig> Profiles { get; set; }
            = new Dictionary<string, ProfileConfig>
            {
                { DefaultProfileName, new ProfileConfig() }
            };

        /// <summary>
        /// 已知兼容的 <c>Assembly-CSharp.dll</c> SHA-256 哈希集合。
        /// 用于启动期版本兼容性自检（R24.1，由任务 6.6 实现）。
        /// </summary>
        public List<string> KnownAssemblyHashes { get; set; } = new List<string>();

        /// <summary>
        /// 校验当前实例是否满足 schema 约束。
        /// 返回 <see cref="ConfigValidationResult"/>，包含错误列表；调用方按需选择 fail-fast 或继续。
        /// </summary>
        /// <remarks>
        /// 校验项（与 design.md §12 "ProfileConfig 约束"对齐）：
        /// <list type="bullet">
        /// <item><see cref="Profiles"/> 至少含 <see cref="DefaultProfileName"/></item>
        /// <item><see cref="ActiveProfile"/> 必须命中 <see cref="Profiles"/> 中已有键</item>
        /// <item>每个 profile 内 <see cref="ProfileConfig.MapBookmarks"/> ≤ 20</item>
        /// <item>每个 profile 内 <see cref="ProfileConfig.ReflectionShortcuts"/> ≤ 50</item>
        /// <item>每个 profile 内 <see cref="ProfileConfig.WatchList"/> ≤ 16</item>
        /// <item>每个 profile 内 <see cref="ProfileConfig.CurrencyIds"/> ≤ 5</item>
        /// <item>每个 profile 内 <see cref="HotkeyProfileConfig.QuickBar"/> 槽位 ∈ [1,12] 且唯一</item>
        /// </list>
        /// </remarks>
        public ConfigValidationResult Validate()
        {
            var result = new ConfigValidationResult();

            if (Profiles == null || Profiles.Count == 0)
            {
                result.AddError("profiles 为空，必须至少包含 'default'。");
                return result; // 后续校验依赖 Profiles 非空，提前返回
            }

            if (!Profiles.ContainsKey(DefaultProfileName))
            {
                result.AddError("profiles 必须包含键 '" + DefaultProfileName + "'。");
            }

            if (string.IsNullOrEmpty(ActiveProfile) || !Profiles.ContainsKey(ActiveProfile))
            {
                result.AddError("activeProfile '" + (ActiveProfile ?? "<null>") + "' 不在 profiles 中。");
            }

            foreach (var kv in Profiles)
            {
                if (kv.Value == null)
                {
                    result.AddError("profile '" + kv.Key + "' 为 null。");
                    continue;
                }
                ValidateProfile(kv.Key, kv.Value, result);
            }

            return result;
        }

        private static void ValidateProfile(string name, ProfileConfig profile, ConfigValidationResult result)
        {
            // 集合长度上限
            if (profile.MapBookmarks != null && profile.MapBookmarks.Count > MaxMapBookmarks)
            {
                result.AddError("profile '" + name + "' 的 mapBookmarks 数量 " +
                                profile.MapBookmarks.Count + " 超过上限 " + MaxMapBookmarks + "。");
            }
            if (profile.ReflectionShortcuts != null && profile.ReflectionShortcuts.Count > MaxReflectionShortcuts)
            {
                result.AddError("profile '" + name + "' 的 reflectionShortcuts 数量 " +
                                profile.ReflectionShortcuts.Count + " 超过上限 " + MaxReflectionShortcuts + "。");
            }
            if (profile.WatchList != null && profile.WatchList.Count > MaxWatchList)
            {
                result.AddError("profile '" + name + "' 的 watchList 数量 " +
                                profile.WatchList.Count + " 超过上限 " + MaxWatchList + "。");
            }
            if (profile.CurrencyIds != null && profile.CurrencyIds.Count > MaxCurrencyIds)
            {
                result.AddError("profile '" + name + "' 的 currencyIds 数量 " +
                                profile.CurrencyIds.Count + " 超过上限 " + MaxCurrencyIds + "。");
            }

            // QuickBar 槽位检查
            var quickBar = profile.Hotkeys?.QuickBar;
            if (quickBar != null && quickBar.Count > 0)
            {
                var seen = new HashSet<int>();
                foreach (var slot in quickBar)
                {
                    if (slot == null) continue;
                    if (slot.Slot < QuickBarMinSlot || slot.Slot > QuickBarMaxSlot)
                    {
                        result.AddError("profile '" + name + "' 的 quickBar 槽位 " + slot.Slot +
                                        " 越界（应 ∈ [" + QuickBarMinSlot + "," + QuickBarMaxSlot + "]）。");
                        continue;
                    }
                    if (!seen.Add(slot.Slot))
                    {
                        result.AddError("profile '" + name + "' 的 quickBar 槽位 " + slot.Slot + " 重复。");
                    }
                }
            }
        }

        /// <summary>
        /// 深拷贝当前 schema 实例，用于 Profile 切换前的快照、导入预演等场景。
        /// 生成的副本与原对象互不影响，包括嵌套字典、列表与子对象。
        /// </summary>
        public CheatConfig Clone()
        {
            var copy = new CheatConfig
            {
                SchemaVersion = SchemaVersion,
                ActiveProfile = ActiveProfile,
                KnownAssemblyHashes = KnownAssemblyHashes == null
                    ? new List<string>()
                    : new List<string>(KnownAssemblyHashes),
                Profiles = new Dictionary<string, ProfileConfig>()
            };
            if (Profiles != null)
            {
                foreach (var kv in Profiles)
                {
                    copy.Profiles[kv.Key] = kv.Value?.Clone() ?? new ProfileConfig();
                }
            }
            return copy;
        }
    }
}

namespace JinguCheat.Overlay.Cheat.Config
{
    /// <summary>
    /// 单个 profile 的完整配置：模块开关、热键映射、地图书签、反射快捷路径等。
    /// 每个 profile 都是自洽的快照，切换 profile 等价于把所有模块的状态整体置换。
    /// </summary>
    public sealed class ProfileConfig
    {
        /// <summary>各业务模块的配置（内嵌强类型字段 + 自由扩展槽）。</summary>
        public ModuleConfigs Modules { get; set; } = new ModuleConfigs();

        /// <summary>热键 + 快捷条配置。</summary>
        public HotkeyProfileConfig Hotkeys { get; set; } = new HotkeyProfileConfig();

        /// <summary>地图坐标书签，最多 20 条（R14.8）。</summary>
        public List<MapBookmark> MapBookmarks { get; set; } = new List<MapBookmark>();

        /// <summary>反射控制台快捷路径，最多 50 条（R20.7）。</summary>
        public List<ReflectionShortcut> ReflectionShortcuts { get; set; } = new List<ReflectionShortcut>();

        /// <summary>反射 LiveWatch 监听路径列表，最多 16 条（R20.5）。</summary>
        public List<string> WatchList { get; set; } = new List<string>();

        /// <summary>视为"货币"的 ItemId 白名单，最多 5 个（R12.3）。</summary>
        public List<int> CurrencyIds { get; set; } = new List<int>();

        /// <summary>深拷贝当前 profile。</summary>
        public ProfileConfig Clone()
        {
            return new ProfileConfig
            {
                Modules = Modules?.Clone() ?? new ModuleConfigs(),
                Hotkeys = Hotkeys?.Clone() ?? new HotkeyProfileConfig(),
                MapBookmarks = CloneList(MapBookmarks, b => b?.Clone()),
                ReflectionShortcuts = CloneList(ReflectionShortcuts, s => s?.Clone()),
                WatchList = WatchList == null ? new List<string>() : new List<string>(WatchList),
                CurrencyIds = CurrencyIds == null ? new List<int>() : new List<int>(CurrencyIds)
            };
        }

        private static List<T> CloneList<T>(List<T> source, System.Func<T, T> clone) where T : class
        {
            var result = new List<T>();
            if (source == null) return result;
            foreach (var item in source) result.Add(clone(item));
            return result;
        }
    }

    /// <summary>
    /// 各业务模块的强类型配置容器。
    /// <para>
    /// 高频模块用强类型字段，低频模块通过 <see cref="Other"/> 暂存原始 JSON 字符串
    /// （避免 schema 类爆炸）。具体模块可在自身实现里读写 <see cref="Other"/> 自定义键。
    /// </para>
    /// </summary>
    public sealed class ModuleConfigs
    {
        /// <summary>玩家本体模块（R2）。</summary>
        public PlayerConfig Player { get; set; } = new PlayerConfig();

        /// <summary>物品 / 背包模块（R5）。</summary>
        public InventoryConfig Inventory { get; set; } = new InventoryConfig();

        /// <summary>时间 / 体力模块（R13）。</summary>
        public TimeConfig Time { get; set; } = new TimeConfig();

        /// <summary>战斗模块（R15、R17）。</summary>
        public CombatConfig Combat { get; set; } = new CombatConfig();

        /// <summary>队友养成模块（R3）。</summary>
        public TeamConfig Team { get; set; } = new TeamConfig();

        /// <summary>装备模块（R6）。</summary>
        public EquipmentConfig Equipment { get; set; } = new EquipmentConfig();

        /// <summary>武学模块（R4）。</summary>
        public WuXueConfig WuXue { get; set; } = new WuXueConfig();

        /// <summary>钓鱼 / 打猎 / 驯兽模块（R8）。</summary>
        public HuntingConfig Hunting { get; set; } = new HuntingConfig();

        /// <summary>商店模块（R12.1 / R12.2 / R12.6）。</summary>
        public ShopConfig Shop { get; set; } = new ShopConfig();

        /// <summary>养成场景小游戏模块(R18 / design.md §M17)。</summary>
        public MinigameConfig Minigame { get; set; } = new MinigameConfig();

        /// <summary>
        /// 其余模块的扩展配置：键为 moduleId（如 <c>map</c> / <c>achievement</c>），
        /// 值为该模块自定义 schema 的 JSON 文本快照。
        /// </summary>
        public Dictionary<string, string> Other { get; set; } = new Dictionary<string, string>();

        /// <summary>深拷贝当前模块配置。</summary>
        public ModuleConfigs Clone()
        {
            return new ModuleConfigs
            {
                Player = Player?.Clone() ?? new PlayerConfig(),
                Inventory = Inventory?.Clone() ?? new InventoryConfig(),
                Time = Time?.Clone() ?? new TimeConfig(),
                Combat = Combat?.Clone() ?? new CombatConfig(),
                Team = Team?.Clone() ?? new TeamConfig(),
                Equipment = Equipment?.Clone() ?? new EquipmentConfig(),
                WuXue = WuXue?.Clone() ?? new WuXueConfig(),
                Hunting = Hunting?.Clone() ?? new HuntingConfig(),
                Shop = Shop?.Clone() ?? new ShopConfig(),
                Minigame = Minigame?.Clone() ?? new MinigameConfig(),
                Other = Other == null
                    ? new Dictionary<string, string>()
                    : new Dictionary<string, string>(Other)
            };
        }
    }

    /// <summary>玩家本体配置（对应 design.md §12.2 player schema）。</summary>
    public sealed class PlayerConfig
    {
        /// <summary>是否锁定 HP。</summary>
        public bool LockHp { get; set; }

        /// <summary>是否锁定 MP。</summary>
        public bool LockMp { get; set; }

        /// <summary>是否锁定精力。</summary>
        public bool LockJingLi { get; set; }

        /// <summary>是否锁定体力。</summary>
        public bool LockTiLi { get; set; }

        /// <summary>HP 锁定目标百分比，[0, 1]。</summary>
        public float HpTargetPercent { get; set; } = 1.0f;

        /// <summary>MP 锁定目标百分比，[0, 1]。</summary>
        public float MpTargetPercent { get; set; } = 1.0f;

        /// <summary>精力锁定目标百分比，[0, 1]。</summary>
        public float JingLiTargetPercent { get; set; } = 1.0f;

        /// <summary>体力锁定目标值（绝对值）。</summary>
        public int TiLiTarget { get; set; } = 999;

        /// <summary>是否解除上限钳制（R2.5）。</summary>
        public bool RemoveUpperBound { get; set; }

        /// <summary>
        /// 是否启用"无视消耗"——技能 / 物品 / 招式不扣资源（HP/MP/JingLi/TiLi）。
        /// 由 OnTick 在外层 200ms 节奏内做边沿检测，命中时把 m_xx 写回当前帧上一次的值。
        /// </summary>
        public bool NoCost { get; set; }

        /// <summary>EffectId → 覆写值。null 表示未覆写。</summary>
        public Dictionary<string, float?> EffectOverrides { get; set; } = new Dictionary<string, float?>();

        /// <summary>深拷贝。</summary>
        public PlayerConfig Clone()
        {
            return new PlayerConfig
            {
                LockHp = LockHp,
                LockMp = LockMp,
                LockJingLi = LockJingLi,
                LockTiLi = LockTiLi,
                HpTargetPercent = HpTargetPercent,
                MpTargetPercent = MpTargetPercent,
                JingLiTargetPercent = JingLiTargetPercent,
                TiLiTarget = TiLiTarget,
                RemoveUpperBound = RemoveUpperBound,
                NoCost = NoCost,
                EffectOverrides = EffectOverrides == null
                    ? new Dictionary<string, float?>()
                    : new Dictionary<string, float?>(EffectOverrides)
            };
        }
    }

    /// <summary>物品 / 背包配置（对应 design.md §12.2 inventory schema）。</summary>
    public sealed class InventoryConfig
    {
        /// <summary>是否开启物品无限使用。</summary>
        public bool InfiniteUse { get; set; }

        /// <summary>"给予全部"操作单次最多投放数量(对单条物品的总持有数上限,旧字段)。</summary>
        public int GiveAllLimit { get; set; } = 999;

        /// <summary>
        /// "give-all" 批量发放时,对每个物品额外发放的份数(R5.3 / tasks.md 10.3)。
        /// 与 <see cref="GiveAllLimit"/> 不同:这里是"每个物品发 N 份"的语义,
        /// 单条调用即 <c>ChangeItem(id, GiveAllCountPerItem, false)</c>。
        /// 默认 99 与 design.md §M4 默认值对齐。
        /// </summary>
        public int GiveAllCountPerItem { get; set; } = 99;

        /// <summary>清空背包时的保留 ItemType 白名单。</summary>
        public List<int> PreservedTypes { get; set; } = new List<int>();

        /// <summary>视图：按品质排序。</summary>
        public bool SortByQuality { get; set; }

        /// <summary>视图：按类型分组。</summary>
        public bool GroupByType { get; set; }

        /// <summary>视图：仅显示已持有。</summary>
        public bool OnlyOwned { get; set; }

        /// <summary>视图：仅显示未持有。</summary>
        public bool OnlyMissing { get; set; }

        /// <summary>深拷贝。</summary>
        public InventoryConfig Clone()
        {
            return new InventoryConfig
            {
                InfiniteUse = InfiniteUse,
                GiveAllLimit = GiveAllLimit,
                GiveAllCountPerItem = GiveAllCountPerItem,
                PreservedTypes = PreservedTypes == null
                    ? new List<int>()
                    : new List<int>(PreservedTypes),
                SortByQuality = SortByQuality,
                GroupByType = GroupByType,
                OnlyOwned = OnlyOwned,
                OnlyMissing = OnlyMissing
            };
        }
    }

    /// <summary>时间 / 体力配置（对应 design.md §12.2 time schema）。</summary>
    public sealed class TimeConfig
    {
        /// <summary>冻结时间。</summary>
        public bool FreezeTime { get; set; }

        /// <summary>无限体力。</summary>
        public bool InfiniteTiLi { get; set; }

        /// <summary>跳过行为耗时。</summary>
        public bool SkipBehaviorCost { get; set; }

        /// <summary>深拷贝。</summary>
        public TimeConfig Clone()
        {
            return new TimeConfig
            {
                FreezeTime = FreezeTime,
                InfiniteTiLi = InfiniteTiLi,
                SkipBehaviorCost = SkipBehaviorCost
            };
        }
    }

    /// <summary>战斗配置（对应 design.md §12.2 combat schema 与 R15、R17）。</summary>
    public sealed class CombatConfig
    {
        /// <summary>玩家无敌。</summary>
        public bool PlayerInvincible { get; set; }

        /// <summary>敌方一击必杀。</summary>
        public bool EnemyOneShot { get; set; }

        /// <summary>无限 MP。</summary>
        public bool InfiniteMp { get; set; }

        /// <summary>无冷却。</summary>
        public bool NoCooldown { get; set; }

        /// <summary>无限移动力。</summary>
        public bool InfiniteMove { get; set; }

        /// <summary>必定暴击。</summary>
        public bool GuaranteedCrit { get; set; }

        /// <summary>必定闪避。</summary>
        public bool GuaranteedEva { get; set; }

        /// <summary>
        /// 暴击触发率（0..1，默认 0 = 不强制）。
        /// 仅在 <see cref="GuaranteedCrit"/> = false 时生效；
        /// CombatModule 在结算前根据该值决定是否强制 crit。值 = 1 等价于 GuaranteedCrit=true。
        /// </summary>
        public float CritRate { get; set; }

        /// <summary>
        /// 闪避触发率（0..1，默认 0 = 不强制）。
        /// 仅在 <see cref="GuaranteedEva"/> = false 时生效。
        /// </summary>
        public float EvaRate { get; set; }

        /// <summary>动作零消耗。</summary>
        public bool NoActionCost { get; set; }

        /// <summary>显示战斗日志。</summary>
        public bool ShowCombatLog { get; set; }

        /// <summary>
        /// 我方免疫全部 Debuff 开关(R16.7,combat-buff 模块持有)。
        /// </summary>
        /// <remarks>
        /// 启用后 <c>CombatBuffModule</c> 在每帧 16ms tick 中扫描友方 Role 的 <c>m_buffs</c>,
        /// 移除 <c>BuffInfo.m_type.ToString().StartsWith("De")</c> 的 BuffInfo。开关与
        /// 战斗模块的开关同住 <see cref="CombatConfig"/>,以便 R23.6 Profile 切换时一并迁移。
        /// </remarks>
        public bool ImmuneAllDebuff { get; set; }

        /// <summary>
        /// 友方阵营白名单(R15.1 / R15.8)。
        /// </summary>
        /// <remarks>
        /// <para>
        /// <c>Role.m_camp</c> 在游戏内是 <c>CampType</c> 枚举的底层 int,默认认为 <c>0 = Player</c>
        /// 视为玩家方。不同版本游戏可能让 NPC 友方阵营也参与战斗(例如剧情同盟),
        /// 此时用户可在 UI 把额外的 camp 编号加入此列表,让 <c>heal-all</c> /
        /// <c>PlayerInvincible</c> 等"我方"逻辑同时覆盖这些 camp。
        /// </para>
        /// <para>
        /// 默认值 <c>[0]</c>:与 design.md §M15 一致,仅玩家本阵营被视为 friendly。
        /// 空列表视为"用户清空了白名单",此时所有 Role 都被识别为敌方;模块不会强行
        /// 兜底回 <c>[0]</c>,尊重用户配置。
        /// </para>
        /// </remarks>
        public List<int> FriendlyCamps { get; set; } = new List<int> { 0 };

        /// <summary>深拷贝。</summary>
        public CombatConfig Clone()
        {
            return new CombatConfig
            {
                PlayerInvincible = PlayerInvincible,
                EnemyOneShot = EnemyOneShot,
                InfiniteMp = InfiniteMp,
                NoCooldown = NoCooldown,
                InfiniteMove = InfiniteMove,
                GuaranteedCrit = GuaranteedCrit,
                GuaranteedEva = GuaranteedEva,
                CritRate = CritRate,
                EvaRate = EvaRate,
                NoActionCost = NoActionCost,
                ShowCombatLog = ShowCombatLog,
                ImmuneAllDebuff = ImmuneAllDebuff,
                FriendlyCamps = FriendlyCamps == null
                    ? new List<int>()
                    : new List<int>(FriendlyCamps),
            };
        }
    }

    /// <summary>队友养成配置（R3.4 LockAllHp）。</summary>
    /// <remarks>
    /// 当前仅放一个开关：<see cref="LockAllHp"/>。
    /// 启用后 <see cref="JinguCheat.Overlay.Cheat.Modules.TeamModule"/> 在 1Hz Tick 中
    /// 把 <c>SaveData.m_characterDic</c> 内每个 <c>CharacterInfo.m_hp</c> 写回 1.0f。
    /// 后续若新增"锁定 MP / 精力"等多字段开关，按 PlayerConfig 的方式平铺到本类即可，
    /// 无需让 TeamModule 自定义 schema 字符串。
    /// </remarks>
    public sealed class TeamConfig
    {
        /// <summary>锁定全队 HP（R3.4）。</summary>
        public bool LockAllHp { get; set; }

        /// <summary>深拷贝。</summary>
        public TeamConfig Clone()
        {
            return new TeamConfig
            {
                LockAllHp = LockAllHp
            };
        }
    }

    /// <summary>装备模块配置（R6.1 / R6.5 / R6.6）。</summary>
    /// <remarks>
    /// <para>
    /// 持有两块用户可调的装备域配置:
    /// </para>
    /// <list type="bullet">
    /// <item><description><see cref="EquipItemTypes"/>:被视作"装备类"物品的 <c>ItemData.m_type</c>
    ///     白名单。游戏内不同版本对装备类型枚举编号不同(R6.1 列表筛选要从 <c>DBLoad.Item</c> 抽出
    ///     装备物品),用 List 暴露给 UI 让用户按需调整。默认仅 <c>[3]</c>(常见的"装备"主类型),
    ///     兼容性自检失败时由用户改成游戏当前版本的真实编号。</description></item>
    /// <item><description><see cref="EffectMultipliers"/>:R6.5 全局效果倍率映射。
    ///     键是 <c>EffectId</c> 名(如 <c>"Atk"</c> / <c>"Crt"</c>),值是用户在 UI 设置的目标倍率
    ///     (默认 1.0 = 不修改)。本段先创建空字段,真正的"倍率应用 / 撤销"由后续段次的
    ///     <c>set-effect-mul</c> op 与 <see cref="ICheatModule.Revert"/> 实现。</description></item>
    /// </list>
    /// <para>
    /// 这里只持久化"用户的偏好配置",不缓存运行时 Δ 值;那部分进入
    /// <see cref="CheatModuleBase.Originals"/>,由模块自己维护。
    /// </para>
    /// </remarks>
    public sealed class EquipmentConfig
    {
        /// <summary>
        /// 视为"装备类"物品的 <c>ItemData.m_type</c> 白名单。
        /// 默认 <c>[3]</c>(R6.1 / design.md §M6),用户可通过 ConfigStore 编辑。
        /// </summary>
        public List<int> EquipItemTypes { get; set; } = new List<int> { 3 };

        /// <summary>
        /// EffectId → 倍率映射。键为 <c>"Atk"</c> / <c>"Def"</c> / <c>"Crt"</c> 等;
        /// 值为目标倍率,典型范围 [0, 10]。空表视为"未启用任何倍率覆写"。
        /// 本段仅创建字段,具体应用逻辑在第 2 段实现。
        /// </summary>
        public Dictionary<string, float> EffectMultipliers { get; set; } = new Dictionary<string, float>();

        /// <summary>深拷贝。</summary>
        public EquipmentConfig Clone()
        {
            return new EquipmentConfig
            {
                EquipItemTypes = EquipItemTypes == null
                    ? new List<int>()
                    : new List<int>(EquipItemTypes),
                EffectMultipliers = EffectMultipliers == null
                    ? new Dictionary<string, float>()
                    : new Dictionary<string, float>(EffectMultipliers)
            };
        }
    }

    /// <summary>武学模块配置（R4 / design.md §M3）。</summary>
    /// <remarks>
    /// <para>
    /// 武学模块的 op 主要是"一次性写入 SaveData 集合"或"调用 SaveData 的 Equip*/Unlock*/Read* 方法",
    /// 真正长期保存的用户偏好极少。当前 schema 仅持久化 <see cref="DefaultExpValue"/> ——
    /// "set-exp" op 在缺省 <c>exp</c> 参数时使用的默认值,默认 999999(R4.3 钳制上限)。
    /// </para>
    /// <para>
    /// 后续若 R4 衍生出更多需要持久化的偏好(例如"满级写入用什么阈值"),按 <see cref="EquipmentConfig"/>
    /// 的方式扁平追加字段即可。
    /// </para>
    /// </remarks>
    public sealed class WuXueConfig
    {
        /// <summary>
        /// "set-exp" 在 args 中未携带 exp 时的回退默认值,默认 999999 与 R4.3 钳制上限一致。
        /// </summary>
        public int DefaultExpValue { get; set; } = 999999;

        /// <summary>深拷贝。</summary>
        public WuXueConfig Clone()
        {
            return new WuXueConfig
            {
                DefaultExpValue = DefaultExpValue,
            };
        }
    }

    /// <summary>钓鱼 / 打猎 / 驯兽模块配置(R8 / design.md §M7)。</summary>
    /// <remarks>
    /// <para>
    /// 持有三个开关:
    /// <list type="bullet">
    /// <item><description><see cref="FishMustCatch"/>(R8.3):"钓鱼必中"主开关。
    ///     启用后 HuntingModule 在 100ms tick 中拿 FishWindow 实例,把 m_fishingState /
    ///     m_progress / m_result 等候选字段写入 successValueCandidates 中第一个生效值。</description></item>
    /// <item><description><see cref="HuntMustHit"/>(R8.4):"打猎必中"主开关,语义同上,作用于 HuntWindow。</description></item>
    /// <item><description><see cref="DefaultAnimalExp"/>(R8.5):"动物经验全满" op 的目标值,默认 999999。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// FishMustCatch / HuntMustHit 字段定位失败(R18.8)时,模块会把对应开关自动置回 false 并 toast 提示;
    /// 字段值由模块自身维护"已应用值"的运行期状态,不进入 schema。
    /// </para>
    /// </remarks>
    public sealed class HuntingConfig
    {
        /// <summary>钓鱼必中开关(R8.3)。默认 false。</summary>
        public bool FishMustCatch { get; set; }

        /// <summary>打猎必中开关(R8.4)。默认 false。</summary>
        public bool HuntMustHit { get; set; }

        /// <summary>"动物经验全满" op 写入的目标值(R8.5)。默认 999999,与 requirements 原文 99999 兼容。</summary>
        public int DefaultAnimalExp { get; set; } = 999999;

        /// <summary>深拷贝。</summary>
        public HuntingConfig Clone()
        {
            return new HuntingConfig
            {
                FishMustCatch = FishMustCatch,
                HuntMustHit = HuntMustHit,
                DefaultAnimalExp = DefaultAnimalExp,
            };
        }
    }

    /// <summary>商店模块配置(R12.1 / R12.2 / R12.6 / design.md §M13)。</summary>
    /// <remarks>
    /// <para>
    /// 持有一个开关:
    /// <list type="bullet">
    /// <item><description><see cref="InfiniteStock"/>(R12.6):"无限商店库存"主开关。
    ///     启用后 ShopModule 在 1Hz tick 中遍历 <c>SaveData.m_npcDic</c> 全部 NPC 的
    ///     <c>m_shopItemDic</c> 字典,值 &lt; 99 则写回 99,每帧分批 20 个 NPC。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// 字段定位失败(NPC 没有 m_shopItemDic 字段、或字段类型不是 IDictionary)按 R18.8 处理:
    /// 模块缓存"已确认缺失"标志,后续 tick 永久 skip,不影响游戏。
    /// </para>
    /// </remarks>
    /// <summary>养成场景小游戏配置(R18 / design.md §M17)。</summary>
    /// <remarks>
    /// <para>
    /// 持有 6 个开关:
    /// <list type="bullet">
    /// <item><description><see cref="LianDanBestQuality"/>(R18.1):炼丹小游戏写"最高品质"。</description></item>
    /// <item><description><see cref="DaZaoBestQuality"/>(R18.2):锻造小游戏写"最高品质"。</description></item>
    /// <item><description><see cref="EatNoCost"/>(R18.3):吃东西不消耗物品(订阅事件失败回退 m_itemDic diff)。</description></item>
    /// <item><description><see cref="XiuLianFinish"/>(R18.4):修炼小游戏直接完成。</description></item>
    /// <item><description><see cref="ChessAutoWin"/>(R18.5):棋类游戏自动胜利。</description></item>
    /// <item><description><see cref="FishHuntMaxReward"/>(R18.6):钓鱼/打猎窗口结算最大奖励。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// 任一字段定位失败时(R18.8),MinigameModule 会把对应开关自动置回 false 并 toast 提示;
    /// 字段值由模块自身维护"已应用"运行期状态,不进入 schema。
    /// </para>
    /// </remarks>
    public sealed class MinigameConfig
    {
        /// <summary>炼丹最高品质(R18.1)。默认 false。</summary>
        public bool LianDanBestQuality { get; set; }

        /// <summary>锻造最高品质(R18.2)。默认 false。</summary>
        public bool DaZaoBestQuality { get; set; }

        /// <summary>吃东西不消耗物品(R18.3)。默认 false。</summary>
        public bool EatNoCost { get; set; }

        /// <summary>修炼直接出师(R18.4)。默认 false。</summary>
        public bool XiuLianFinish { get; set; }

        /// <summary>棋类游戏自动胜利(R18.5)。默认 false。</summary>
        public bool ChessAutoWin { get; set; }

        /// <summary>钓鱼/打猎结算最大奖励(R18.6)。默认 false。</summary>
        public bool FishHuntMaxReward { get; set; }

        /// <summary>深拷贝。</summary>
        public MinigameConfig Clone()
        {
            return new MinigameConfig
            {
                LianDanBestQuality = LianDanBestQuality,
                DaZaoBestQuality = DaZaoBestQuality,
                EatNoCost = EatNoCost,
                XiuLianFinish = XiuLianFinish,
                ChessAutoWin = ChessAutoWin,
                FishHuntMaxReward = FishHuntMaxReward,
            };
        }
    }

    /// <summary>商店模块配置(R12.1 / R12.2 / R12.6 / design.md §M13)。</summary>
    /// <remarks>
    /// <para>
    /// 持有一个开关:
    /// <list type="bullet">
    /// <item><description><see cref="InfiniteStock"/>(R12.6):"无限商店库存"主开关。
    ///     启用后 ShopModule 在 1Hz tick 中遍历 <c>SaveData.m_npcDic</c> 全部 NPC 的
    ///     <c>m_shopItemDic</c> 字典,值 &lt; 99 则写回 99,每帧分批 20 个 NPC。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// 字段定位失败(NPC 没有 m_shopItemDic 字段、或字段类型不是 IDictionary)按 R18.8 处理:
    /// 模块缓存"已确认缺失"标志,后续 tick 永久 skip,不影响游戏。
    /// </para>
    /// </remarks>
    public sealed class ShopConfig
    {
        /// <summary>无限商店库存开关(R12.6)。默认 false。</summary>
        public bool InfiniteStock { get; set; }

        /// <summary>深拷贝。</summary>
        public ShopConfig Clone()
        {
            return new ShopConfig
            {
                InfiniteStock = InfiniteStock,
            };
        }
    }

    /// <summary>热键 + 快捷条配置。</summary>
    public sealed class HotkeyProfileConfig
    {
        /// <summary>功能 ID → 按键映射列表。</summary>
        public List<HotkeyActionConfig> Actions { get; set; } = new List<HotkeyActionConfig>();

        /// <summary>战斗快捷条 1..12 槽位映射。</summary>
        public List<QuickBarSlotConfig> QuickBar { get; set; } = new List<QuickBarSlotConfig>();

        /// <summary>当前激活的热键方案名（默认 / 战斗向 / 日常向，R22.4）。</summary>
        public string ActiveScheme { get; set; } = "default";

        /// <summary>深拷贝。</summary>
        public HotkeyProfileConfig Clone()
        {
            var copy = new HotkeyProfileConfig { ActiveScheme = ActiveScheme };
            if (Actions != null)
                foreach (var a in Actions) copy.Actions.Add(a?.Clone());
            if (QuickBar != null)
                foreach (var s in QuickBar) copy.QuickBar.Add(s?.Clone());
            return copy;
        }
    }

    /// <summary>单条热键动作映射。</summary>
    public sealed class HotkeyActionConfig
    {
        /// <summary>动作 ID，例如 <c>player.toggleLockHp</c> / <c>global.emergencyDisable</c>。</summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>主键名（UnityEngine.KeyCode 字符串形式，如 <c>F1</c> / <c>Home</c>）。</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>修饰键，组合用 <c>|</c> 拼接：<c>None</c> / <c>Shift</c> / <c>Ctrl</c> / <c>Alt</c>。</summary>
        public string Modifiers { get; set; } = "None";

        /// <summary>深拷贝。</summary>
        public HotkeyActionConfig Clone()
        {
            return new HotkeyActionConfig { Id = Id, Key = Key, Modifiers = Modifiers };
        }
    }

    /// <summary>战斗快捷条单个槽位。槽位 1..10 对应 Alpha1..Alpha0；11=Minus；12=Equals。</summary>
    public sealed class QuickBarSlotConfig
    {
        /// <summary>槽位编号，<see cref="CheatConfig.QuickBarMinSlot"/>..<see cref="CheatConfig.QuickBarMaxSlot"/>。</summary>
        public int Slot { get; set; }

        /// <summary>绑定的动作 ID。</summary>
        public string ActionId { get; set; } = string.Empty;

        /// <summary>深拷贝。</summary>
        public QuickBarSlotConfig Clone()
        {
            return new QuickBarSlotConfig { Slot = Slot, ActionId = ActionId };
        }
    }

    /// <summary>地图坐标书签（R14.8）。</summary>
    public sealed class MapBookmark
    {
        /// <summary>书签显示名。</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>场景枚举名（SceneEnum）。</summary>
        public string Scene { get; set; } = string.Empty;

        /// <summary>X 坐标。</summary>
        public float X { get; set; }

        /// <summary>Y 坐标。</summary>
        public float Y { get; set; }

        /// <summary>备注。</summary>
        public string Description { get; set; } = string.Empty;

        /// <summary>深拷贝。</summary>
        public MapBookmark Clone()
        {
            return new MapBookmark
            {
                Name = Name,
                Scene = Scene,
                X = X,
                Y = Y,
                Description = Description
            };
        }
    }

    /// <summary>反射控制台快捷路径（R20.7）。</summary>
    /// <remarks>
    /// <para>
    /// 一条快捷路径由 <see cref="Name"/> / <see cref="Path"/> / <see cref="Kind"/> 三元组定义。
    /// 用户在 UI 上选中之后,模块按 <see cref="Kind"/> 决定如何使用 <see cref="Path"/>:
    /// </para>
    /// <list type="bullet">
    /// <item><description><c>read</c>(默认):一键 <c>read</c> op 读取最新值。</description></item>
    /// <item><description><c>write</c>:回填到 write 表单,等用户填新值后下发 <c>write</c> op。</description></item>
    /// <item><description><c>dump</c>:对该路径调 <c>dump</c> op 展开嵌套对象。</description></item>
    /// <item><description><c>event-trigger</c>:把 <see cref="Path"/> 视为 EventEnum 名,直接触发 <c>event-trigger</c> op。</description></item>
    /// </list>
    /// <para>
    /// 老版本配置文件中没有 kind 字段时,<see cref="ConfigSerializer"/> 会回填默认值 <c>read</c>,
    /// 与升级前的"快捷只读"行为完全一致。
    /// </para>
    /// </remarks>
    public sealed class ReflectionShortcut
    {
        /// <summary>kind 字段默认值:<c>read</c>。</summary>
        public const string DefaultKind = "read";

        /// <summary>显示名。</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>路径表达式,例如 <c>SaveManager.Instance.m_saveData.m_hp</c>。</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>快捷类型:<c>read</c> / <c>write</c> / <c>dump</c> / <c>event-trigger</c>。</summary>
        public string Kind { get; set; } = DefaultKind;

        /// <summary>深拷贝。</summary>
        public ReflectionShortcut Clone()
        {
            return new ReflectionShortcut { Name = Name, Path = Path, Kind = Kind };
        }
    }

    /// <summary>
    /// schema 校验结果。<see cref="IsValid"/> 仅在 <see cref="Errors"/> 为空时返回 <c>true</c>。
    /// </summary>
    public sealed class ConfigValidationResult
    {
        private readonly List<string> _errors = new List<string>();

        /// <summary>校验通过。</summary>
        public bool IsValid => _errors.Count == 0;

        /// <summary>错误信息列表（顺序与添加顺序一致）。</summary>
        public IReadOnlyList<string> Errors => _errors;

        /// <summary>追加一条错误信息。</summary>
        public void AddError(string message)
        {
            if (!string.IsNullOrEmpty(message)) _errors.Add(message);
        }
    }
}
