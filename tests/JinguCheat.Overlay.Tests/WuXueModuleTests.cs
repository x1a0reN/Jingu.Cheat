using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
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
    // WuXueModule 单元测试 (任务 10.5 / R4.1–R4.9)
    //
    // 覆盖范围:
    //   * 元数据 (Id / DisplayName / AvailableIn / ReadOnlyIn / TickIntervalMs)
    //   * list:catalog 缺失 / SaveData 未就绪 / 类型路由 / equipped 标志位
    //   * unlock-all / unlock-actives / unlock-passives:BatchOperation 路由
    //   * set-exp:happy path / 钳制 / 默认值
    //   * max-learned:仅修改已存在的 key
    //   * equip-active:主动 / 被动类型路由 + 满栏异常 toast
    //   * equip-passive:happy path
    //   * read-all-secrets:三表填充
    //   * unknown op / null req
    // =========================================================================

    /// <summary>模拟 SaveManager 单例。</summary>
    public sealed class FakeSaveManagerForWuXue
    {
        public static FakeSaveManagerForWuXue Instance;
        public FakeSaveDataForWuXue m_saveData;
        public object m_globalData;
    }

    /// <summary>WuXueType 枚举(主动 / 被动)。</summary>
    public enum FakeWuXueType
    {
        Quan = 0,
        Dao = 1,
        Jian = 2,
        Qiang = 3,
        Anqi = 4,
        Qin = 5,
        Passive = 99,
    }

    /// <summary>模拟 WuXueData 静态条目。字段名严格对齐 design.md / 任务 10.5。</summary>
    public sealed class FakeWuXueData
    {
        public string m_name;
        public FakeWuXueType m_type;
    }

    /// <summary>
    /// 模拟 SaveData。字段名严格对齐 design.md:
    ///   * m_wuXueExpDic: R4.3 / R4.4 set-exp / max-learned
    ///   * LearnWuXue(int):  R4.2 / R4.5 / R4.6 unlock-all / unlock-actives / unlock-passives
    ///   * EquipActive(int)/EquipPassive(int): R4.7 / R4.8 装备路由
    ///   * 6 个主动数组 + 1 个被动数组: R4.1 list 中 equipped 判定
    ///   * m_readWuXueHash / m_readDanFangHash / m_readDaZaoHash: R4.9 已读集合
    /// </summary>
    public sealed class FakeSaveDataForWuXue
    {
        public Dictionary<int, int> m_wuXueExpDic = new Dictionary<int, int>();

        // 6 主动 + 1 被动:list 中通过反射枚举聚合 equippedSet。
        public List<int> m_quanActives = new List<int>();
        public List<int> m_daoActives = new List<int>();
        public List<int> m_jianActives = new List<int>();
        public List<int> m_qiangActives = new List<int>();
        public List<int> m_anqiActives = new List<int>();
        public List<int> m_qinActives = new List<int>();
        public List<int> m_passives = new List<int>();

        // R4.9 已读集合(候选字段中第一名)
        public HashSet<int> m_readWuXueHash = new HashSet<int>();
        public HashSet<int> m_readDanFangHash = new HashSet<int>();
        public HashSet<int> m_readDaZaoHash = new HashSet<int>();

        // 调用记录(用于单元测试断言)
        public List<int> LearnCalls = new List<int>();
        public List<int> EquipActiveCalls = new List<int>();
        public List<int> EquipPassiveCalls = new List<int>();

        // 控制 EquipActive / EquipPassive 是否抛"满栏"异常
        public bool ThrowOnEquipActive;
        public bool ThrowOnEquipPassive;
        public string EquipActiveErrorMessage = "active slots full";
        public string EquipPassiveErrorMessage = "passive slots full";

        // 模块按 LearnWuXue / UnlockWuXue 顺序探测,这里只暴露 LearnWuXue。
        public void LearnWuXue(int id) => LearnCalls.Add(id);

        public void EquipActive(int id)
        {
            if (ThrowOnEquipActive) throw new InvalidOperationException(EquipActiveErrorMessage);
            EquipActiveCalls.Add(id);
        }

        public void EquipPassive(int id)
        {
            if (ThrowOnEquipPassive) throw new InvalidOperationException(EquipPassiveErrorMessage);
            EquipPassiveCalls.Add(id);
        }
    }

    public enum FakeWuXueRecoverType { Hp, Mp }
    public enum FakeWuXueEffectId { Atk, Def }
    public enum FakeWuXueSaveEnum { Slot1 }

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class WuXueModuleTests : IDisposable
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

        public WuXueModuleTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_WuXue_" + Guid.NewGuid().ToString("N") + ".json");

            FakeSaveManagerForWuXue.Instance = null;
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
            FakeSaveManagerForWuXue.Instance = null;
        }

        // ---- 工厂 ---------------------------------------------------------

        private (WuXueModule module, CheatContext ctx, ConfigStore store,
                 Dictionary<int, FakeWuXueData> wuxueTable)
            BuildModule(Action<DBLoadCatalog, Dictionary<int, FakeWuXueData>> setup = null)
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSaveManagerForWuXue).FullName,
                recoverTypeName: typeof(FakeWuXueRecoverType).FullName,
                effectIdTypeName: typeof(FakeWuXueEffectId).FullName,
                saveEnumTypeName: typeof(FakeWuXueSaveEnum).FullName);
            var catalog = new DBLoadCatalog(bridge);
            var store = new ConfigStore(_tmpConfigPath);
            store.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            batch.Configure(events, segment: null, log: null, pendingCounter: () => 0);
            var log = new TaggedLogger("WuXueModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, store, hotkeys, ipc, events, batch, log);

            // 默认注入空 fake 表;调用方按需填充。
            var wuxueTable = new Dictionary<int, FakeWuXueData>();
            InjectFakeTable(catalog, WuXueModule.WuXueTableName, wuxueTable);
            setup?.Invoke(catalog, wuxueTable);

            var module = new WuXueModule();
            module.OnRegister(ctx);
            return (module, ctx, store, wuxueTable);
        }

        /// <summary>反射写 DBLoadCatalog._tables[tableName] = fakeDic,让 catalog.Get 命中后短路。</summary>
        private static void InjectFakeTable(DBLoadCatalog catalog, string tableName, IDictionary fakeDic)
        {
            var fi = typeof(DBLoadCatalog).GetField("_tables",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (fi == null) throw new InvalidOperationException("DBLoadCatalog._tables 字段未找到");
            var tables = (System.Collections.IDictionary)fi.GetValue(catalog);
            tables[tableName] = fakeDic;
        }

        private static FakeSaveDataForWuXue ArmFakeSaveData()
        {
            var sd = new FakeSaveDataForWuXue();
            FakeSaveManagerForWuXue.Instance = new FakeSaveManagerForWuXue { m_saveData = sd };
            return sd;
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

            Assert.Equal("wuxue", module.Id);
            Assert.Equal("武学", module.DisplayName);

            // AvailableIn = Field ∪ Minigame, ReadOnlyIn = Combat
            Assert.True(module.AvailableIn.Contains(SessionState.Field));
            Assert.True(module.AvailableIn.Contains(SessionState.Minigame));
            Assert.False(module.AvailableIn.Contains(SessionState.Boot));
            Assert.False(module.AvailableIn.Contains(SessionState.Menu));
            Assert.False(module.AvailableIn.Contains(SessionState.Combat));

            Assert.True(module.ReadOnlyIn.Contains(SessionState.Combat));

            Assert.Equal(0, module.TickIntervalMs);

            var symbols = module.RequiredSymbols;
            Assert.Contains(symbols, s => s.Contains("DBLoad.WuXue"));
            Assert.Contains(symbols, s => s.Contains("m_wuXueExpDic"));
            Assert.Contains(symbols, s => s.Contains("EquipActive"));
            Assert.Contains(symbols, s => s.Contains("EquipPassive"));
        }

        // ============================================================
        // op: list (R4.1)
        // ============================================================

        [Fact]
        public void List_ReturnsAllEntries_WithExpAndLearnedAndEquippedFlags()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_name = "拳法甲", m_type = FakeWuXueType.Quan };
                t[2] = new FakeWuXueData { m_name = "剑法乙", m_type = FakeWuXueType.Jian };
                t[10] = new FakeWuXueData { m_name = "心法", m_type = FakeWuXueType.Passive };
            });
            var sd = ArmFakeSaveData();
            sd.m_wuXueExpDic[1] = 50;          // 已学
            sd.m_wuXueExpDic[2] = 0;           // 学过但 exp=0 → learned=false
            sd.m_quanActives.Add(1);           // id=1 已装备主动
            sd.m_passives.Add(10);             // id=10 已装备被动

            var resp = module.Handle(new CheatRequest("wuxue", "list",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.Equal(3L, data["total"]);
            Assert.Equal(3, items.Count);

            // 由于 type 字符串排序: Jian < Passive < Quan
            var byId = new Dictionary<long, IDictionary<string, object>>();
            foreach (var x in items)
            {
                var d = Assert.IsAssignableFrom<IDictionary<string, object>>(x);
                byId[(long)d["id"]] = d;
            }

            // id=1 (Quan): exp=50, learned=true, equipped=true
            Assert.Equal("拳法甲", byId[1]["name"]);
            Assert.Equal("Quan", byId[1]["type"]);
            Assert.Equal(50L, byId[1]["exp"]);
            Assert.Equal(true, byId[1]["learned"]);
            Assert.Equal(true, byId[1]["equipped"]);

            // id=2 (Jian): exp=0 → learned=false, equipped=false
            Assert.Equal(false, byId[2]["learned"]);
            Assert.Equal(false, byId[2]["equipped"]);

            // id=10 (Passive): equipped=true(在 m_passives 里)
            Assert.Equal("Passive", byId[10]["type"]);
            Assert.Equal(true, byId[10]["equipped"]);
        }

        [Fact]
        public void List_WhenSaveDataMissing_ReturnsCatalogEntriesWithZeroExp()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_name = "甲", m_type = FakeWuXueType.Quan };
            });
            FakeSaveManagerForWuXue.Instance = null;

            var resp = module.Handle(new CheatRequest("wuxue", "list",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            var items = Assert.IsAssignableFrom<IList<object>>(data["items"]);
            Assert.Single(items);
            var only = Assert.IsAssignableFrom<IDictionary<string, object>>(items[0]);
            Assert.Equal(0L, only["exp"]);
            Assert.Equal(false, only["learned"]);
            Assert.Equal(false, only["equipped"]);
        }

        [Fact]
        public void List_WhenCatalogTableMissing_ReturnsReflectionMissing()
        {
            // 注入 catalog 时不放 DBLoad.WuXue,模拟表缺失。
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(bridge,
                saveManagerTypeName: typeof(FakeSaveManagerForWuXue).FullName,
                recoverTypeName: typeof(FakeWuXueRecoverType).FullName,
                effectIdTypeName: typeof(FakeWuXueEffectId).FullName,
                saveEnumTypeName: typeof(FakeWuXueSaveEnum).FullName);
            var catalog = new DBLoadCatalog(bridge);
            var store = new ConfigStore(_tmpConfigPath); store.Load();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            batch.Configure(events, null, null, () => 0);
            var ctx = new CheatContext(bridge, save, catalog, store, new HotkeyProfile(),
                ipc, events, batch, new TaggedLogger("WuXueModuleTests"));
            // 故意把 DBLoad.WuXue 缓存为 null 以模拟表缺失
            var fi = typeof(DBLoadCatalog).GetField("_tables",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            var tables = (System.Collections.IDictionary)fi.GetValue(catalog);
            tables[WuXueModule.WuXueTableName] = null;

            var module = new WuXueModule();
            module.OnRegister(ctx);

            ArmFakeSaveData();
            var resp = module.Handle(new CheatRequest("wuxue", "list",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorReflectionMissing, resp.ErrorCode);
        }

        // ============================================================
        // op: unlock-all (R4.2)
        // ============================================================

        [Fact]
        public void UnlockAll_BatchInvokesLearnWuXueForEveryEntry()
        {
            var (module, ctx, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
                t[2] = new FakeWuXueData { m_type = FakeWuXueType.Passive };
                t[3] = new FakeWuXueData { m_type = FakeWuXueType.Jian };
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "unlock-all",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);
            string batchId = Assert.IsType<string>(data["batchId"]);
            Assert.StartsWith("wuxue-unlock-all-", batchId);

            // 推进 batch:默认每帧 50 step,3 个 id 一帧搞定
            ctx.Batch.Tick();
            ctx.Batch.Tick();

            // 三个 id 都被 LearnWuXue 调到
            Assert.Equal(3, sd.LearnCalls.Count);
            Assert.Contains(1, sd.LearnCalls);
            Assert.Contains(2, sd.LearnCalls);
            Assert.Contains(3, sd.LearnCalls);
        }

        [Fact]
        public void UnlockAll_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
            });
            FakeSaveManagerForWuXue.Instance = null;

            var resp = module.Handle(new CheatRequest("wuxue", "unlock-all",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: unlock-actives / unlock-passives (R4.5 / R4.6)
        // ============================================================

        [Fact]
        public void UnlockActives_OnlyLearnsNonPassiveEntries()
        {
            var (module, ctx, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
                t[2] = new FakeWuXueData { m_type = FakeWuXueType.Jian };
                t[10] = new FakeWuXueData { m_type = FakeWuXueType.Passive };
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "unlock-actives",
                new Dictionary<string, object>(), 1));
            ReadOk(resp);

            ctx.Batch.Tick();

            Assert.Equal(2, sd.LearnCalls.Count);
            Assert.Contains(1, sd.LearnCalls);
            Assert.Contains(2, sd.LearnCalls);
            Assert.DoesNotContain(10, sd.LearnCalls);
        }

        [Fact]
        public void UnlockPassives_OnlyLearnsPassiveEntries()
        {
            var (module, ctx, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
                t[10] = new FakeWuXueData { m_type = FakeWuXueType.Passive };
                t[11] = new FakeWuXueData { m_type = FakeWuXueType.Passive };
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "unlock-passives",
                new Dictionary<string, object>(), 1));
            ReadOk(resp);

            ctx.Batch.Tick();

            Assert.Equal(2, sd.LearnCalls.Count);
            Assert.Contains(10, sd.LearnCalls);
            Assert.Contains(11, sd.LearnCalls);
            Assert.DoesNotContain(1, sd.LearnCalls);
        }

        [Fact]
        public void UnlockPassives_WhenNoPassiveExists_ReturnsReflectionMissing()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
                t[2] = new FakeWuXueData { m_type = FakeWuXueType.Jian };
            });
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "unlock-passives",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorReflectionMissing, resp.ErrorCode);
        }

        // ============================================================
        // op: set-exp (R4.3)
        // ============================================================

        [Fact]
        public void SetExp_HappyPath_WritesValueClampedToRange()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "set-exp",
                new Dictionary<string, object> { { "wuxueId", 1L }, { "exp", 12345L } }, 1));
            var data = ReadOk(resp);

            Assert.Equal(1L, data["wuxueId"]);
            Assert.Equal(12345L, data["exp"]);
            Assert.Equal(false, data["clamped"]);
            Assert.Equal(12345, sd.m_wuXueExpDic[1]);
        }

        [Theory]
        [InlineData(-100, 0, true)]            // 钳到下限
        [InlineData(0, 0, false)]              // 边界
        [InlineData(WuXueModule.ExpMax, WuXueModule.ExpMax, false)]
        [InlineData(99999999, WuXueModule.ExpMax, true)]   // 钳到上限
        public void SetExp_ClampsValue(int input, int expected, bool clamped)
        {
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "set-exp",
                new Dictionary<string, object> { { "wuxueId", 7L }, { "exp", (long)input } }, 1));
            var data = ReadOk(resp);

            Assert.Equal((long)expected, data["exp"]);
            Assert.Equal(clamped, data["clamped"]);
            Assert.Equal(expected, sd.m_wuXueExpDic[7]);
        }

        [Fact]
        public void SetExp_NoExpArg_UsesDefaultFromConfig()
        {
            var (module, _, store, _) = BuildModule();
            var sd = ArmFakeSaveData();

            // 改 default 让断言更显然
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            if (profile.Modules == null) profile.Modules = new ModuleConfigs();
            if (profile.Modules.WuXue == null) profile.Modules.WuXue = new WuXueConfig();
            profile.Modules.WuXue.DefaultExpValue = 88888;

            var resp = module.Handle(new CheatRequest("wuxue", "set-exp",
                new Dictionary<string, object> { { "wuxueId", 5L } }, 1));
            var data = ReadOk(resp);

            Assert.Equal(88888L, data["exp"]);
            Assert.Equal(88888, sd.m_wuXueExpDic[5]);
        }

        [Fact]
        public void SetExp_MissingWuxueId_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "set-exp",
                new Dictionary<string, object> { { "exp", 100L } }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void SetExp_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForWuXue.Instance = null;

            var resp = module.Handle(new CheatRequest("wuxue", "set-exp",
                new Dictionary<string, object> { { "wuxueId", 1L }, { "exp", 100L } }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: max-learned (R4.4)
        // ============================================================

        [Fact]
        public void MaxLearned_OnlyUpdatesExistingKeys_NotInsertNewOnes()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
                t[2] = new FakeWuXueData { m_type = FakeWuXueType.Jian };
                t[3] = new FakeWuXueData { m_type = FakeWuXueType.Passive };
            });
            var sd = ArmFakeSaveData();
            // 只学过 id=1 / id=2;id=3 没条目 → 不应被插入
            sd.m_wuXueExpDic[1] = 100;
            sd.m_wuXueExpDic[2] = 50;

            var resp = module.Handle(new CheatRequest("wuxue", "max-learned",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            Assert.Equal(2L, data["updated"]);
            Assert.Equal(0L, data["failed"]);
            Assert.Equal((long)WuXueModule.ExpMax, data["exp"]);

            Assert.Equal(WuXueModule.ExpMax, sd.m_wuXueExpDic[1]);
            Assert.Equal(WuXueModule.ExpMax, sd.m_wuXueExpDic[2]);
            Assert.False(sd.m_wuXueExpDic.ContainsKey(3));
        }

        [Fact]
        public void MaxLearned_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForWuXue.Instance = null;

            var resp = module.Handle(new CheatRequest("wuxue", "max-learned",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: equip-active (R4.7) — 类型路由
        // ============================================================

        [Fact]
        public void EquipActive_WhenWuXueIsActive_CallsEquipActive()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "equip-active",
                new Dictionary<string, object> { { "wuxueId", 1L } }, 1));
            var data = ReadOk(resp);

            Assert.Equal(1L, data["wuxueId"]);
            Assert.Equal(WuXueModule.EquipActiveMethodName, data["method"]);
            Assert.Equal("Quan", data["type"]);
            Assert.Equal(new[] { 1 }, sd.EquipActiveCalls);
            Assert.Empty(sd.EquipPassiveCalls);
        }

        [Fact]
        public void EquipActive_WhenWuXueIsPassive_RoutesToEquipPassive()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[10] = new FakeWuXueData { m_type = FakeWuXueType.Passive };
            });
            var sd = ArmFakeSaveData();

            // R4.7 明确"被动技 → 调 SaveData.EquipPassive(wuxueId)"
            var resp = module.Handle(new CheatRequest("wuxue", "equip-active",
                new Dictionary<string, object> { { "wuxueId", 10L } }, 1));
            var data = ReadOk(resp);

            Assert.Equal(WuXueModule.EquipPassiveMethodName, data["method"]);
            Assert.Equal("Passive", data["type"]);
            Assert.Equal(new[] { 10 }, sd.EquipPassiveCalls);
            Assert.Empty(sd.EquipActiveCalls);
        }

        [Fact]
        public void EquipActive_WhenSlotsFull_ReturnsBadRequestWithToast()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
            });
            var sd = ArmFakeSaveData();
            sd.ThrowOnEquipActive = true;
            sd.EquipActiveErrorMessage = "active slots full";

            var resp = module.Handle(new CheatRequest("wuxue", "equip-active",
                new Dictionary<string, object> { { "wuxueId", 1L } }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            Assert.Contains("主动技栏位已满", resp.ErrorMessage);
        }

        [Fact]
        public void EquipActive_WhenPassiveSlotsFull_ReturnsBadRequestWithPassiveToast()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[10] = new FakeWuXueData { m_type = FakeWuXueType.Passive };
            });
            var sd = ArmFakeSaveData();
            sd.ThrowOnEquipPassive = true;

            var resp = module.Handle(new CheatRequest("wuxue", "equip-active",
                new Dictionary<string, object> { { "wuxueId", 10L } }, 1));
            Assert.False(resp.IsOk);
            Assert.Contains("被动技栏位已满", resp.ErrorMessage);
        }

        [Fact]
        public void EquipActive_MissingWuxueId_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "equip-active",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void EquipActive_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForWuXue.Instance = null;

            var resp = module.Handle(new CheatRequest("wuxue", "equip-active",
                new Dictionary<string, object> { { "wuxueId", 1L } }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        [Fact]
        public void EquipActive_WhenTypeMissing_FallsBackToActiveRoute()
        {
            // catalog 里没有该 wuxueId(模拟表数据缺失) → 模块按主动处理(默认安全 fallback)
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "equip-active",
                new Dictionary<string, object> { { "wuxueId", 99L } }, 1));
            var data = ReadOk(resp);

            Assert.Equal(WuXueModule.EquipActiveMethodName, data["method"]);
            Assert.Equal(new[] { 99 }, sd.EquipActiveCalls);
        }

        // ============================================================
        // op: equip-passive (R4.8)
        // ============================================================

        [Fact]
        public void EquipPassive_HappyPath_AlwaysCallsEquipPassive()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                // 即使该 wuxueId 在 catalog 里被标为 Quan,equip-passive 仍走 EquipPassive。
                t[5] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "equip-passive",
                new Dictionary<string, object> { { "wuxueId", 5L } }, 1));
            var data = ReadOk(resp);

            Assert.Equal(WuXueModule.EquipPassiveMethodName, data["method"]);
            Assert.Equal(new[] { 5 }, sd.EquipPassiveCalls);
            Assert.Empty(sd.EquipActiveCalls);
        }

        [Fact]
        public void EquipPassive_MissingWuxueId_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "equip-passive",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void EquipPassive_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForWuXue.Instance = null;

            var resp = module.Handle(new CheatRequest("wuxue", "equip-passive",
                new Dictionary<string, object> { { "wuxueId", 1L } }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: read-all-secrets (R4.9)
        // ============================================================

        [Fact]
        public void ReadAllSecrets_FillsWuXueDanFangAndDaZaoHashes()
        {
            // 三表各放 2 条
            var dfTable = new Dictionary<int, FakeWuXueData>();   // value 类型不要紧;只用 keys
            var dzTable = new Dictionary<int, FakeWuXueData>();
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
                t[2] = new FakeWuXueData { m_type = FakeWuXueType.Jian };
                dfTable[10] = new FakeWuXueData();
                dfTable[11] = new FakeWuXueData();
                dzTable[20] = new FakeWuXueData();
                InjectFakeTable(cat, WuXueModule.DanFangTableName, dfTable);
                InjectFakeTable(cat, WuXueModule.DaZaoTableName, dzTable);
            });
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("wuxue", "read-all-secrets",
                new Dictionary<string, object>(), 1));
            var data = ReadOk(resp);

            // 1) WuXue 集合
            Assert.Contains(1, sd.m_readWuXueHash);
            Assert.Contains(2, sd.m_readWuXueHash);
            // 2) DanFang 集合
            Assert.Contains(10, sd.m_readDanFangHash);
            Assert.Contains(11, sd.m_readDanFangHash);
            // 3) DaZao 集合
            Assert.Contains(20, sd.m_readDaZaoHash);

            var wuxueObj = Assert.IsAssignableFrom<IDictionary<string, object>>(data["wuxue"]);
            Assert.Equal(2L, wuxueObj["wrote"]);
            Assert.Equal("m_readWuXueHash", wuxueObj["strategy"]);

            var dfObj = Assert.IsAssignableFrom<IDictionary<string, object>>(data["danfang"]);
            Assert.Equal(2L, dfObj["wrote"]);

            var dzObj = Assert.IsAssignableFrom<IDictionary<string, object>>(data["dazao"]);
            Assert.Equal(1L, dzObj["wrote"]);
        }

        [Fact]
        public void ReadAllSecrets_WhenAllFieldsMissing_ReturnsReflectionMissing()
        {
            var (module, _, _, _) = BuildModule((cat, t) =>
            {
                t[1] = new FakeWuXueData { m_type = FakeWuXueType.Quan };
                InjectFakeTable(cat, WuXueModule.DanFangTableName,
                    new Dictionary<int, FakeWuXueData>());
                InjectFakeTable(cat, WuXueModule.DaZaoTableName,
                    new Dictionary<int, FakeWuXueData>());
            });
            var sd = ArmFakeSaveData();
            // 把三个候选字段全部置 null,模拟"该游戏版本不支持秘籍已读集合"
            sd.m_readWuXueHash = null;
            sd.m_readDanFangHash = null;
            sd.m_readDaZaoHash = null;

            var resp = module.Handle(new CheatRequest("wuxue", "read-all-secrets",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorReflectionMissing, resp.ErrorCode);
        }

        [Fact]
        public void ReadAllSecrets_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForWuXue.Instance = null;

            var resp = module.Handle(new CheatRequest("wuxue", "read-all-secrets",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // 错误路径
        // ============================================================

        [Fact]
        public void Handle_UnknownOp_ReturnsOpNotFound()
        {
            var (module, _, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("wuxue", "no-such-op",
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
        // Snapshot:本模块无可变运行时状态,基类默认 null
        // ============================================================

        [Fact]
        public void Snapshot_ReturnsNull_PerDesign()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            // 走 happy path 的 op 不应该改变 Snapshot 行为(基类默认 null)。
            module.Handle(new CheatRequest("wuxue", "set-exp",
                new Dictionary<string, object> { { "wuxueId", 1L }, { "exp", 100L } }, 1));

            Assert.Null(module.Snapshot());
        }

        [Fact]
        public void Restore_NullOrEmpty_NoOp()
        {
            var (module, _, _, _) = BuildModule();
            // 基类默认 Restore 是 no-op,任意输入均不抛异常
            Assert.Null(Record.Exception(() => module.Restore(null)));
            Assert.Null(Record.Exception(() => module.Restore(string.Empty)));
            Assert.Null(Record.Exception(() => module.Restore("not json")));
        }
    }
}
