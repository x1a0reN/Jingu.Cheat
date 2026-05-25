using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;
using JinguCheat.Overlay.Cheat.Modules;
using Xunit;

// 命名空间 GameBridge 与类型 GameBridge 同名,使用别名避开 CS0426。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    // =========================================================================
    // InventoryModule 单元测试(任务 10.3, 覆盖 R5.1–R5.8)
    //
    // 设计要点:
    //   1) Fake 类型独立命名前缀 ForInv, 避免与 Player / Team 等模块共享静态 Instance 串扰。
    //   2) 同步派发器 (action => action()) 让 ChangeItem 立即写入 fake 字典。
    //   3) ConfigStore 走临时文件 + Load(), 让 Profiles[default] 就绪。
    //   4) DBLoadCatalog 通过反射 _tables 字段直接填入 fake 物品字典,
    //      OnRegisterCore 时 BuildItemSearchIndex 会真实读出 ItemSearchEntry。
    //   5) BatchOperationRunner 仅断言 Submit 后 PendingCount + 1, 不驱动 Tick 推进。
    // =========================================================================

    /// <summary>模拟 SaveManager 单例。</summary>
    public sealed class FakeSaveManagerForInv
    {
        public static FakeSaveManagerForInv Instance;
        public FakeSaveDataForInv m_saveData;
        public FakeGlobalDataForInv m_globalData;
    }

    /// <summary>模拟 SaveData。字段名严格对齐 design.md。</summary>
    public sealed class FakeSaveDataForInv
    {
        public string m_path;

        // 物品字典: key=ItemId, value=数量
        public Dictionary<int, int> m_itemDic = new Dictionary<int, int>();

        // 图鉴集合(mark-all-collected 优先目标)。
        // 不预先创建实例 —— 单条测试通过赋值切换路径(dic / hash / null)。
        public IDictionary m_collectionDic;
        public IEnumerable m_itemGotHash;

        // ChangeItem 调用记录 + 实际改字典(模拟游戏行为)。
        public List<(int id, int delta, bool show)> ChangeItemCalls = new List<(int, int, bool)>();

        public void ChangeItem(int id, int delta, bool show)
        {
            ChangeItemCalls.Add((id, delta, show));
            if (!m_itemDic.ContainsKey(id)) m_itemDic[id] = 0;
            m_itemDic[id] = Math.Max(0, m_itemDic[id] + delta);
        }
    }

    /// <summary>模拟 GlobalData。仅承载 GotItem(int)。</summary>
    public sealed class FakeGlobalDataForInv
    {
        public List<int> GotItemCalls = new List<int>();
        public void GotItem(int id) => GotItemCalls.Add(id);
    }

    public enum FakeInvRecoverType { Hp, Mp, JingLi }
    public enum FakeInvEffectId { Atk, Def }
    public enum FakeInvSaveEnum { Slot1, Slot2 }

    /// <summary>fake 物品静态数据(catalog.BuildItemSearchIndex 抽 m_name / m_quality / m_type / m_type2 / m_description)。</summary>
    public sealed class FakeInvItemData
    {
        public string m_name;
        public int m_quality;
        public int m_type;
        public int m_type2;
        public string m_description;
    }

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class InventoryModuleTests : IDisposable
    {
        // ---- 共享 ring + tmp config ---------------------------------------

        private const long EventRingOffset = 0;
        private const uint EventCapacity = 16 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;
        private readonly string _tmpConfigPath;
        private readonly string _tmpGameRoot;

        public InventoryModuleTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_Inv_" + Guid.NewGuid().ToString("N") + ".json");
            _tmpGameRoot = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_InvGameRoot_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tmpGameRoot);

            FakeSaveManagerForInv.Instance = null;
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
            try { if (Directory.Exists(_tmpGameRoot)) Directory.Delete(_tmpGameRoot, recursive: true); } catch { /* ignore */ }
            FakeSaveManagerForInv.Instance = null;
        }

        // ---- 工厂 ---------------------------------------------------------

        private (InventoryModule module, CheatContext ctx, ConfigStore store, BatchOperationRunner batch,
                 Dictionary<int, FakeInvItemData> itemTable)
            BuildModule(Action<DBLoadCatalog, Dictionary<int, FakeInvItemData>> catalogSetup = null)
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSaveManagerForInv).FullName,
                recoverTypeName: typeof(FakeInvRecoverType).FullName,
                effectIdTypeName: typeof(FakeInvEffectId).FullName,
                saveEnumTypeName: typeof(FakeInvSaveEnum).FullName);
            var catalog = new DBLoadCatalog(bridge);
            var store = new ConfigStore(_tmpConfigPath);
            store.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            // 注入 stub 让 BatchOperationRunner 不依赖 Unity MainThreadDispatcher
            batch.Configure(events, segment: null, log: null, pendingCounter: () => 0);
            var log = new TaggedLogger("InventoryModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, store, hotkeys, ipc, events, batch, log);

            // 默认注入一个空表;调用方可通过 catalogSetup 添加条目。
            var itemTable = new Dictionary<int, FakeInvItemData>();
            InjectFakeItemTable(catalog, itemTable);
            catalogSetup?.Invoke(catalog, itemTable);

            var module = new InventoryModule
            {
                GameRootProvider = () => _tmpGameRoot,
                NowProvider = () => new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Local),
            };
            // OnRegister 内部会调 BuildItemSearchIndex,所以必须在 itemTable 填充之后再 OnRegister。
            module.OnRegister(ctx);
            return (module, ctx, store, batch, itemTable);
        }

        /// <summary>
        /// 通过反射把 DBLoadCatalog._tables 字典预填 "DBLoad.Item" → 我们的 fake 字典。
        /// catalog.Get(name) 命中 _tables 后直接返回缓存的 IDictionary,不再走类型解析。
        /// </summary>
        private static void InjectFakeItemTable(DBLoadCatalog catalog, IDictionary fakeDic)
        {
            var fi = typeof(DBLoadCatalog).GetField("_tables",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (fi == null) throw new InvalidOperationException("DBLoadCatalog._tables 字段未找到");
            var tables = (System.Collections.IDictionary)fi.GetValue(catalog);
            tables[DBLoadCatalog.DefaultItemTableName] = fakeDic;
        }

        private static FakeSaveDataForInv ArmFakeSaveData(string savePath = null)
        {
            var sd = new FakeSaveDataForInv { m_path = savePath };
            FakeSaveManagerForInv.Instance = new FakeSaveManagerForInv
            {
                m_saveData = sd,
                m_globalData = new FakeGlobalDataForInv(),
            };
            return sd;
        }

        private static InventoryConfig GetInvCfg(ConfigStore store)
        {
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            if (profile.Modules == null) profile.Modules = new ModuleConfigs();
            if (profile.Modules.Inventory == null) profile.Modules.Inventory = new InventoryConfig();
            return profile.Modules.Inventory;
        }

        private static IDictionary<string, object> ReadOk(CheatResponse resp)
        {
            Assert.True(resp.IsOk, "expected OK, got " + resp.ErrorCode + " / " + resp.ErrorMessage);
            return Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
        }

        // ============================================================
        // 元数据(任务 10.3 / design §5)
        // ============================================================

        [Fact]
        public void Metadata_MatchesDesignSection5()
        {
            var (module, _, _, _, _) = BuildModule();

            Assert.Equal("inventory", module.Id);
            Assert.Equal("物品 / 背包", module.DisplayName);

            // AvailableIn = Field ∪ Minigame
            Assert.True(module.AvailableIn.Contains(SessionState.Field));
            Assert.True(module.AvailableIn.Contains(SessionState.Minigame));
            Assert.False(module.AvailableIn.Contains(SessionState.Boot));
            Assert.False(module.AvailableIn.Contains(SessionState.Menu));
            Assert.False(module.AvailableIn.Contains(SessionState.Combat));

            // ReadOnlyIn = Combat
            Assert.True(module.ReadOnlyIn.Contains(SessionState.Combat));
            Assert.False(module.ReadOnlyIn.Contains(SessionState.Field));

            // TickIntervalMs = 200(InfiniteUse 关时也返回 200,实际是否生效由开关决定)
            Assert.Equal(InventoryModule.InfiniteUseTickIntervalMs, module.TickIntervalMs);
            Assert.Equal(200, module.TickIntervalMs);
            Assert.NotEmpty(module.RequiredSymbols);
        }

        // ============================================================
        // op: search (R5.1 / R5.7)
        // ============================================================

        [Fact]
        public void Search_NoFilter_ReturnsAllEntriesSortedById()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[3] = new FakeInvItemData { m_name = "Banana", m_quality = 1, m_type = 1 };
                t[1] = new FakeInvItemData { m_name = "Apple", m_quality = 2, m_type = 1 };
                t[2] = new FakeInvItemData { m_name = "Cherry", m_quality = 0, m_type = 2 };
                cat.BuildItemSearchIndex();
            });

            var resp = module.Handle(new CheatRequest("inventory", "search",
                new Dictionary<string, object>(), 1));

            var data = ReadOk(resp);
            Assert.Equal(3L, data["total"]);
            Assert.Equal(false, data["truncated"]);

            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.Equal(3, items.Count);
            // 默认按 id 升序: 1 → 2 → 3
            Assert.Equal(1L, ((IDictionary<string, object>)items[0])["id"]);
            Assert.Equal(2L, ((IDictionary<string, object>)items[1])["id"]);
            Assert.Equal(3L, ((IDictionary<string, object>)items[2])["id"]);
        }

        [Fact]
        public void Search_QueryFiltersByLowerNameContains()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData { m_name = "回血丹" };
                t[2] = new FakeInvItemData { m_name = "回蓝丹" };
                t[3] = new FakeInvItemData { m_name = "倚天剑" };
                cat.BuildItemSearchIndex();
            });

            var resp = module.Handle(new CheatRequest("inventory", "search",
                new Dictionary<string, object> { { "query", "丹" } }, 1));

            var data = ReadOk(resp);
            Assert.Equal(2L, data["total"]);
            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.All(items, it => Assert.Contains("丹", (string)((IDictionary<string, object>)it)["name"]));
        }

        [Fact]
        public void Search_QualityRange_FiltersInclusive()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData { m_quality = 0 };
                t[2] = new FakeInvItemData { m_quality = 2 };
                t[3] = new FakeInvItemData { m_quality = 5 };
                t[4] = new FakeInvItemData { m_quality = 9 };
                cat.BuildItemSearchIndex();
            });

            var resp = module.Handle(new CheatRequest("inventory", "search",
                new Dictionary<string, object>
                {
                    { "qualityMin", 2L },
                    { "qualityMax", 5L },
                }, 1));

            var data = ReadOk(resp);
            // 只保留 quality ∈ [2, 5]: id 2、3
            Assert.Equal(2L, data["total"]);
            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.Equal(2, items.Count);
        }

        [Fact]
        public void Search_TypeFilter_ExactMatch()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData { m_type = 1, m_type2 = 100 };
                t[2] = new FakeInvItemData { m_type = 2, m_type2 = 100 };
                t[3] = new FakeInvItemData { m_type = 1, m_type2 = 200 };
                cat.BuildItemSearchIndex();
            });

            // type = 1 应过滤掉 id=2;再叠加 type2 = 200 应只剩 id=3
            var resp = module.Handle(new CheatRequest("inventory", "search",
                new Dictionary<string, object>
                {
                    { "type", 1L },
                    { "type2", 200L },
                }, 1));

            var data = ReadOk(resp);
            Assert.Equal(1L, data["total"]);
            var first = (IDictionary<string, object>)((IList<object>)data["items"])[0];
            Assert.Equal(3L, first["id"]);
        }

        [Fact]
        public void Search_OnlyOwnedAndOnlyMissing_ApplyFilter()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData { m_name = "A" };
                t[2] = new FakeInvItemData { m_name = "B" };
                t[3] = new FakeInvItemData { m_name = "C" };
                cat.BuildItemSearchIndex();
            });
            var sd = ArmFakeSaveData();
            sd.m_itemDic[1] = 5;
            // 2、3 未持有

            // onlyOwned: 只剩 1
            var ownedResp = module.Handle(new CheatRequest("inventory", "search",
                new Dictionary<string, object> { { "onlyOwned", true } }, 1));
            var ownedData = ReadOk(ownedResp);
            Assert.Equal(1L, ownedData["total"]);
            Assert.Equal(1L, ((IDictionary<string, object>)((IList<object>)ownedData["items"])[0])["id"]);

            // onlyMissing: 只剩 2、3
            var missResp = module.Handle(new CheatRequest("inventory", "search",
                new Dictionary<string, object> { { "onlyMissing", true } }, 2));
            var missData = ReadOk(missResp);
            Assert.Equal(2L, missData["total"]);
        }

        [Fact]
        public void Search_SortByQuality_DescendingHighFirst()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData { m_quality = 1 };
                t[2] = new FakeInvItemData { m_quality = 5 };
                t[3] = new FakeInvItemData { m_quality = 3 };
                cat.BuildItemSearchIndex();
            });

            var resp = module.Handle(new CheatRequest("inventory", "search",
                new Dictionary<string, object> { { "sortByQuality", true } }, 1));

            var data = ReadOk(resp);
            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            // 高品质在前: 5 → 3 → 1
            Assert.Equal(5L, ((IDictionary<string, object>)items[0])["quality"]);
            Assert.Equal(3L, ((IDictionary<string, object>)items[1])["quality"]);
            Assert.Equal(1L, ((IDictionary<string, object>)items[2])["quality"]);
        }

        [Fact]
        public void Search_LimitTruncates500()
        {
            // 构造 600 条物品验证 500 上限
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                for (int i = 1; i <= 600; i++)
                    t[i] = new FakeInvItemData { m_name = "item-" + i };
                cat.BuildItemSearchIndex();
            });

            var resp = module.Handle(new CheatRequest("inventory", "search",
                new Dictionary<string, object>(), 1));

            var data = ReadOk(resp);
            Assert.Equal(600L, data["total"]);
            Assert.Equal(true, data["truncated"]);
            Assert.Equal(InventoryModule.SearchResultCap,
                ((IList<object>)data["items"]).Count);
        }

        // ============================================================
        // op: give (R5.2)
        // ============================================================

        [Fact]
        public void Give_HappyPath_CallsChangeItem()
        {
            var (module, _, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("inventory", "give",
                new Dictionary<string, object> { { "itemId", 100L }, { "count", 5L } }, 1));

            var data = ReadOk(resp);
            Assert.Equal(100L, data["itemId"]);
            Assert.Equal(5L, data["delta"]);
            Assert.Equal(false, data["clamped"]);

            var call = Assert.Single(sd.ChangeItemCalls);
            Assert.Equal((100, 5, true), call);
            Assert.Equal(5, sd.m_itemDic[100]);
        }

        [Fact]
        public void Give_CountClampedToOne_WhenZeroOrNegative()
        {
            var (module, _, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            // count = 0 → clamp 到 1
            var resp = module.Handle(new CheatRequest("inventory", "give",
                new Dictionary<string, object> { { "itemId", 1L }, { "count", 0L } }, 1));
            var data = ReadOk(resp);
            Assert.Equal(1L, data["delta"]);
            Assert.Equal(true, data["clamped"]);

            // count = -10 → clamp 到 1(不再走"扣减"语义)
            resp = module.Handle(new CheatRequest("inventory", "give",
                new Dictionary<string, object> { { "itemId", 2L }, { "count", -10L } }, 2));
            data = ReadOk(resp);
            Assert.Equal(1L, data["delta"]);
            Assert.Equal(true, data["clamped"]);
        }

        [Fact]
        public void Give_CountClampedToMax_WhenAboveCeiling()
        {
            var (module, _, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("inventory", "give",
                new Dictionary<string, object> { { "itemId", 1L }, { "count", 99999L } }, 1));

            var data = ReadOk(resp);
            Assert.Equal((long)InventoryModule.GiveCountMax, data["delta"]);
            Assert.Equal(true, data["clamped"]);
        }

        [Fact]
        public void Give_DefaultCountIsOne()
        {
            var (module, _, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("inventory", "give",
                new Dictionary<string, object> { { "itemId", 7L } }, 1));

            ReadOk(resp);
            Assert.Equal(1, sd.m_itemDic[7]);
        }

        [Fact]
        public void Give_MissingItemId_ReturnsBadRequest()
        {
            var (module, _, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("inventory", "give",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void Give_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _, _) = BuildModule();
            FakeSaveManagerForInv.Instance = null;

            var resp = module.Handle(new CheatRequest("inventory", "give",
                new Dictionary<string, object> { { "itemId", 1L } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: give-all (R5.3) — BatchOperation 推进
        // ============================================================

        [Fact]
        public void GiveAll_SubmitsBatchOperation()
        {
            var (module, _, _, batch, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData();
                t[2] = new FakeInvItemData();
                t[3] = new FakeInvItemData();
                cat.BuildItemSearchIndex();
            });
            ArmFakeSaveData();

            int pendingBefore = batch.PendingCount;

            var resp = module.Handle(new CheatRequest("inventory", "give-all",
                new Dictionary<string, object>(), 1));

            var data = ReadOk(resp);
            Assert.True(data.ContainsKey("batchId"));
            Assert.False(string.IsNullOrEmpty(data["batchId"] as string));
            Assert.Equal(pendingBefore + 1, batch.PendingCount);
        }

        [Fact]
        public void GiveAll_BatchTickAdvances_GivesNFromConfigByDefault()
        {
            // 默认 GiveAllCountPerItem = 99
            var (module, _, _, batch, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData();
                t[2] = new FakeInvItemData();
                cat.BuildItemSearchIndex();
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("inventory", "give-all",
                new Dictionary<string, object>(), 1));
            ReadOk(resp);

            // 推进 batch: 一帧默认 50 step,这里只有 2 个 id,一帧足够。
            batch.Tick();

            Assert.Equal(99, sd.m_itemDic[1]);
            Assert.Equal(99, sd.m_itemDic[2]);
            // 调用次数 == 物品数,每条调一次 ChangeItem(id, 99, false)
            Assert.Equal(2, sd.ChangeItemCalls.Count);
            Assert.All(sd.ChangeItemCalls, c =>
            {
                Assert.Equal(99, c.delta);
                Assert.False(c.show);
            });
        }

        [Fact]
        public void GiveAll_RespectsCustomCountPerItem()
        {
            var (module, _, store, batch, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData();
                cat.BuildItemSearchIndex();
            });
            var sd = ArmFakeSaveData();
            GetInvCfg(store).GiveAllCountPerItem = 50;

            module.Handle(new CheatRequest("inventory", "give-all",
                new Dictionary<string, object>(), 1));
            batch.Tick();

            Assert.Equal(50, sd.m_itemDic[1]);
        }

        [Fact]
        public void GiveAll_ClampsCountPerItemToMax()
        {
            var (module, _, _, batch, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData();
                cat.BuildItemSearchIndex();
            });
            var sd = ArmFakeSaveData();

            // 通过 args 传超大值,应被钳制到 GiveCountMax
            module.Handle(new CheatRequest("inventory", "give-all",
                new Dictionary<string, object> { { "countPerItem", 99999L } }, 1));
            batch.Tick();

            Assert.Equal(InventoryModule.GiveCountMax, sd.m_itemDic[1]);
        }

        [Fact]
        public void GiveAll_NoCatalog_ReturnsReflectionMissing()
        {
            // catalog 内不放任何物品 → ItemEntries 为空
            var (module, _, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("inventory", "give-all",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorReflectionMissing, resp.ErrorCode);
        }

        // ============================================================
        // op: clear-bag (R5.4) — 白名单保留 + 自动备份
        // ============================================================

        [Fact]
        public void ClearBag_WithoutConfirm_ReturnsBadRequest()
        {
            var (module, _, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("inventory", "clear-bag",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void ClearBag_PreservesByTypeAndCurrencyId_AndBackupsSave()
        {
            var (module, _, store, _, _) = BuildModule((cat, t) =>
            {
                // type=1 是普通物品, type=99 是剧情物品(白名单), id=200 是货币
                t[1] = new FakeInvItemData { m_type = 1 };
                t[2] = new FakeInvItemData { m_type = 1 };
                t[3] = new FakeInvItemData { m_type = 99 };  // 剧情类型保留
                t[200] = new FakeInvItemData { m_type = 1 }; // 货币 id 保留
                cat.BuildItemSearchIndex();
            });

            // 写一份临时存档供备份
            string saveFile = Path.Combine(_tmpGameRoot, "save_inv.dat");
            File.WriteAllText(saveFile, "{\"m\":1}");
            var sd = ArmFakeSaveData(saveFile);
            sd.m_itemDic[1] = 10;
            sd.m_itemDic[2] = 20;
            sd.m_itemDic[3] = 30;
            sd.m_itemDic[200] = 5;

            // 配置: 保留 type=99, 货币 id=200
            GetInvCfg(store).PreservedTypes = new List<int> { 99 };
            store.Current.Profiles[CheatConfig.DefaultProfileName].CurrencyIds = new List<int> { 200 };

            var resp = module.Handle(new CheatRequest("inventory", "clear-bag",
                new Dictionary<string, object> { { "confirm", true } }, 1));

            var data = ReadOk(resp);
            Assert.Equal(2L, data["cleared"]); // 1、2 被清
            Assert.Equal(0L, data["failed"]);
            Assert.Equal(2L, data["preserved"]); // 3、200 保留

            // 字典: 1、2 被清空(ChangeItem -count 后归零),3、200 仍保留原值
            Assert.Equal(0, sd.m_itemDic[1]);
            Assert.Equal(0, sd.m_itemDic[2]);
            Assert.Equal(30, sd.m_itemDic[3]);
            Assert.Equal(5, sd.m_itemDic[200]);

            // 自动备份生成
            string backupDir = Path.Combine(_tmpGameRoot, InventoryModule.BackupSubDir);
            Assert.True(Directory.Exists(backupDir));
            var backups = Directory.GetFiles(backupDir);
            Assert.Single(backups);
            Assert.Contains("save_inv.dat_20240506_070809.bak", backups[0]);
            Assert.NotNull(data["backup"]);
        }

        [Fact]
        public void ClearBag_NoSavePath_StillProceedsWithoutBackup()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData();
                cat.BuildItemSearchIndex();
            });
            var sd = ArmFakeSaveData(); // m_path = null
            sd.m_itemDic[1] = 5;

            var resp = module.Handle(new CheatRequest("inventory", "clear-bag",
                new Dictionary<string, object> { { "confirm", true } }, 1));

            var data = ReadOk(resp);
            Assert.Equal(1L, data["cleared"]);
            Assert.Null(data["backup"]); // 备份字段为 null
            Assert.Equal(0, sd.m_itemDic[1]);
        }

        // ============================================================
        // op: infinite-use-toggle + Tick (R5.5)
        // ============================================================

        [Fact]
        public void InfiniteUseToggle_OnlyChangesConfig()
        {
            var (module, _, store, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("inventory", "infinite-use-toggle",
                new Dictionary<string, object> { { "enabled", true } }, 1));

            var data = ReadOk(resp);
            Assert.Equal(true, data["infiniteUse"]);
            Assert.True(GetInvCfg(store).InfiniteUse);
        }

        [Fact]
        public void InfiniteUseToggle_MissingEnabled_ReturnsBadRequest()
        {
            var (module, _, _, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("inventory", "infinite-use-toggle",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void Tick_InfiniteUseEnabled_RefundsConsumedItems_FallbackPath()
        {
            // 当前实现:订阅永远失败 → 永远走 diff 回退路径
            var (module, _, store, _, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_itemDic[100] = 5;
            sd.m_itemDic[101] = 3;
            GetInvCfg(store).InfiniteUse = true;

            // 第一帧: 建立基线快照(此时尚无 diff)
            module.Tick(0L);
            Assert.Empty(sd.ChangeItemCalls);

            // 模拟"使用了 1 个 100 号物品 + 2 个 101 号物品"
            sd.m_itemDic[100] = 4;
            sd.m_itemDic[101] = 1;

            // 第二帧: diff 出 (100, +1) 与 (101, +2),回填后回到 5/3
            module.Tick(200L);

            Assert.Equal(2, sd.ChangeItemCalls.Count);
            Assert.Contains(sd.ChangeItemCalls, c => c.id == 100 && c.delta == 1 && !c.show);
            Assert.Contains(sd.ChangeItemCalls, c => c.id == 101 && c.delta == 2 && !c.show);
            Assert.Equal(5, sd.m_itemDic[100]);
            Assert.Equal(3, sd.m_itemDic[101]);
        }

        [Fact]
        public void Tick_InfiniteUseDisabled_NoRefund()
        {
            var (module, _, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_itemDic[100] = 5;

            // 不打开 InfiniteUse
            module.Tick(0L);
            sd.m_itemDic[100] = 2; // 模拟消耗
            module.Tick(200L);

            Assert.Empty(sd.ChangeItemCalls);
            Assert.Equal(2, sd.m_itemDic[100]);
        }

        [Fact]
        public void Tick_WhenSaveDataNull_NoSideEffectAndNoException()
        {
            var (module, _, store, _, _) = BuildModule();
            FakeSaveManagerForInv.Instance = null;
            GetInvCfg(store).InfiniteUse = true;

            var ex = Record.Exception(() => module.Tick(0L));
            Assert.Null(ex);
        }

        [Fact]
        public void InfiniteUseToggle_SubscribeFailsThenFallsBackToDiff()
        {
            // tasks.md 10.3:"开启时优先订阅 EventManager.UseItem,订阅失败回退每帧 diff m_itemDic 回填"。
            // 当前实现 TrySubscribeUseItem 永远返回 false → 必走 diff 路径,这里直接验证回退后的 diff 行为。
            var (module, _, store, _, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_itemDic[1] = 10;

            // 切换 toggle: enabled=true → enabled=false → enabled=true,确保
            // _eventSubscribed / _lastItemSnapshot 状态在 toggle 间被正确清理。
            module.Handle(new CheatRequest("inventory", "infinite-use-toggle",
                new Dictionary<string, object> { { "enabled", true } }, 1));
            module.Tick(0L); // 建基线

            module.Handle(new CheatRequest("inventory", "infinite-use-toggle",
                new Dictionary<string, object> { { "enabled", false } }, 2));
            // 关闭后 Tick 不应回填
            sd.m_itemDic[1] = 5;
            module.Tick(200L);
            Assert.Empty(sd.ChangeItemCalls);

            // 再打开:仍走 diff 回退,首次 tick 重新建立基线后下一帧才生效
            module.Handle(new CheatRequest("inventory", "infinite-use-toggle",
                new Dictionary<string, object> { { "enabled", true } }, 3));
            module.Tick(400L); // 此时基线 = {1: 5}
            Assert.Empty(sd.ChangeItemCalls);

            sd.m_itemDic[1] = 2;
            module.Tick(600L);
            // 这一帧才回填 (1, +3) → 回到 5
            var single = Assert.Single(sd.ChangeItemCalls);
            Assert.Equal((1, 3, false), single);
            Assert.Equal(5, sd.m_itemDic[1]);
        }

        // ============================================================
        // op: mark-all-collected (R5.6)
        // ============================================================

        [Fact]
        public void MarkAllCollected_PreferCollectionDic_WhenFieldExists()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData();
                t[2] = new FakeInvItemData();
                cat.BuildItemSearchIndex();
            });
            var sd = ArmFakeSaveData();
            sd.m_collectionDic = new Dictionary<int, object>(); // 提供 dic 字段

            var resp = module.Handle(new CheatRequest("inventory", "mark-all-collected",
                new Dictionary<string, object>(), 1));

            var data = ReadOk(resp);
            Assert.Equal("SaveData.m_collectionDic", data["strategy"]);
            Assert.Equal(2L, data["written"]);
            Assert.Equal(0L, data["failed"]);

            var dic = (Dictionary<int, object>)sd.m_collectionDic;
            Assert.True(dic.ContainsKey(1));
            Assert.True(dic.ContainsKey(2));
        }

        [Fact]
        public void MarkAllCollected_FallbackToItemGotHash()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[10] = new FakeInvItemData();
                t[20] = new FakeInvItemData();
                cat.BuildItemSearchIndex();
            });
            var sd = ArmFakeSaveData();
            // 不提供 m_collectionDic,只提供 hash
            sd.m_itemGotHash = new HashSet<int>();

            var resp = module.Handle(new CheatRequest("inventory", "mark-all-collected",
                new Dictionary<string, object>(), 1));

            var data = ReadOk(resp);
            Assert.Equal("SaveData.m_itemGotHash", data["strategy"]);
            Assert.Equal(2L, data["written"]);

            var hash = (HashSet<int>)sd.m_itemGotHash;
            Assert.Contains(10, hash);
            Assert.Contains(20, hash);
        }

        [Fact]
        public void MarkAllCollected_FallbackToGotItem_WhenBothFieldsMissing()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData();
                t[2] = new FakeInvItemData();
                t[3] = new FakeInvItemData();
                cat.BuildItemSearchIndex();
            });
            var sd = ArmFakeSaveData();
            // m_collectionDic = null + m_itemGotHash = null,只剩 GlobalData.GotItem

            var resp = module.Handle(new CheatRequest("inventory", "mark-all-collected",
                new Dictionary<string, object>(), 1));

            var data = ReadOk(resp);
            Assert.Equal("GlobalData.GotItem", data["strategy"]);
            Assert.Equal(3L, data["written"]);
            var gd = FakeSaveManagerForInv.Instance.m_globalData;
            Assert.Equal(new[] { 1, 2, 3 }, gd.GotItemCalls);
        }

        [Fact]
        public void MarkAllCollected_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _, _) = BuildModule();
            FakeSaveManagerForInv.Instance = null;

            var resp = module.Handle(new CheatRequest("inventory", "mark-all-collected",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: lookup-source (R5.8)
        // ============================================================

        [Fact]
        public void LookupSource_ReturnsItemDescriptionAndType()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[42] = new FakeInvItemData
                {
                    m_name = "倚天剑",
                    m_quality = 5,
                    m_type = 1,
                    m_type2 = 100,
                    m_description = "削铁如泥"
                };
                cat.BuildItemSearchIndex();
            });

            var resp = module.Handle(new CheatRequest("inventory", "lookup-source",
                new Dictionary<string, object> { { "itemId", 42L } }, 1));

            var data = ReadOk(resp);
            Assert.Equal(42L, data["id"]);
            Assert.Equal("倚天剑", data["name"]);
            Assert.Equal(5L, data["quality"]);
            Assert.Equal(1L, data["type"]);
            Assert.Equal(100L, data["type2"]);
            Assert.Equal("削铁如泥", data["description"]);
            Assert.IsAssignableFrom<IList<object>>(data["sources"]);
        }

        [Fact]
        public void LookupSource_UnknownId_ReturnsBadRequest()
        {
            var (module, _, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeInvItemData();
                cat.BuildItemSearchIndex();
            });

            var resp = module.Handle(new CheatRequest("inventory", "lookup-source",
                new Dictionary<string, object> { { "itemId", 999L } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            Assert.Contains("999", resp.ErrorMessage);
        }

        [Fact]
        public void LookupSource_MissingItemId_ReturnsBadRequest()
        {
            var (module, _, _, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("inventory", "lookup-source",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: set-view-mode (R5.7)
        // ============================================================

        [Fact]
        public void SetViewMode_PartialUpdate_PersistsAndReturnsState()
        {
            var (module, _, store, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("inventory", "set-view-mode",
                new Dictionary<string, object>
                {
                    { "sortByQuality", true },
                    { "groupByType", true },
                }, 1));

            var data = ReadOk(resp);
            Assert.Equal(true, data["sortByQuality"]);
            Assert.Equal(true, data["groupByType"]);
            Assert.Equal(false, data["onlyOwned"]);  // 缺省字段保持 false

            var cfg = GetInvCfg(store);
            Assert.True(cfg.SortByQuality);
            Assert.True(cfg.GroupByType);
        }

        // ============================================================
        // Snapshot / Restore: ProfileManager 切换路径
        // ============================================================

        [Fact]
        public void Snapshot_RoundTrip_RestoresAllFields()
        {
            var (module, _, store, _, _) = BuildModule();
            ArmFakeSaveData();
            var cfg = GetInvCfg(store);
            cfg.InfiniteUse = true;
            cfg.GiveAllLimit = 555;
            cfg.GiveAllCountPerItem = 77;
            cfg.PreservedTypes = new List<int> { 1, 2, 3 };
            cfg.SortByQuality = true;
            cfg.GroupByType = true;
            cfg.OnlyOwned = true;
            cfg.OnlyMissing = true;

            string snap = module.Snapshot();
            Assert.False(string.IsNullOrEmpty(snap));

            // 重置后 Restore
            cfg.InfiniteUse = false;
            cfg.GiveAllLimit = 0;
            cfg.GiveAllCountPerItem = 0;
            cfg.PreservedTypes.Clear();
            cfg.SortByQuality = false;
            cfg.GroupByType = false;
            cfg.OnlyOwned = false;
            cfg.OnlyMissing = false;

            module.Restore(snap);

            cfg = GetInvCfg(store);
            Assert.True(cfg.InfiniteUse);
            Assert.Equal(555, cfg.GiveAllLimit);
            Assert.Equal(77, cfg.GiveAllCountPerItem);
            Assert.Equal(new[] { 1, 2, 3 }, cfg.PreservedTypes);
            Assert.True(cfg.SortByQuality);
            Assert.True(cfg.GroupByType);
            Assert.True(cfg.OnlyOwned);
            Assert.True(cfg.OnlyMissing);
        }

        [Fact]
        public void Restore_NullOrEmpty_NoOp()
        {
            var (module, _, _, _, _) = BuildModule();
            Assert.Null(Record.Exception(() => module.Restore(null)));
            Assert.Null(Record.Exception(() => module.Restore("")));
        }

        [Fact]
        public void Restore_BrokenJson_NoOp()
        {
            var (module, _, _, _, _) = BuildModule();
            Assert.Null(Record.Exception(() => module.Restore("{not valid json")));
        }

        // ============================================================
        // 通用错误路径
        // ============================================================

        [Fact]
        public void Handle_UnknownOp_ReturnsOpNotFound()
        {
            var (module, _, _, _, _) = BuildModule();

            var resp = module.Handle(new CheatRequest("inventory", "no-such-op",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorOpNotFound, resp.ErrorCode);
        }

        [Fact]
        public void Handle_NullRequest_ReturnsBadRequest()
        {
            var (module, _, _, _, _) = BuildModule();

            var resp = module.Handle(null);

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }
    }
}
