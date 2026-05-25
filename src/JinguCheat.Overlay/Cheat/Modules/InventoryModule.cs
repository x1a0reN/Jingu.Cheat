using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 物品 / 背包模块 <c>inventory</c>。详见 design.md §M4 与 requirements.md R5.1–R5.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>：
    /// <list type="bullet">
    /// <item><description><c>search</c>(R5.1 / R5.7)：复用 <see cref="DBLoadCatalog.ItemEntries"/> 做线性筛选，
    ///     支持名称关键字 / 品质区间 / 主类型 / 子类型 / 仅持有 / 仅未持有 / 按品质排序 / 按类型分组，
    ///     单次返回上限 500 条。</description></item>
    /// <item><description><c>give</c>(R5.2)：args.itemId + args.count(默认 1) → <c>SaveData.ChangeItem(id, count, true)</c>。</description></item>
    /// <item><description><c>give-all</c>(R5.3)：args.maxCount(默认 <see cref="InventoryConfig.GiveAllLimit"/>) →
    ///     遍历 <see cref="DBLoadCatalog.ItemEntries"/> 全表，BatchOperationRunner 默认每帧 50 个分批执行。</description></item>
    /// <item><description><c>clear-bag</c>(R5.4)：操作前自动备份存档；保留 <see cref="InventoryConfig.PreservedTypes"/>
    ///     与货币白名单(<see cref="ProfileConfig.CurrencyIds"/>)中的物品；其它物品调 <c>ChangeItem(id, -count, false)</c>。</description></item>
    /// <item><description><c>infinite-use-toggle</c>(R5.5)：仅切换 ConfigStore.Inventory.InfiniteUse；
    ///     真正的"回填"逻辑在 <see cref="OnTick"/> 内执行(默认 200ms / 每 tick 内做 diff)。</description></item>
    /// <item><description><c>mark-all-collected</c>(R5.6)：优先写 <c>SaveData.m_collectionDic</c>；
    ///     若字段缺失则回退到 <c>GlobalData.GotItem(id)</c>；两条路径都不可用时返回 BAD_REQUEST + 写日志。</description></item>
    /// <item><description><c>lookup-source</c>(R5.8)：args.itemId → 在 <see cref="DBLoadCatalog.ItemEntries"/> 找该 id，
    ///     返回 description + 在 <c>DBLoad.Reward</c> / <c>DBLoad.Npc</c> 等表里的引用列表(简化实现：仅返回 description / type / type2 / quality)。</description></item>
    /// <item><description><c>set-view-mode</c>(R5.7)：args.sortByQuality / groupByType / onlyOwned / onlyMissing
    ///     全部写到 <see cref="InventoryConfig"/>，过滤在 search 阶段做。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>Tick 节流</b>：默认 200ms。Tick 内部先看 <c>cfg.InfiniteUse</c>，关闭时整个 tick 是 no-op，零开销。
    /// 开启时优先订阅 <c>EventManager.UseItem</c> 事件(失败设 <see cref="_eventSubscribeFailed"/> = true，
    /// 永久回退到字典 diff)；diff 路径维护 <see cref="_lastItemSnapshot"/>，发现 count 减少时立刻
    /// <c>ChangeItem(id, delta, false)</c> 把消耗回填。
    /// </para>
    /// <para>
    /// <b>SaveData == null 静默</b>：所有 op handler 与 OnTick 入口都先看 <c>Ctx.Save.IsReady</c>，
    /// 不可用时直接返回 / SESSION_FORBIDDEN，既不抛异常也不写日志(R2.9 同款语义)。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>：<see cref="ReadOnlyIn"/> 包含 Combat，UI 把按钮置灰；
    /// 模块本身不做战斗判定，写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// </remarks>
    public sealed class InventoryModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id，用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "inventory";

        /// <summary>默认 Tick 间隔(毫秒)。InfiniteUse 启用时每 200ms 做一次字典 diff。</summary>
        public const int InfiniteUseTickIntervalMs = 200;

        /// <summary><c>search</c> 单次返回的最大条数(R5.1)。</summary>
        public const int SearchResultCap = 500;

        /// <summary>SaveBackup 子目录名(GameRoot 之下)，与 SaveManagerWrapperModule.BackupSubDir 一致。</summary>
        public const string BackupSubDir = "JinguCheat/SaveBackup";

        /// <summary>给单条物品的默认数量(R5.2 args.count 缺省值)。</summary>
        public const int DefaultGiveCount = 1;

        /// <summary>"give" op 的 count 钳制下限(R5.2 / tasks.md 10.3)。</summary>
        public const int GiveCountMin = 1;

        /// <summary>"give" op 的 count 钳制上限(R5.2 / tasks.md 10.3)。</summary>
        public const int GiveCountMax = 9999;

        /// <summary>"give-all" 单条物品的默认份数(R5.3 / tasks.md 10.3)。</summary>
        public const int DefaultGiveAllCountPerItem = 99;

        // ---- 测试钩子(internal) -------------------------------------------

        /// <summary>提供 GameRoot 路径的钩子；默认走 <see cref="Bootstrap.PluginPaths.GameRoot"/>。</summary>
        internal Func<string> GameRootProvider { get; set; } = () =>
        {
            try { return Bootstrap.PluginPaths.GameRoot; }
            catch { return null; }
        };

        /// <summary>当前时间戳提供器，用于 clear-bag 备份文件名的可预测时间戳。</summary>
        internal Func<DateTime> NowProvider { get; set; } = () => DateTime.Now;

        /// <summary>
        /// EventManager 类型名(用于 UseItem 事件订阅；测试可注入 fake)。
        /// 默认走游戏内 <c>EventManager</c>。
        /// </summary>
        internal string EventManagerTypeName { get; set; } = "EventManager";

        /// <summary>
        /// EventEnum 类型名，用于解析 <c>UseItem</c> 成员到底层枚举值。
        /// </summary>
        internal string EventEnumTypeName { get; set; } = "EventEnum";

        /// <summary>
        /// UseItem 事件成员名候选；按顺序解析，第一个存在的视为有效订阅目标。
        /// </summary>
        internal string[] UseItemEventCandidates { get; set; } = new[] { "UseItem", "ItemUse", "ItemConsume" };

        // ---- 私有状态 -----------------------------------------------------

        /// <summary>
        /// InfiniteUse 启用时的"上一帧物品快照"，key = ItemId，value = 数量。
        /// 每次 Tick diff 之后整体替换为当前帧快照。
        /// </summary>
        private readonly Dictionary<int, int> _lastItemSnapshot = new Dictionary<int, int>();

        /// <summary>
        /// 标记事件订阅是否曾经失败 —— 一旦失败永久回退到 diff 路径，避免每 tick 重新尝试。
        /// 用 nullable bool：null 表示尚未尝试；true 表示失败；false 表示成功且已订阅。
        /// </summary>
        private bool? _eventSubscribed;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "物品 / 背包";

        /// <summary>
        /// AvailableIn = Field ∪ Minigame。Boot/Menu/Combat 不在可写集。
        /// 与 design.md §5 22-module 表 inventory 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field | SessionMask.Minigame;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => InfiniteUseTickIntervalMs;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_itemDic",
            "SaveData.ChangeItem(3)",
            "DBLoad.Item",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "search": return HandleSearch(req);
                case "give": return HandleGive(req);
                case "give-all": return HandleGiveAll(req);
                case "clear-bag": return HandleClearBag(req);
                case "infinite-use-toggle": return HandleInfiniteUseToggle(req);
                case "mark-all-collected": return HandleMarkAllCollected();
                case "lookup-source": return HandleLookupSource(req);
                case "set-view-mode": return HandleSetViewMode(req);
                case "get-state": return BuildGetStateResponseFromSnapshot();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- OnRegister:首次构建索引 -------------------------------------

        /// <summary>
        /// 注入依赖之后构建 <see cref="DBLoadCatalog.ItemEntries"/> 索引(仅在表已就绪时生效)，
        /// 没有就绪也不抛异常，由 <see cref="HandleSearch"/> 兜底懒构建。
        /// </summary>
        protected override void OnRegisterCore()
        {
            if (Ctx?.Catalog == null) return;
            try
            {
                Ctx.Catalog.BuildItemSearchIndex();
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".OnRegisterCore BuildItemSearchIndex", ex);
            }
        }

        // ============================================================
        // op: search (R5.1 / R5.7)
        // ============================================================

        private CheatResponse HandleSearch(CheatRequest req)
        {
            // search 不依赖 SaveData：未读档时也允许查 catalog(返回 owned=0)，
            // 但 owned 字段需要存档才有意义,所以读不到就回退 0。
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }

            // catalog.ItemEntries 默认空数组；如果 OnRegisterCore 没机会跑或者
            // 反射在 OnRegister 时还没就绪,这里再尝试懒构建一次。
            var entries = catalog.ItemEntries;
            if (entries == null || entries.Count == 0)
            {
                catalog.BuildItemSearchIndex();
                entries = catalog.ItemEntries;
            }

            var cfg = GetInventoryConfig();
            // 读 owned 数量字典(SaveData 不可用时返回 null)
            IDictionary itemDic = null;
            try { itemDic = Ctx?.Save?.ItemDic; }
            catch { itemDic = null; }

            // ---- 解析过滤参数 -----------------------------------------
            // args.query：名称模糊关键字(空串视为不限)
            // args.qualityMin / qualityMax：闭区间，缺失视为不限
            // args.type / args.type2：精确匹配，缺失视为不限
            // args.limit：返回上限,默认 500
            string query = req.GetString("query", string.Empty)?.ToLowerInvariant();
            int? qualityMin = TryReadInt(req, "qualityMin");
            int? qualityMax = TryReadInt(req, "qualityMax");
            int? typeFilter = TryReadInt(req, "type");
            int? type2Filter = TryReadInt(req, "type2");
            int limit = req.GetInt("limit", SearchResultCap);
            if (limit <= 0 || limit > SearchResultCap) limit = SearchResultCap;

            // 视图开关：先看 args(允许临时覆盖),再看 cfg
            bool sortByQuality = req.Args != null && req.Args.ContainsKey("sortByQuality")
                ? req.GetBool("sortByQuality")
                : (cfg?.SortByQuality ?? false);
            bool groupByType = req.Args != null && req.Args.ContainsKey("groupByType")
                ? req.GetBool("groupByType")
                : (cfg?.GroupByType ?? false);
            bool onlyOwned = req.Args != null && req.Args.ContainsKey("onlyOwned")
                ? req.GetBool("onlyOwned")
                : (cfg?.OnlyOwned ?? false);
            bool onlyMissing = req.Args != null && req.Args.ContainsKey("onlyMissing")
                ? req.GetBool("onlyMissing")
                : (cfg?.OnlyMissing ?? false);

            // ---- 一次扫表 + 过滤 ---------------------------------------
            var matches = new List<ItemSearchEntry>();
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (!string.IsNullOrEmpty(query) && e.LowerName.IndexOf(query, StringComparison.Ordinal) < 0)
                    continue;
                if (qualityMin.HasValue && e.Quality < qualityMin.Value) continue;
                if (qualityMax.HasValue && e.Quality > qualityMax.Value) continue;
                if (typeFilter.HasValue && e.Type != typeFilter.Value) continue;
                if (type2Filter.HasValue && e.Type2 != type2Filter.Value) continue;

                int owned = ReadOwned(itemDic, e.Id);
                if (onlyOwned && owned <= 0) continue;
                if (onlyMissing && owned > 0) continue;

                matches.Add(e);
            }

            // ---- 排序 / 分组(仅影响输出顺序) ------------------------
            // groupByType 优先：先按 Type 分组,再在组内按品质 / id 排序;否则只按 quality / id。
            // 选择稳定排序：用 List<T>.Sort 自定义 Comparer。
            int total = matches.Count;
            matches.Sort((a, b) =>
            {
                if (groupByType)
                {
                    int t = a.Type.CompareTo(b.Type);
                    if (t != 0) return t;
                }
                if (sortByQuality)
                {
                    // 高品质在前
                    int q = b.Quality.CompareTo(a.Quality);
                    if (q != 0) return q;
                }
                return a.Id.CompareTo(b.Id);
            });

            // ---- 截断到 limit ----------------------------------------
            int returnedCount = matches.Count > limit ? limit : matches.Count;
            var items = new List<object>(returnedCount);
            for (int i = 0; i < returnedCount; i++)
            {
                var e = matches[i];
                int owned = ReadOwned(itemDic, e.Id);
                items.Add(new Dictionary<string, object>
                {
                    { "id", (long)e.Id },
                    { "name", e.Name },
                    { "quality", (long)e.Quality },
                    { "type", (long)e.Type },
                    { "type2", (long)e.Type2 },
                    { "owned", (long)owned },
                });
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "items", items },
                { "total", (long)total },
                { "truncated", total > returnedCount },
            });
        }

        // ============================================================
        // op: give (R5.2)
        // ============================================================

        private CheatResponse HandleGive(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("itemId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 itemId");
            }
            int id = req.GetInt("itemId");
            int rawCount = req.Args.ContainsKey("count") ? req.GetInt("count") : DefaultGiveCount;

            // R5.2 / tasks.md 10.3: 钳制 count 到 [1, 9999]。负数 / 零都视为非法,统一抬到下限。
            // 这与 R5.2 原文"负值走扣减"语义不同 —— tasks.md 10.3 的实现要求是 give 仅做"加",
            // 扣减由 clear-bag 之类的专用 op 负责;这里以 tasks.md 为准。
            int count = rawCount;
            if (count < GiveCountMin) count = GiveCountMin;
            if (count > GiveCountMax) count = GiveCountMax;

            try { save.ChangeItem(id, count, true); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "itemId", (long)id },
                { "delta", (long)count },
                { "clamped", count != rawCount },
            });
        }

        // ============================================================
        // op: give-all (R5.3) — BatchOperation
        // ============================================================

        private CheatResponse HandleGiveAll(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (Ctx?.Batch == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "BatchOperationRunner 不可用");
            }
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }

            var entries = catalog.ItemEntries;
            if (entries == null || entries.Count == 0)
            {
                catalog.BuildItemSearchIndex();
                entries = catalog.ItemEntries;
            }
            if (entries == null || entries.Count == 0)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "DBLoad.Item 不可用,无法批量发放");
            }

            // 单条发放份数:args.countPerItem > 0 时优先;否则使用 ConfigStore.Inventory.GiveAllCountPerItem,
            // 兜底 <see cref="DefaultGiveAllCountPerItem"/>(99) —— tasks.md 10.3 明确规定。
            var cfg = GetInventoryConfig();
            int countPerItem = req.Args != null && req.Args.ContainsKey("countPerItem")
                ? req.GetInt("countPerItem")
                : (cfg?.GiveAllCountPerItem ?? DefaultGiveAllCountPerItem);
            if (countPerItem < GiveCountMin) countPerItem = GiveCountMin;
            if (countPerItem > GiveCountMax) countPerItem = GiveCountMax;

            // 锚定一份 id 列表;BatchOperation 在分帧推进时使用稳定快照,避免迭代过程中
            // catalog 索引被重建。
            var ids = new List<int>(entries.Count);
            for (int i = 0; i < entries.Count; i++) ids.Add(entries[i].Id);

            string batchId = "inventory-give-all-" + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "发放全部物品",
                steps: GiveAllSteps(ids, countPerItem),
                total: ids.Count);
            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// give-all 的 step 迭代器:每次 yield 推进一个 id,
        /// 直接 <c>ChangeItem(id, countPerItem, false)</c> 增加 N 份,不与现有持有量 diff。
        /// 这是 tasks.md 10.3 明确的"每个物品发放 N 份"语义,有别于历史的"按上限补差"。
        /// </summary>
        private IEnumerator<int> GiveAllSteps(List<int> ids, int countPerItem)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];

                var save = Ctx?.Save;
                if (save != null && save.IsReady && countPerItem > 0)
                {
                    try { save.ChangeItem(id, countPerItem, false); }
                    catch (Exception ex)
                    {
                        // 单条失败不中止整批,与 TeamModule.recruit-all 语义一致
                        Ctx?.Log?.Exception(ModuleId + ".give-all id=" + id, ex);
                    }
                }
                yield return id;
            }
        }

        // ============================================================
        // op: clear-bag (R5.4) — 自动备份 + 保留白名单
        // ============================================================

        private CheatResponse HandleClearBag(CheatRequest req)
        {
            // 二次确认(args.confirm = true)是 UI 端的事;后端默认 confirm 必须为 true,避免误操作。
            if (!req.GetBool("confirm"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "confirm 必须为 true");
            }
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var dic = save.ItemDic;
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_itemDic 不可用");
            }

            // ---- 1) 自动备份(R5.4) ---------------------------------
            string srcPath = ReadCurrentSavePath();
            string backupPath = null;
            if (!string.IsNullOrEmpty(srcPath))
            {
                var backup = TryBackupFile(srcPath, "clear-bag");
                if (backup.Ok)
                {
                    backupPath = backup.BackupPath;
                    Ctx?.Log?.Info(ModuleId + " clear-bag 已备份存档 → " + backupPath);
                }
                else
                {
                    Ctx?.Events?.PushToast(
                        "清空背包前自动备份失败:" + backup.Error,
                        ToastLevel.Warning);
                    Ctx?.Log?.Warning(ModuleId + " clear-bag 备份失败:" + backup.Error);
                }
            }

            // ---- 2) 收集白名单 -----------------------------------------
            // PreservedTypes:按 ItemType 主类型保留,需要 catalog.ItemEntries 给 type 信息。
            // CurrencyIds:直接按 itemId 保留(R12.3 货币 ID 列表)。
            var cfg = GetInventoryConfig();
            var preservedTypes = cfg?.PreservedTypes ?? new List<int>();
            var profile = GetCurrentProfile();
            var currencyIds = profile?.CurrencyIds ?? new List<int>();
            var preservedTypeSet = new HashSet<int>(preservedTypes);
            var preservedIdSet = new HashSet<int>(currencyIds);

            // ItemEntries 给我们 id → type 的映射;catalog 不可用时 type 一律视为 0,
            // PreservedTypes 自然不命中,仅 CurrencyIds 生效。
            var entries = Ctx?.Catalog?.ItemEntries;
            var idToType = new Dictionary<int, int>();
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++) idToType[entries[i].Id] = entries[i].Type;
            }

            // ---- 3) 物化 key 列表后逐项扣减 ----------------------------
            // 直接遍历 dic 时调 ChangeItem 会改 dic.Count,引发 InvalidOperationException;
            // 先复制 (id, count) 元组到 list 再处理。
            var ops = new List<(int id, int count)>();
            foreach (DictionaryEntry e in dic)
            {
                if (!(e.Key is int id)) continue;
                int count = 0;
                if (e.Value is int c) count = c;
                else if (e.Value != null)
                {
                    try { count = Convert.ToInt32(e.Value, CultureInfo.InvariantCulture); }
                    catch { count = 0; }
                }
                if (count <= 0) continue;

                // 白名单跳过
                if (preservedIdSet.Contains(id)) continue;
                if (idToType.TryGetValue(id, out int type) && preservedTypeSet.Contains(type)) continue;

                ops.Add((id, count));
            }

            int cleared = 0;
            int failed = 0;
            for (int i = 0; i < ops.Count; i++)
            {
                var (id, count) = ops[i];
                try
                {
                    save.ChangeItem(id, -count, false);
                    cleared++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".clear-bag id=" + id, ex);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "cleared", (long)cleared },
                { "failed", (long)failed },
                { "preserved", (long)(dic.Count - ops.Count) },
                { "backup", backupPath },
            });
        }

        // ============================================================
        // op: infinite-use-toggle (R5.5)
        // ============================================================

        private CheatResponse HandleInfiniteUseToggle(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetInventoryConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            bool enabled = req.GetBool("enabled");
            cfg.InfiniteUse = enabled;
            Ctx?.Config?.MarkDirty();

            // 关闭时清掉快照,下次再开启相当于重新开始 diff(避免老快照对比新存档)。
            if (!enabled)
            {
                lock (_lastItemSnapshot) _lastItemSnapshot.Clear();
                _eventSubscribed = null;
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "infiniteUse", enabled },
            });
        }

        // ============================================================
        // op: mark-all-collected (R5.6)
        // ============================================================

        private CheatResponse HandleMarkAllCollected()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }

            var entries = catalog.ItemEntries;
            if (entries == null || entries.Count == 0)
            {
                catalog.BuildItemSearchIndex();
                entries = catalog.ItemEntries;
            }
            if (entries == null || entries.Count == 0)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "DBLoad.Item 不可用");
            }

            // 优先 SaveData.m_collectionDic / SaveData.m_itemGotHash;
            // 缺失则回退到 GlobalData.GotItem(id)。两条都不可用 → BAD_REQUEST。
            var sd = save.SaveDataObj;
            object collectionTarget = TryReadObject(sd, "m_collectionDic")
                                       ?? TryReadObject(sd, "m_itemGotHash");
            string strategy;
            int written = 0;
            int failed = 0;

            if (collectionTarget is IDictionary collDic)
            {
                strategy = "SaveData.m_collectionDic";
                for (int i = 0; i < entries.Count; i++)
                {
                    int id = entries[i].Id;
                    try
                    {
                        // 不区分 value 类型:已存在覆盖为 1,否则插入(true / 1 兼容 bool/int 字典)。
                        // 实际游戏类型可能是 Dictionary<int, ItemCollectInfo>,这里写 1 仅在
                        // value 类型为 int / object 时成功;失败计入 failed。
                        collDic[id] = 1;
                        written++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Ctx?.Log?.Exception(ModuleId + ".mark-all-collected dic id=" + id, ex);
                    }
                }
            }
            else if (collectionTarget is IEnumerable collSet)
            {
                strategy = "SaveData.m_itemGotHash";
                // HashSet<int> 不实现 IList,但实现 IEnumerable;通过反射调 Add(int) 写入。
                var addMethod = collectionTarget.GetType().GetMethod("Add",
                    BindingFlags.Public | BindingFlags.Instance);
                if (addMethod == null)
                {
                    return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                        "m_itemGotHash 上找不到 Add 方法");
                }
                for (int i = 0; i < entries.Count; i++)
                {
                    int id = entries[i].Id;
                    try
                    {
                        addMethod.Invoke(collectionTarget, new object[] { id });
                        written++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Ctx?.Log?.Exception(ModuleId + ".mark-all-collected hash id=" + id, ex);
                    }
                }
            }
            else if (TryInvokeGotItem(save, entries, out int wroteByApi, out int failedByApi))
            {
                strategy = "GlobalData.GotItem";
                written = wroteByApi;
                failed = failedByApi;
            }
            else
            {
                Ctx?.Log?.Warning(
                    ModuleId + ".mark-all-collected: m_collectionDic / m_itemGotHash / GlobalData.GotItem 全部不可用,降级失败");
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "存档侧未找到 m_collectionDic / m_itemGotHash / GotItem,无法标记图鉴");
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "strategy", strategy },
                { "written", (long)written },
                { "failed", (long)failed },
            });
        }

        // ============================================================
        // op: lookup-source (R5.8)
        // ============================================================

        private CheatResponse HandleLookupSource(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("itemId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 itemId");
            }
            int id = req.GetInt("itemId");
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }
            var entries = catalog.ItemEntries;
            if (entries == null || entries.Count == 0)
            {
                catalog.BuildItemSearchIndex();
                entries = catalog.ItemEntries;
            }
            ItemSearchEntry hit = null;
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    if (entries[i].Id == id) { hit = entries[i]; break; }
                }
            }
            if (hit == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "物品 ID 不存在: " + id);
            }

            // R5.8 设想"在 DBLoad.Reward / DBLoad.Npc 等表中找引用列表"。
            // 当前最小实现:仅返回当前 entry 的描述与类型信息;后续若 catalog 提供 reverse index
            // 再扩展 sources 字段。这是合理降级——UI 也可以接受"暂只显示描述"。
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "id", (long)hit.Id },
                { "name", hit.Name },
                { "quality", (long)hit.Quality },
                { "type", (long)hit.Type },
                { "type2", (long)hit.Type2 },
                { "description", hit.Description },
                { "sources", new List<object>() },
            });
        }

        // ============================================================
        // op: set-view-mode (R5.7)
        // ============================================================

        private CheatResponse HandleSetViewMode(CheatRequest req)
        {
            var cfg = GetInventoryConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            // 缺省字段保持原值,允许部分更新。
            if (req.Args != null)
            {
                if (req.Args.ContainsKey("sortByQuality")) cfg.SortByQuality = req.GetBool("sortByQuality");
                if (req.Args.ContainsKey("groupByType")) cfg.GroupByType = req.GetBool("groupByType");
                if (req.Args.ContainsKey("onlyOwned")) cfg.OnlyOwned = req.GetBool("onlyOwned");
                if (req.Args.ContainsKey("onlyMissing")) cfg.OnlyMissing = req.GetBool("onlyMissing");
            }
            // R5.7 没有强约束 onlyOwned 与 onlyMissing 互斥,但常识上同时为 true 等于"无结果"。
            // 这里不强制互斥;UI 端可以选择单选,这样后端实现更简单。
            Ctx?.Config?.MarkDirty();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "sortByQuality", cfg.SortByQuality },
                { "groupByType", cfg.GroupByType },
                { "onlyOwned", cfg.OnlyOwned },
                { "onlyMissing", cfg.OnlyMissing },
            });
        }

        // ============================================================
        // Tick: InfiniteUse 字典 diff 回填 (R5.5)
        // ============================================================

        /// <summary>
        /// InfiniteUse 启用时,先尝试订阅 <c>EventManager.UseItem</c> 事件;失败回退到字典 diff。
        /// </summary>
        protected override void OnTick(long nowMs)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return; // R2.9 同款静默

            var cfg = GetInventoryConfig();
            if (cfg == null || !cfg.InfiniteUse)
            {
                // 关闭状态下,如果上次有快照,清掉避免下次开启时把"老快照"当基线。
                if (_lastItemSnapshot.Count > 0)
                {
                    lock (_lastItemSnapshot) _lastItemSnapshot.Clear();
                }
                return;
            }

            var dic = save.ItemDic;
            if (dic == null) return;

            // ---- 优先订阅 EventManager.UseItem(可选) -------------------
            // 当前阶段:游戏侧事件订阅依赖反射 + 委托加法,实现复杂度较高;
            // 默认走 fallback diff 路径。如果将来 EventManagerProxy 提供
            // "Subscribe(enumName, Action<object[]>)" API,这里再补订阅逻辑。
            // TrySubscribeUseItem 把 _eventSubscribed 置为 true/false 防止重复尝试。
            if (_eventSubscribed == null)
            {
                _eventSubscribed = TrySubscribeUseItem();
            }

            // 已订阅则不需要 diff;事件回调自己回填。
            if (_eventSubscribed == true) return;

            // ---- Fallback: 字典 diff -----------------------------------
            // 1) 先把"上一帧 vs 这一帧"减少的 (id, delta) 收集起来
            //    单次 tick 的 dic.Count 通常 < 200,O(N) 扫两次成本可忽略。
            // 2) 物化 (id, delta) 列表后再调 ChangeItem,避免在迭代 dic 期间触发集合修改。
            var refunds = new List<(int id, int delta)>();
            foreach (DictionaryEntry e in dic)
            {
                if (!(e.Key is int id)) continue;
                int cur = 0;
                if (e.Value is int c) cur = c;
                else if (e.Value != null)
                {
                    try { cur = Convert.ToInt32(e.Value, CultureInfo.InvariantCulture); }
                    catch { cur = 0; }
                }

                if (_lastItemSnapshot.TryGetValue(id, out int last) && cur < last)
                {
                    refunds.Add((id, last - cur));
                }
            }

            for (int i = 0; i < refunds.Count; i++)
            {
                var (id, delta) = refunds[i];
                try { save.ChangeItem(id, delta, false); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".infinite-use refund id=" + id, ex);
                }
            }

            // 3) 整体替换快照为当前帧(取 ChangeItem 之后的实际值,避免下一帧再次 refund)
            lock (_lastItemSnapshot)
            {
                _lastItemSnapshot.Clear();
                foreach (DictionaryEntry e in dic)
                {
                    if (!(e.Key is int id)) continue;
                    int cur = 0;
                    if (e.Value is int c) cur = c;
                    else if (e.Value != null)
                    {
                        try { cur = Convert.ToInt32(e.Value, CultureInfo.InvariantCulture); }
                        catch { cur = 0; }
                    }
                    _lastItemSnapshot[id] = cur;
                }
            }
        }

        /// <summary>
        /// 尝试订阅 <c>EventManager.UseItem</c> 事件。当前为最小实现:
        /// 只检查 EventEnum 与 EventManager 单例是否存在,不实际订阅(订阅需要委托加法)。
        /// 返回 false 让上层回退到 diff 路径。
        /// </summary>
        /// <remarks>
        /// 真正的事件订阅需要:
        /// 1) 在 EventManager 上反射定位 <c>UseItem</c> 对应的 <c>Action&lt;...&gt;</c> 字段;
        /// 2) 用 <see cref="Delegate.Combine"/> 把回调挂上去;
        /// 3) <see cref="OnExit"/> 时反订阅。
        /// 这套需要每次游戏更新都跟踪事件签名,目前选择保守的"永远走 diff"。
        /// </remarks>
        private bool TrySubscribeUseItem()
        {
            // 当前实现保留接口供未来扩展;直接返回 false 走 diff 路径。
            return false;
        }

        // ============================================================
        // Snapshot / Restore: ProfileManager 切换路径
        // ============================================================

        /// <inheritdoc />
        public override string Snapshot()
        {
            var cfg = GetInventoryConfig();
            if (cfg == null) return null;
            return MiniJson.Serialize(SerializeInventoryConfig(cfg));
        }

        /// <inheritdoc />
        public override void Restore(string state)
        {
            if (string.IsNullOrEmpty(state)) return;

            object root;
            try { root = MiniJson.Deserialize(state); }
            catch { return; }
            if (!(root is IDictionary<string, object> dict)) return;

            var cfg = GetInventoryConfig();
            if (cfg == null) return;
            DeserializeInventoryConfig(cfg, dict);
            Ctx?.Config?.MarkDirty();
        }

        // ============================================================
        // 辅助: 配置 / SaveData / 备份
        // ============================================================

        /// <summary>
        /// 取当前激活 profile 的 InventoryConfig;ConfigStore / Profiles 不可用时返回 null。
        /// 必要时初始化 <see cref="ProfileConfig.Modules"/> 与 <see cref="ModuleConfigs.Inventory"/>。
        /// </summary>
        private InventoryConfig GetInventoryConfig()
        {
            var profile = GetCurrentProfile();
            if (profile == null) return null;
            if (profile.Modules == null) profile.Modules = new ModuleConfigs();
            if (profile.Modules.Inventory == null) profile.Modules.Inventory = new InventoryConfig();
            return profile.Modules.Inventory;
        }

        private ProfileConfig GetCurrentProfile()
        {
            var current = Ctx?.Config?.Current;
            if (current == null) return null;
            if (current.Profiles == null) return null;
            string activeName = string.IsNullOrEmpty(current.ActiveProfile)
                ? CheatConfig.DefaultProfileName
                : current.ActiveProfile;
            return current.Profiles.TryGetValue(activeName, out var p) ? p : null;
        }

        private static int ReadOwned(IDictionary itemDic, int id)
        {
            if (itemDic == null) return 0;
            try
            {
                if (!itemDic.Contains(id)) return 0;
                var raw = itemDic[id];
                if (raw is int c) return c;
                if (raw == null) return 0;
                return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }

        private static int? TryReadInt(CheatRequest req, string key)
        {
            if (req.Args == null || !req.Args.ContainsKey(key)) return null;
            // GetInt 缺失返回 0,不利于"不限"语义,这里手动判定。
            var v = req.Args[key];
            if (v == null) return null;
            switch (v)
            {
                case long l: return (int)l;
                case int i: return i;
                case double d: return (int)d;
                case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x): return x;
                default: return null;
            }
        }

        /// <summary>
        /// 通过 ReflectionCache 探测字段是否存在,存在则反射读取。
        /// 与 GameBridge.ReadField 不同:这里要的是 object 而非 default(T),
        /// 用于探测 m_collectionDic / m_itemGotHash 这类多态字段。
        /// </summary>
        private object TryReadObject(object instance, string fieldName)
        {
            if (instance == null) return null;
            try
            {
                var fi = instance.GetType().GetField(fieldName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fi == null) return null;
                return fi.GetValue(instance);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".TryReadObject " + fieldName, ex);
                return null;
            }
        }

        /// <summary>
        /// 尝试调用 <c>GlobalData.GotItem(int)</c>。GlobalData 不可用 / 方法缺失时返回 false。
        /// </summary>
        private bool TryInvokeGotItem(SaveManagerWrapper save, IReadOnlyList<ItemSearchEntry> entries,
            out int written, out int failed)
        {
            written = 0; failed = 0;
            if (save == null) return false;
            var gd = save.GlobalDataObj;
            if (gd == null) return false;
            var mi = gd.GetType().GetMethod("GotItem",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null, types: new[] { typeof(int) }, modifiers: null);
            if (mi == null) return false;

            for (int i = 0; i < entries.Count; i++)
            {
                int id = entries[i].Id;
                try
                {
                    mi.Invoke(gd, new object[] { id });
                    written++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".mark-all-collected GotItem id=" + id, ex);
                }
            }
            return true;
        }

        // ---- 备份(模块内最小实现,与 TeamModule.TryBackupFile 一致语义) -------

        internal readonly struct BackupResult
        {
            public readonly bool Ok;
            public readonly string BackupPath;
            public readonly string Error;
            private BackupResult(bool ok, string path, string error)
            {
                Ok = ok; BackupPath = path; Error = error;
            }
            public static BackupResult Success(string path) => new BackupResult(true, path, null);
            public static BackupResult Failure(string error) => new BackupResult(false, null, error);
        }

        internal BackupResult TryBackupFile(string sourcePath, string reason)
        {
            if (string.IsNullOrEmpty(sourcePath)) return BackupResult.Failure("path 为空");
            if (!File.Exists(sourcePath)) return BackupResult.Failure("文件不存在: " + sourcePath);

            string root = GameRootProvider?.Invoke();
            if (string.IsNullOrEmpty(root)) return BackupResult.Failure("无法解析 GameRoot");
            string dir = Path.Combine(root, BackupSubDir);

            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string stamp = NowProvider().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string fileName = Path.GetFileName(sourcePath) + "_" + stamp + ".bak";
                string dst = Path.Combine(dir, fileName);
                File.Copy(sourcePath, dst, overwrite: true);
                return BackupResult.Success(dst);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".TryBackupFile (" + reason + ")", ex);
                return BackupResult.Failure(ex.Message);
            }
        }

        private string ReadCurrentSavePath()
        {
            var save = Ctx?.Save;
            if (save == null) return null;
            var sd = save.SaveDataObj;
            if (sd == null) return null;
            try { return Ctx.Bridge.ReadField<string>(sd, "m_path"); }
            catch { return null; }
        }

        // ---- Snapshot 序列化辅助 ------------------------------------------

        private static IDictionary<string, object> SerializeInventoryConfig(InventoryConfig cfg)
        {
            var preserved = new List<object>();
            if (cfg.PreservedTypes != null)
                foreach (var t in cfg.PreservedTypes) preserved.Add((long)t);

            return new Dictionary<string, object>
            {
                { "infiniteUse", cfg.InfiniteUse },
                { "giveAllLimit", (long)cfg.GiveAllLimit },
                { "giveAllCountPerItem", (long)cfg.GiveAllCountPerItem },
                { "preservedTypes", preserved },
                { "sortByQuality", cfg.SortByQuality },
                { "groupByType", cfg.GroupByType },
                { "onlyOwned", cfg.OnlyOwned },
                { "onlyMissing", cfg.OnlyMissing },
            };
        }

        private static void DeserializeInventoryConfig(InventoryConfig dst, IDictionary<string, object> src)
        {
            dst.InfiniteUse = ReadBool(src, "infiniteUse", dst.InfiniteUse);
            dst.GiveAllLimit = (int)ReadLong(src, "giveAllLimit", dst.GiveAllLimit);
            dst.GiveAllCountPerItem = (int)ReadLong(src, "giveAllCountPerItem", dst.GiveAllCountPerItem);
            dst.SortByQuality = ReadBool(src, "sortByQuality", dst.SortByQuality);
            dst.GroupByType = ReadBool(src, "groupByType", dst.GroupByType);
            dst.OnlyOwned = ReadBool(src, "onlyOwned", dst.OnlyOwned);
            dst.OnlyMissing = ReadBool(src, "onlyMissing", dst.OnlyMissing);

            if (src.TryGetValue("preservedTypes", out var raw) && raw is IList<object> list)
            {
                if (dst.PreservedTypes == null) dst.PreservedTypes = new List<int>();
                dst.PreservedTypes.Clear();
                foreach (var v in list)
                {
                    switch (v)
                    {
                        case long l: dst.PreservedTypes.Add((int)l); break;
                        case int i: dst.PreservedTypes.Add(i); break;
                        case double d: dst.PreservedTypes.Add((int)d); break;
                        case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x):
                            dst.PreservedTypes.Add(x); break;
                    }
                }
            }
        }

        private static bool ReadBool(IDictionary<string, object> dict, string key, bool fallback)
        {
            if (!dict.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is bool b) return b;
            if (v is long l) return l != 0;
            if (v is double d) return Math.Abs(d) > double.Epsilon;
            if (v is string s && bool.TryParse(s, out var parsed)) return parsed;
            return fallback;
        }

        private static long ReadLong(IDictionary<string, object> dict, string key, long fallback)
        {
            if (!dict.TryGetValue(key, out var v) || v == null) return fallback;
            switch (v)
            {
                case long l: return l;
                case int i: return i;
                case double d: return (long)d;
                case string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x): return x;
                default: return fallback;
            }
        }
    }
}
