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
    // EquipmentModule 单元测试(任务 10.4 第 1 段)
    //
    // 覆盖范围:
    //   * 元数据(Id / DisplayName / AvailableIn / ReadOnlyIn / TickIntervalMs / RequiredSymbols)
    //   * list:catalog 缺失 / SaveData 未就绪 / 白名单过滤 / equipped 列表 / 空槽过滤 / quality 排序
    //   * equip:happy path / 缺 equipId / SaveData 未就绪
    //   * unload:happy path / 缺 equipType / SaveData 未就绪
    //   * refresh-effect:dispatched=false 时也返回 ok=true
    //   * unknown op:OP_NOT_FOUND
    //   * null req:BAD_REQUEST
    //
    // 后续段次会扩展 wear-best / unlock-all / set-effect-mul / give-all-equips 测试。
    // =========================================================================

    /// <summary>模拟 SaveManager 单例。</summary>
    public sealed class FakeSaveManagerForEquip
    {
        public static FakeSaveManagerForEquip Instance;
        public FakeSaveDataForEquip m_saveData;
        public object m_globalData;
    }

    /// <summary>
    /// 模拟 SaveData。字段名严格对齐 design.md:
    ///   * m_itemDic:背包(R6.1 owned 字段判定)
    ///   * m_equipDic:已穿戴(key=slot, value=equipId)
    ///   * m_unlockedEquipBlueprints:已解锁装备图鉴(R6.2 unlock-all)
    ///   * Equip / Unload:R6.4 写操作
    ///   * ChangeItem:R6.7 give-all-equips
    /// </summary>
    public sealed class FakeSaveDataForEquip
    {
        public Dictionary<int, int> m_itemDic = new Dictionary<int, int>();
        public Dictionary<int, int> m_equipDic = new Dictionary<int, int>();

        // R6.2 候选字段:测试默认填充 m_unlockedEquipBlueprints(第一候选);
        // 通过 NullifyUnlockedField 可以模拟"字段缺失"语义。
        public HashSet<int> m_unlockedEquipBlueprints = new HashSet<int>();

        public List<int> EquipCalls = new List<int>();
        public List<int> UnloadCalls = new List<int>();
        public List<(int id, int delta, bool show)> ChangeItemCalls = new List<(int, int, bool)>();

        // R6.5 set-effect-mul:记录 AddEffectValue 调用,断言 Δ / -Δ 的对偶关系。
        public List<(FakeEquipEffectId id, float v, bool relative)> AddEffectValueCalls
            = new List<(FakeEquipEffectId, float, bool)>();

        public void Equip(int id) => EquipCalls.Add(id);
        public void Unload(int equipType) => UnloadCalls.Add(equipType);
        public void ChangeItem(int id, int delta, bool show) => ChangeItemCalls.Add((id, delta, show));
        public void AddEffectValue(FakeEquipEffectId id, float delta, bool relative)
            => AddEffectValueCalls.Add((id, delta, relative));
    }

    public enum FakeEquipRecoverType { Hp, Mp }
    public enum FakeEquipEffectId { Atk, Def, Crt }
    public enum FakeEquipSaveEnum { Slot1, Slot2 }

    /// <summary>fake 物品静态数据(catalog.BuildItemSearchIndex 抽 m_name / m_quality / m_type / m_type2)。</summary>
    public sealed class FakeEquipItemData
    {
        public string m_name;
        public int m_quality;
        public int m_type;     // 主类型(白名单按 m_type 命中)
        public int m_type2;    // EquipType
        public string m_description;
    }

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class EquipmentModuleTests : IDisposable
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

        public EquipmentModuleTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_Equip_" + Guid.NewGuid().ToString("N") + ".json");

            FakeSaveManagerForEquip.Instance = null;
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
            FakeSaveManagerForEquip.Instance = null;
        }

        // ---- 工厂 ---------------------------------------------------------

        private (EquipmentModule module, CheatContext ctx, ConfigStore store,
                 Dictionary<int, FakeEquipItemData> itemTable)
            BuildModule(Action<DBLoadCatalog, Dictionary<int, FakeEquipItemData>> catalogSetup = null)
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSaveManagerForEquip).FullName,
                recoverTypeName: typeof(FakeEquipRecoverType).FullName,
                effectIdTypeName: typeof(FakeEquipEffectId).FullName,
                saveEnumTypeName: typeof(FakeEquipSaveEnum).FullName);
            var catalog = new DBLoadCatalog(bridge);
            var store = new ConfigStore(_tmpConfigPath);
            store.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            batch.Configure(events, segment: null, log: null, pendingCounter: () => 0);
            var log = new TaggedLogger("EquipmentModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, store, hotkeys, ipc, events, batch, log);

            // 默认注入空 fake item 表;调用方按需填充。
            var itemTable = new Dictionary<int, FakeEquipItemData>();
            InjectFakeItemTable(catalog, itemTable);
            catalogSetup?.Invoke(catalog, itemTable);

            var module = new EquipmentModule();
            // OnRegister 触发 BuildItemSearchIndex,所以必须在 itemTable 填充之后再 OnRegister。
            module.OnRegister(ctx);
            return (module, ctx, store, itemTable);
        }

        /// <summary>
        /// 把 DBLoadCatalog._tables 字典预填 "DBLoad.Item" → fake 字典(catalog.Get 命中后短路)。
        /// </summary>
        private static void InjectFakeItemTable(DBLoadCatalog catalog, IDictionary fakeDic)
        {
            var fi = typeof(DBLoadCatalog).GetField("_tables",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (fi == null) throw new InvalidOperationException("DBLoadCatalog._tables 字段未找到");
            var tables = (System.Collections.IDictionary)fi.GetValue(catalog);
            tables[DBLoadCatalog.DefaultItemTableName] = fakeDic;
        }

        private static FakeSaveDataForEquip ArmFakeSaveData()
        {
            var sd = new FakeSaveDataForEquip();
            FakeSaveManagerForEquip.Instance = new FakeSaveManagerForEquip
            {
                m_saveData = sd,
            };
            return sd;
        }

        private static EquipmentConfig GetEquipCfg(ConfigStore store)
        {
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            if (profile.Modules == null) profile.Modules = new ModuleConfigs();
            if (profile.Modules.Equipment == null) profile.Modules.Equipment = new EquipmentConfig();
            return profile.Modules.Equipment;
        }

        private static IDictionary<string, object> ReadOk(CheatResponse resp)
        {
            Assert.True(resp.IsOk, "expected OK, got " + resp.ErrorCode + " / " + resp.ErrorMessage);
            return Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
        }

        // ============================================================
        // 元数据
        // ============================================================

        [Fact]
        public void Metadata_MatchesDesignSection5()
        {
            var (module, _, _, _) = BuildModule();

            Assert.Equal("equipment", module.Id);
            Assert.Equal("装备", module.DisplayName);

            // AvailableIn = Field ∪ Minigame, ReadOnlyIn = Combat
            Assert.True(module.AvailableIn.Contains(SessionState.Field));
            Assert.True(module.AvailableIn.Contains(SessionState.Minigame));
            Assert.False(module.AvailableIn.Contains(SessionState.Boot));
            Assert.False(module.AvailableIn.Contains(SessionState.Menu));
            Assert.False(module.AvailableIn.Contains(SessionState.Combat));

            Assert.True(module.ReadOnlyIn.Contains(SessionState.Combat));
            Assert.False(module.ReadOnlyIn.Contains(SessionState.Field));

            Assert.Equal(0, module.TickIntervalMs);
            // RequiredSymbols 应包含 SaveData.Equip / SaveData.Unload / DBLoad.Item
            var symbols = module.RequiredSymbols;
            Assert.Contains(symbols, s => s.Contains("Equip"));
            Assert.Contains(symbols, s => s.Contains("Unload"));
            Assert.Contains(symbols, s => s.Contains("DBLoad.Item"));
        }

        [Fact]
        public void DefaultEquipItemTypes_IsSingletonThree()
        {
            // R6.1 / design.md §M6: EquipmentConfig.EquipItemTypes 默认 [3]
            var cfg = new EquipmentConfig();
            Assert.NotNull(cfg.EquipItemTypes);
            Assert.Single(cfg.EquipItemTypes);
            Assert.Equal(3, cfg.EquipItemTypes[0]);
        }

        [Fact]
        public void EquipmentConfig_Clone_DeepCopiesLists()
        {
            // 修改 clone 不影响原对象
            var src = new EquipmentConfig();
            src.EquipItemTypes.Add(99);
            src.EffectMultipliers["Atk"] = 2.0f;

            var copy = src.Clone();
            copy.EquipItemTypes.Add(100);
            copy.EffectMultipliers["Atk"] = 5.0f;
            copy.EffectMultipliers["Def"] = 3.0f;

            Assert.DoesNotContain(100, src.EquipItemTypes);
            Assert.Equal(2.0f, src.EffectMultipliers["Atk"]);
            Assert.False(src.EffectMultipliers.ContainsKey("Def"));
        }

        // ============================================================
        // op: list (R6.1)
        // ============================================================

        [Fact]
        public void List_ReturnsItemsFilteredByEquipItemTypes_AndOwnedAndEquipped()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                // 装备类(默认白名单 3):id=1,2,3,4
                t[1] = new FakeEquipItemData { m_name = "铁剑", m_quality = 1, m_type = 3, m_type2 = 10 };
                t[2] = new FakeEquipItemData { m_name = "玄铁剑", m_quality = 5, m_type = 3, m_type2 = 10 };
                t[3] = new FakeEquipItemData { m_name = "破布衣", m_quality = 2, m_type = 3, m_type2 = 20 };
                t[4] = new FakeEquipItemData { m_name = "玉佩", m_quality = 3, m_type = 3, m_type2 = 30 };
                // 非装备(主类型 != 3):id=10
                t[10] = new FakeEquipItemData { m_name = "回血丹", m_quality = 1, m_type = 1, m_type2 = 0 };
            });

            var sd = ArmFakeSaveData();
            sd.m_itemDic[1] = 2;     // 拥有 2 把铁剑
            sd.m_itemDic[10] = 5;    // 拥有 5 个回血丹(应该被过滤掉)
            sd.m_equipDic[10] = 2;   // slot 10 上穿戴 玄铁剑(id=2)
            sd.m_equipDic[20] = 3;   // slot 20 上穿戴 破布衣(id=3)
            sd.m_equipDic[30] = 0;   // slot 30 空槽位(应该被过滤)

            var resp = module.Handle(new CheatRequest("equipment", "list",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            // ---- items: 应只包含装备类(4 条),按 quality 降序 ----
            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.Equal(4, items.Count);
            Assert.Equal(4L, data["filteredCount"]);

            var first = Assert.IsAssignableFrom<IDictionary<string, object>>(items[0]);
            Assert.Equal(2L, first["id"]);          // 玄铁剑 quality=5
            Assert.Equal(5L, first["quality"]);
            Assert.Equal(true, first["isEquipped"]);
            Assert.Equal(0L, first["owned"]);       // 玄铁剑没在背包但已穿戴

            var second = Assert.IsAssignableFrom<IDictionary<string, object>>(items[1]);
            Assert.Equal(4L, second["id"]);         // 玉佩 quality=3
            Assert.Equal(false, second["isEquipped"]);

            var third = Assert.IsAssignableFrom<IDictionary<string, object>>(items[2]);
            Assert.Equal(3L, third["id"]);          // 破布衣 quality=2
            Assert.Equal(true, third["isEquipped"]);

            var fourth = Assert.IsAssignableFrom<IDictionary<string, object>>(items[3]);
            Assert.Equal(1L, fourth["id"]);         // 铁剑 quality=1
            Assert.Equal(2L, fourth["owned"]);
            Assert.Equal(10L, fourth["equipType"]);

            // ---- equipped: 排除空槽,按 slot 升序 ----
            var equipped = Assert.IsAssignableFrom<IList<object>>(data["equipped"]);
            Assert.Equal(2, equipped.Count);
            var e0 = Assert.IsAssignableFrom<IDictionary<string, object>>(equipped[0]);
            Assert.Equal(10L, e0["slot"]);
            Assert.Equal(2L, e0["equipId"]);
            var e1 = Assert.IsAssignableFrom<IDictionary<string, object>>(equipped[1]);
            Assert.Equal(20L, e1["slot"]);
            Assert.Equal(3L, e1["equipId"]);
        }

        [Fact]
        public void List_WhenSaveDataMissing_StillReturnsCatalogEntriesWithZeroOwned()
        {
            // SaveData 未就绪:list 仍允许返回(降级),owned=0、equipped=空
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_name = "铁剑", m_quality = 1, m_type = 3, m_type2 = 10 };
            });
            FakeSaveManagerForEquip.Instance = null;

            var resp = module.Handle(new CheatRequest("equipment", "list",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.Single(items);
            var only = Assert.IsAssignableFrom<IDictionary<string, object>>(items[0]);
            Assert.Equal(0L, only["owned"]);
            Assert.Equal(false, only["isEquipped"]);

            var equipped = Assert.IsAssignableFrom<IList<object>>(data["equipped"]);
            Assert.Empty(equipped);
        }

        [Fact]
        public void List_RespectsCustomEquipItemTypesWhitelist()
        {
            // 用户在 EquipmentConfig 把白名单改成 [5,6],默认 [3] 不再生效
            var (module, _, store, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 3, m_quality = 1 };  // 不命中
                t[2] = new FakeEquipItemData { m_type = 5, m_quality = 1 };  // 命中
                t[3] = new FakeEquipItemData { m_type = 6, m_quality = 1 };  // 命中
            });
            ArmFakeSaveData();
            var cfg = GetEquipCfg(store);
            cfg.EquipItemTypes.Clear();
            cfg.EquipItemTypes.Add(5);
            cfg.EquipItemTypes.Add(6);

            var resp = module.Handle(new CheatRequest("equipment", "list",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.Equal(2, items.Count);
            Assert.All(items, item =>
            {
                var d = Assert.IsAssignableFrom<IDictionary<string, object>>(item);
                long id = (long)d["id"];
                Assert.NotEqual(1L, id);
            });
        }

        [Fact]
        public void List_EmptyEquipItemTypesFallsBackToDefault()
        {
            // 用户清空 EquipItemTypes 应回退到默认 [3](避免 list 完全空白)
            var (module, _, store, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 3, m_quality = 1 };
                t[2] = new FakeEquipItemData { m_type = 99, m_quality = 1 };
            });
            ArmFakeSaveData();
            var cfg = GetEquipCfg(store);
            cfg.EquipItemTypes.Clear();

            var resp = module.Handle(new CheatRequest("equipment", "list",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.Single(items);
            var only = Assert.IsAssignableFrom<IDictionary<string, object>>(items[0]);
            Assert.Equal(1L, only["id"]);
        }

        [Fact]
        public void List_WhenCatalogEmpty_ReturnsEmptyItems()
        {
            // catalog 没有任何物品 → items / equipped 均空,但仍返回 ok
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "list",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            Assert.Empty(Assert.IsAssignableFrom<IList<object>>(data["items"]));
            Assert.Empty(Assert.IsAssignableFrom<IList<object>>(data["equipped"]));
            Assert.Equal(0L, data["filteredCount"]);
        }

        // ============================================================
        // op: equip (R6.4)
        // ============================================================

        [Fact]
        public void Equip_HappyPath_CallsSaveDataEquip()
        {
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "equip",
                new Dictionary<string, object> { { "equipId", 42L } }, 1));
            var data = ReadOk(resp);

            Assert.Equal(42L, data["equipId"]);
            Assert.Equal(new[] { 42 }, sd.EquipCalls);
        }

        [Fact]
        public void Equip_MissingEquipId_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "equip",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void Equip_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForEquip.Instance = null;

            var resp = module.Handle(new CheatRequest("equipment", "equip",
                new Dictionary<string, object> { { "equipId", 1L } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: unload (R6.4)
        // ============================================================

        [Fact]
        public void Unload_HappyPath_CallsSaveDataUnload()
        {
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "unload",
                new Dictionary<string, object> { { "equipType", 10L } }, 1));
            var data = ReadOk(resp);

            Assert.Equal(10L, data["equipType"]);
            Assert.Equal(new[] { 10 }, sd.UnloadCalls);
        }

        [Fact]
        public void Unload_MissingEquipType_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "unload",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void Unload_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForEquip.Instance = null;

            var resp = module.Handle(new CheatRequest("equipment", "unload",
                new Dictionary<string, object> { { "equipType", 10L } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: refresh-effect (R6.6)
        // ============================================================

        [Fact]
        public void RefreshEffect_WhenEventManagerMissing_ReturnsOkWithDispatchedFalse()
        {
            // 测试环境没有真实 EventManager 类型 → TrySend 返回 false,但本 op 仍返回 ok=true
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "refresh-effect",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            Assert.Equal(true, data["ok"]);
            Assert.Equal(false, data["dispatched"]);
        }

        [Fact]
        public void RefreshEffect_WorksWithoutSaveData()
        {
            // refresh-effect 不依赖 SaveData,即使未就绪也能调用
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForEquip.Instance = null;

            var resp = module.Handle(new CheatRequest("equipment", "refresh-effect",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            Assert.Equal(true, data["ok"]);
        }

        // ============================================================
        // op: wear-best (R6.3)
        // ============================================================

        [Fact]
        public void WearBest_PicksHighestQualityPerEquipType_AndDispatchesEquipChange()
        {
            // 三种 EquipType(10/20/30),每种 2 件,wear-best 应各取 quality 最大者(并列时 id 较小)。
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_name = "铁剑", m_quality = 1, m_type = 3, m_type2 = 10 };
                t[2] = new FakeEquipItemData { m_name = "玄铁剑", m_quality = 5, m_type = 3, m_type2 = 10 };
                t[3] = new FakeEquipItemData { m_name = "破布衣", m_quality = 2, m_type = 3, m_type2 = 20 };
                t[4] = new FakeEquipItemData { m_name = "锦缎袍", m_quality = 4, m_type = 3, m_type2 = 20 };
                t[5] = new FakeEquipItemData { m_name = "玉佩", m_quality = 3, m_type = 3, m_type2 = 30 };
                t[6] = new FakeEquipItemData { m_name = "金佩", m_quality = 3, m_type = 3, m_type2 = 30 }; // quality 并列,id 大
                // 非装备:m_type != 3 不进桶
                t[10] = new FakeEquipItemData { m_name = "回血丹", m_quality = 99, m_type = 1, m_type2 = 0 };
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "wear-best",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            // 三个桶,各取一件
            Assert.Equal(3L, data["count"]);
            // 装备调用顺序:按 equipType 升序 → 10/20/30
            Assert.Equal(new[] { 2, 4, 5 }, sd.EquipCalls);

            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.Equal(3, items.Count);
            var first = Assert.IsAssignableFrom<IDictionary<string, object>>(items[0]);
            Assert.Equal(10L, first["equipType"]);
            Assert.Equal(2L, first["equipId"]);
            Assert.Equal(5L, first["quality"]);
            var third = Assert.IsAssignableFrom<IDictionary<string, object>>(items[2]);
            Assert.Equal(30L, third["equipType"]);
            Assert.Equal(5L, third["equipId"]); // quality 相同时取 id 较小者

            // 测试环境没有 EventManager 类型 → dispatched=false,但 op 本身仍 ok
            Assert.Equal(false, data["dispatched"]);
        }

        [Fact]
        public void WearBest_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 3, m_quality = 1, m_type2 = 10 };
            });
            FakeSaveManagerForEquip.Instance = null;

            var resp = module.Handle(new CheatRequest("equipment", "wear-best",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        [Fact]
        public void WearBest_WhenCatalogEmpty_ReturnsReflectionMissing()
        {
            var (module, _, _, _) = BuildModule(); // 空 catalog
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "wear-best",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorReflectionMissing, resp.ErrorCode);
        }

        // ============================================================
        // op: unlock-all (R6.2)
        // ============================================================

        [Fact]
        public void UnlockAll_AddsAllWhitelistedEquipIdsToBlueprintSet()
        {
            // 装备类(白名单 3): id=1,2,3;非装备: id=10
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 3, m_quality = 1, m_type2 = 10 };
                t[2] = new FakeEquipItemData { m_type = 3, m_quality = 2, m_type2 = 20 };
                t[3] = new FakeEquipItemData { m_type = 3, m_quality = 3, m_type2 = 30 };
                t[10] = new FakeEquipItemData { m_type = 1, m_quality = 5, m_type2 = 0 };
            });
            var sd = ArmFakeSaveData();
            // 预填一个,验证 Add 幂等不出错
            sd.m_unlockedEquipBlueprints.Add(1);

            var resp = module.Handle(new CheatRequest("equipment", "unlock-all",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            Assert.Equal(3L, data["unlocked"]);
            Assert.Equal(0L, data["failed"]);
            Assert.Equal("m_unlockedEquipBlueprints", data["strategy"]);

            // 三个白名单装备 id 都已进入集合
            Assert.Contains(1, sd.m_unlockedEquipBlueprints);
            Assert.Contains(2, sd.m_unlockedEquipBlueprints);
            Assert.Contains(3, sd.m_unlockedEquipBlueprints);
            Assert.DoesNotContain(10, sd.m_unlockedEquipBlueprints);
        }

        [Fact]
        public void UnlockAll_WhenFieldNull_ReturnsReflectionMissing()
        {
            // 把候选字段全部置 null,模拟"该游戏版本不支持装备解锁清单"
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 3, m_quality = 1, m_type2 = 10 };
            });
            var sd = ArmFakeSaveData();
            sd.m_unlockedEquipBlueprints = null;

            var resp = module.Handle(new CheatRequest("equipment", "unlock-all",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorReflectionMissing, resp.ErrorCode);
        }

        [Fact]
        public void UnlockAll_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 3, m_quality = 1, m_type2 = 10 };
            });
            FakeSaveManagerForEquip.Instance = null;

            var resp = module.Handle(new CheatRequest("equipment", "unlock-all",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: give-all-equips (R6.7) — BatchOperation
        // ============================================================

        [Fact]
        public void GiveAllEquips_SubmitsBatch_AndCallsChangeItemPerEquip()
        {
            var (module, ctx, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 3, m_quality = 1, m_type2 = 10 };
                t[2] = new FakeEquipItemData { m_type = 3, m_quality = 2, m_type2 = 20 };
                t[3] = new FakeEquipItemData { m_type = 1, m_quality = 9, m_type2 = 0 };  // 非装备
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "give-all-equips",
                new Dictionary<string, object> { { "countPerItem", 5L } }, 1));
            var data = ReadOk(resp);

            Assert.IsType<string>(data["batchId"]);
            string batchId = (string)data["batchId"];
            Assert.StartsWith("equipment-give-all-equips-", batchId);

            // 推进到底:BatchOperationRunner 默认每帧 50 个 step,2 件装备一帧搞定
            ctx.Batch.Tick();
            ctx.Batch.Tick();

            // 仅装备类被发放,共 2 条 ChangeItem 调用,delta=5,show=false
            Assert.Equal(2, sd.ChangeItemCalls.Count);
            Assert.Equal((1, 5, false), sd.ChangeItemCalls[0]);
            Assert.Equal((2, 5, false), sd.ChangeItemCalls[1]);
        }

        [Fact]
        public void GiveAllEquips_DefaultsCountPerItemToOne_AndClampsHighValuesToMax()
        {
            // 不传 countPerItem → 默认 1;传超大值 → 钳制到 9999
            var (module, ctx, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 3, m_quality = 1, m_type2 = 10 };
            });
            var sd = ArmFakeSaveData();

            // case 1: 默认值 = 1
            var resp1 = module.Handle(new CheatRequest("equipment", "give-all-equips",
                new Dictionary<string, object>(), 1));
            ReadOk(resp1);
            ctx.Batch.Tick();
            Assert.Single(sd.ChangeItemCalls);
            Assert.Equal((1, 1, false), sd.ChangeItemCalls[0]);

            // case 2: 钳制到上限
            sd.ChangeItemCalls.Clear();
            var resp2 = module.Handle(new CheatRequest("equipment", "give-all-equips",
                new Dictionary<string, object> { { "countPerItem", 99999L } }, 2));
            ReadOk(resp2);
            ctx.Batch.Tick();
            Assert.Single(sd.ChangeItemCalls);
            Assert.Equal((1, EquipmentModule.GiveAllCountMax, false), sd.ChangeItemCalls[0]);
        }

        [Fact]
        public void GiveAllEquips_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 3, m_quality = 1, m_type2 = 10 };
            });
            FakeSaveManagerForEquip.Instance = null;

            var resp = module.Handle(new CheatRequest("equipment", "give-all-equips",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        [Fact]
        public void GiveAllEquips_WhenCatalogEmpty_ReturnsReflectionMissing()
        {
            // catalog 完全空(没有任何 item)
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "give-all-equips",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorReflectionMissing, resp.ErrorCode);
        }

        [Fact]
        public void GiveAllEquips_WhenWhitelistMatchesNothing_ReturnsReflectionMissing()
        {
            // catalog 里没有装备类(m_type=3)的物品,白名单失配
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeEquipItemData { m_type = 1, m_quality = 1, m_type2 = 0 };
            });
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "give-all-equips",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorReflectionMissing, resp.ErrorCode);
        }

        // ============================================================
        // 错误路径
        // ============================================================

        [Fact]
        public void Handle_UnknownOp_ReturnsOpNotFound()
        {
            var (module, _, _, _) = BuildModule();

            // set-effect-mul 已在本段实现,这里用一个真正不存在的 op
            var resp = module.Handle(new CheatRequest("equipment", "this-op-does-not-exist",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorOpNotFound, resp.ErrorCode);
        }

        [Fact]
        public void Handle_NullRequest_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();

            var resp = module.Handle(null);

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: set-effect-mul (R6.5)
        // ============================================================

        [Fact]
        public void SetEffectMul_HappyPath_AppliesDeltaAndPersistsConfig()
        {
            var (module, _, store, _) = BuildModule();
            var sd = ArmFakeSaveData();

            // multiplier=2.0 → newDelta=1.0,oldDelta=0(从未设置过)
            // 期望:无撤销调用,只有一次 AddEffectValue("Atk", +1.0, true)
            var resp = module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Atk" },
                    { "multiplier", 2.0 },
                }, 1));
            var data = ReadOk(resp);

            Assert.Equal("Atk", data["effectId"]);
            Assert.Equal(2.0, (double)data["multiplier"]);
            Assert.Equal(1.0, (double)data["previousMultiplier"]);
            Assert.Equal(1.0, (double)data["appliedDelta"]);
            Assert.Equal(false, data["clamped"]);

            // 仅一次 AddEffectValue,delta = +1.0,relative=true
            Assert.Single(sd.AddEffectValueCalls);
            Assert.Equal((FakeEquipEffectId.Atk, 1.0f, true), sd.AddEffectValueCalls[0]);

            // 配置持久化
            var cfg = GetEquipCfg(store);
            Assert.True(cfg.EffectMultipliers.ContainsKey("Atk"));
            Assert.Equal(2.0f, cfg.EffectMultipliers["Atk"]);
        }

        [Fact]
        public void SetEffectMul_AppliedTwice_RevokesOldDeltaThenAppliesNew()
        {
            // 多次叠加:第一次 mul=2.0 (Δ=+1.0),第二次 mul=3.0 (oldΔ=+1.0,先撤销 -1.0,再应用新 Δ=+2.0)
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Atk" }, { "multiplier", 2.0 },
                }, 1));
            module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Atk" }, { "multiplier", 3.0 },
                }, 2));

            // 期望调用序列:
            //   1) 第一次:AddEffectValue("Atk", +1.0, true)
            //   2) 第二次撤销旧 Δ:AddEffectValue("Atk", -1.0, true)
            //   3) 第二次应用新 Δ:AddEffectValue("Atk", +2.0, true)
            Assert.Equal(3, sd.AddEffectValueCalls.Count);
            Assert.Equal((FakeEquipEffectId.Atk, 1.0f, true), sd.AddEffectValueCalls[0]);
            Assert.Equal((FakeEquipEffectId.Atk, -1.0f, true), sd.AddEffectValueCalls[1]);
            Assert.Equal((FakeEquipEffectId.Atk, 2.0f, true), sd.AddEffectValueCalls[2]);
        }

        [Fact]
        public void SetEffectMul_BackToOne_RevokesEverything_AndClearsRuntimeDelta()
        {
            // mul=1.0 → newDelta=0;之前 mul=2.0 留下 Δ=+1.0,这次撤销 -1.0 后字典应为空。
            var (module, _, store, _) = BuildModule();
            var sd = ArmFakeSaveData();

            module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Crt" }, { "multiplier", 2.0 },
                }, 1));
            module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Crt" }, { "multiplier", 1.0 },
                }, 2));

            // 期望:第一次应用 +1.0,第二次撤销 -1.0(无第三次"应用 0")
            Assert.Equal(2, sd.AddEffectValueCalls.Count);
            Assert.Equal((FakeEquipEffectId.Crt, 1.0f, true), sd.AddEffectValueCalls[0]);
            Assert.Equal((FakeEquipEffectId.Crt, -1.0f, true), sd.AddEffectValueCalls[1]);

            // 配置:mul=1.0 仍然写入(用户偏好回显)
            var cfg = GetEquipCfg(store);
            Assert.Equal(1.0f, cfg.EffectMultipliers["Crt"]);
        }

        [Fact]
        public void SetEffectMul_ClampsOutOfRangeMultiplier()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            // 超出 [0, 10] 应被钳制
            var respHigh = module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Atk" }, { "multiplier", 99.0 },
                }, 1));
            var dataHigh = ReadOk(respHigh);
            Assert.Equal((double)EquipmentModule.EffectMultiplierMax, (double)dataHigh["multiplier"]);
            Assert.Equal(true, dataHigh["clamped"]);

            var respLow = module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Def" }, { "multiplier", -1.0 },
                }, 2));
            var dataLow = ReadOk(respLow);
            Assert.Equal(0.0, (double)dataLow["multiplier"]);
            Assert.Equal(true, dataLow["clamped"]);
        }

        [Fact]
        public void SetEffectMul_MissingEffectId_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object> { { "multiplier", 2.0 } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void SetEffectMul_MissingMultiplier_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object> { { "effectId", "Atk" } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void SetEffectMul_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForEquip.Instance = null;

            var resp = module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Atk" }, { "multiplier", 2.0 },
                }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // Snapshot / Restore round-trip
        // ============================================================

        [Fact]
        public void Snapshot_RoundTrip_RestoresEquipItemTypesAndEffectMultipliers()
        {
            var (module, _, store, _) = BuildModule();
            ArmFakeSaveData();

            // 设置一些状态:白名单 + 倍率
            var cfg = GetEquipCfg(store);
            cfg.EquipItemTypes.Clear();
            cfg.EquipItemTypes.Add(3);
            cfg.EquipItemTypes.Add(7);
            module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Atk" }, { "multiplier", 2.0 },
                }, 1));

            string snap = module.Snapshot();
            Assert.NotNull(snap);

            // 故意把 cfg 改坏,Restore 应当还原
            cfg.EquipItemTypes.Clear();
            cfg.EffectMultipliers.Clear();

            module.Restore(snap);

            var restored = GetEquipCfg(store);
            Assert.Equal(new[] { 3, 7 }, restored.EquipItemTypes);
            Assert.Equal(2.0f, restored.EffectMultipliers["Atk"]);
        }

        [Fact]
        public void Restore_DoesNotInvokeAddEffectValue_ButRestoresAppliedDeltas()
        {
            // Restore 不应触发实际的 AddEffectValue 调用 —— 那是用户在新 profile 下重新生效的事。
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Atk" }, { "multiplier", 2.0 },
                }, 1));
            string snap = module.Snapshot();

            // 清掉调用记录,模拟切换到另一个 profile 再切回来
            sd.AddEffectValueCalls.Clear();
            module.Restore(snap);

            // Restore 不应调用任何 AddEffectValue
            Assert.Empty(sd.AddEffectValueCalls);

            // 但 _appliedDeltas 应当被恢复:再次 set-effect-mul 时,先撤销恢复的旧 Δ
            module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Atk" }, { "multiplier", 3.0 },
                }, 2));

            // 期望:撤销 -1.0 + 应用 +2.0
            Assert.Equal(2, sd.AddEffectValueCalls.Count);
            Assert.Equal((FakeEquipEffectId.Atk, -1.0f, true), sd.AddEffectValueCalls[0]);
            Assert.Equal((FakeEquipEffectId.Atk, 2.0f, true), sd.AddEffectValueCalls[1]);
        }

        [Fact]
        public void Restore_NullOrEmpty_IsNoOp()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();
            Assert.Null(Record.Exception(() => module.Restore(null)));
            Assert.Null(Record.Exception(() => module.Restore(string.Empty)));
            Assert.Null(Record.Exception(() => module.Restore("not json")));
        }

        // ============================================================
        // Revert:OnRevert 反向调 AddEffectValue,并清空 _appliedDeltas
        // ============================================================

        [Fact]
        public void Revert_RevokesAllAppliedDeltas_AndPreservesConfigPreference()
        {
            // 基类 Revert() 仅在 OnSessionEnter 触发 TakeSnapshot 后才调 OnRevert,
            // 因此先模拟会话进入。
            var (module, _, store, _) = BuildModule();
            var sd = ArmFakeSaveData();
            module.OnSessionEnter(SessionState.Field);

            // 先应用两个 effect 的倍率
            module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Atk" }, { "multiplier", 2.0 },
                }, 1));
            module.Handle(new CheatRequest("equipment", "set-effect-mul",
                new Dictionary<string, object>
                {
                    { "effectId", "Def" }, { "multiplier", 0.5 },
                }, 2));

            // 重置调用记录
            sd.AddEffectValueCalls.Clear();
            module.Revert();

            // 期望:每个 effectId 都被反向调用一次
            //   Atk: Δ=+1.0 → AddEffectValue("Atk", -1.0, true)
            //   Def: Δ=-0.5 → AddEffectValue("Def", +0.5, true)
            Assert.Equal(2, sd.AddEffectValueCalls.Count);
            // 顺序不保证(字典遍历),用 Contains 校验
            Assert.Contains(sd.AddEffectValueCalls,
                c => c.id == FakeEquipEffectId.Atk && Math.Abs(c.v - (-1.0f)) < 1e-6f && c.relative);
            Assert.Contains(sd.AddEffectValueCalls,
                c => c.id == FakeEquipEffectId.Def && Math.Abs(c.v - 0.5f) < 1e-6f && c.relative);

            // EffectMultipliers 不动 —— 用户偏好保留
            var cfg = GetEquipCfg(store);
            Assert.Equal(2.0f, cfg.EffectMultipliers["Atk"]);
            Assert.Equal(0.5f, cfg.EffectMultipliers["Def"]);
        }

        [Fact]
        public void Snapshot_NullOrEmpty_WhenNoStateSet()
        {
            // 没有任何配置 + 运行时状态 时,Snapshot 至少返回非 null(序列化空 cfg + 空 deltas)
            // 但绝不抛异常。
            var (module, _, _, _) = BuildModule();
            var snap = module.Snapshot();
            // 默认 EquipItemTypes=[3] / EffectMultipliers={} / appliedDeltas={}
            Assert.NotNull(snap);
            Assert.Contains("equipItemTypes", snap);
            Assert.Contains("effectMultipliers", snap);
            Assert.Contains("appliedDeltas", snap);
        }
    }
}
