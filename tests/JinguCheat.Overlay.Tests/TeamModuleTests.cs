using System;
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
    // TeamModule 单元测试(任务 10.2, 覆盖 R3.1–R3.8)
    //
    // 设计要点:
    //   1) Fake 类型独立命名前缀 ForTeam, 避免与其他模块测试串扰。
    //   2) 同步派发器 (action => action()): 让 SetCharacterInfo 等 Invoke 立即生效。
    //   3) ConfigStore 走临时文件 + Load() 让 Profiles[default] 就绪。
    //   4) DBLoadCatalog 通过 ResolveType 解析"DBLoad.Character"假表 → 通过反射读 m_dic。
    //      这里直接构造 FakeCharacterTableForTeam(static) 把 m_dic 暴露成 Dictionary<int, ...>。
    //   5) BatchOperationRunner 在 recruit-all 路径上仅断言"Submit 成功 + queue 长度变化",
    //      不真正驱动 Tick 推进 step（避免对运行时的依赖）。
    // =========================================================================

    /// <summary>模拟 SaveManager 单例。</summary>
    public sealed class FakeSaveManagerForTeam
    {
        public static FakeSaveManagerForTeam Instance;
        public FakeSaveDataForTeam m_saveData;
        public object m_globalData;
    }

    /// <summary>模拟 SaveData,字段名严格对齐 design.md。</summary>
    public sealed class FakeSaveDataForTeam
    {
        // m_path:reset-team 走存档备份时会读这个字段
        public string m_path;

        // 队员字典:key=CharacterId,value=FakeCharacterForTeam
        public Dictionary<int, FakeCharacterForTeam> m_characterDic = new Dictionary<int, FakeCharacterForTeam>();

        // SaveManagerWrapper.LeaderId 兼容字段+属性两种暴露;这里用字段。
        public int m_leaderId;

        // SetCharacterInfo 调用记录(R3.2 / R3.3 / R3.5 / R3.6)
        public List<(int id, float hp, float mp)> SetCharacterInfoCalls = new List<(int, float, float)>();

        public void SetCharacterInfo(int id, float hpPer, float mpPer)
        {
            SetCharacterInfoCalls.Add((id, hpPer, mpPer));
            if (!m_characterDic.TryGetValue(id, out var info))
            {
                info = new FakeCharacterForTeam();
                m_characterDic[id] = info;
            }
            // 模拟游戏行为:把百分比写到 m_hp / m_mp
            info.m_hp = hpPer;
            info.m_mp = mpPer;
        }
    }

    /// <summary>模拟队员对象。</summary>
    public sealed class FakeCharacterForTeam
    {
        // m_hp / m_mp / m_jingLi:LockAllHp 写回的目标字段
        public float m_hp;
        public float m_mp;
        public float m_jingLi;
    }

    /// <summary>占位 RecoverType / EffectId / SaveEnum,SaveManagerWrapper 默认构造路径需要它们解析。</summary>
    public enum FakeTeamRecoverType { Hp, Mp, JingLi }
    public enum FakeTeamEffectId { Atk, Def, Crt }
    public enum FakeTeamSaveEnum { Slot1, Slot2 }

    /// <summary>
    /// 模拟 DBLoad.Character 静态表。DBLoadCatalog 通过反射 m_dic 字段拿到字典引用。
    /// 字段名/字段类型严格匹配 catalog 的预期(public/non-public 静态字段都接受)。
    /// </summary>
    public static class FakeCharacterTableForTeam
    {
        public static Dictionary<int, FakeCharacterDataForTeam> m_dic = new Dictionary<int, FakeCharacterDataForTeam>();
    }

    /// <summary>角色静态数据(catalog 用 list 投影时取的字段:m_name / m_quality 等)。</summary>
    public sealed class FakeCharacterDataForTeam
    {
        public string m_name;
        public int m_quality;
        public int m_maxHp;
        public int m_maxMp;
        public int m_atk;
        public int m_def;
        public int m_speed;
    }

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class TeamModuleTests : IDisposable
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

        public TeamModuleTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_Team_" + Guid.NewGuid().ToString("N") + ".json");
            _tmpGameRoot = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_TeamGameRoot_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tmpGameRoot);

            FakeSaveManagerForTeam.Instance = null;
            FakeCharacterTableForTeam.m_dic.Clear();
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
            try { if (Directory.Exists(_tmpGameRoot)) Directory.Delete(_tmpGameRoot, recursive: true); } catch { /* ignore */ }
            FakeSaveManagerForTeam.Instance = null;
            FakeCharacterTableForTeam.m_dic.Clear();
        }

        // ---- 工厂 ---------------------------------------------------------

        private (TeamModule module, CheatContext ctx, ConfigStore store, BatchOperationRunner batch)
            BuildModule()
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSaveManagerForTeam).FullName,
                recoverTypeName: typeof(FakeTeamRecoverType).FullName,
                effectIdTypeName: typeof(FakeTeamEffectId).FullName,
                saveEnumTypeName: typeof(FakeTeamSaveEnum).FullName);
            var catalog = new DBLoadCatalog(bridge);
            var store = new ConfigStore(_tmpConfigPath);
            store.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            // 注入 stub 让 BatchOperationRunner 不依赖 Unity MainThreadDispatcher
            batch.Configure(events, segment: null, log: null, pendingCounter: () => 0);
            var log = new TaggedLogger("TeamModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, store, hotkeys, ipc, events, batch, log);

            // 把 catalog 内部 _tables 字典补一条:把 DBLoad.Character 名映射到 FakeCharacterTableForTeam。
            // DBLoadCatalog.Get 会通过 ReflectionCache.ResolveType("DBLoad.Character") 解析,
            // 而我们想让它命中 FakeCharacterTableForTeam 类型 —— 反射缓存按"全名"查,
            // 这里走"prefix"覆盖:把 catalog 的 _tables[..] 直接预填 m_dic 引用。
            InjectFakeCharacterTable(catalog);

            var module = new TeamModule
            {
                GameRootProvider = () => _tmpGameRoot,
                NowProvider = () => new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Local),
            };
            module.OnRegister(ctx);
            return (module, ctx, store, batch);
        }

        /// <summary>
        /// 通过反射把 DBLoadCatalog._tables 字典预填 "DBLoad.Character" → FakeCharacterTableForTeam.m_dic。
        /// catalog 的 Get 在 _tables.TryGetValue 命中后直接返回缓存的 IDictionary,不再走类型解析。
        /// </summary>
        private static void InjectFakeCharacterTable(DBLoadCatalog catalog)
        {
            var fi = typeof(DBLoadCatalog).GetField("_tables",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (fi == null) throw new InvalidOperationException("DBLoadCatalog._tables 字段未找到");
            var tables = (System.Collections.IDictionary)fi.GetValue(catalog);
            tables[TeamModule.CharacterTableName] = FakeCharacterTableForTeam.m_dic;
        }

        private static FakeSaveDataForTeam ArmFakeSaveData(int leaderId = 0)
        {
            var sd = new FakeSaveDataForTeam { m_leaderId = leaderId };
            FakeSaveManagerForTeam.Instance = new FakeSaveManagerForTeam
            {
                m_saveData = sd,
            };
            return sd;
        }

        private static TeamConfig GetTeamCfg(ConfigStore store)
        {
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            if (profile.Modules == null) profile.Modules = new ModuleConfigs();
            if (profile.Modules.Team == null) profile.Modules.Team = new TeamConfig();
            return profile.Modules.Team;
        }

        // ============================================================
        // 元数据
        // ============================================================

        [Fact]
        public void Metadata_MatchesDesignSection5()
        {
            var (module, _, _, _) = BuildModule();

            Assert.Equal("team", module.Id);
            Assert.Equal("队友养成", module.DisplayName);

            // AvailableIn = Field ∪ Minigame, ReadOnlyIn = Combat
            Assert.True(module.AvailableIn.Contains(SessionState.Field));
            Assert.True(module.AvailableIn.Contains(SessionState.Minigame));
            Assert.False(module.AvailableIn.Contains(SessionState.Boot));
            Assert.False(module.AvailableIn.Contains(SessionState.Menu));
            Assert.False(module.AvailableIn.Contains(SessionState.Combat));

            Assert.True(module.ReadOnlyIn.Contains(SessionState.Combat));
            Assert.False(module.ReadOnlyIn.Contains(SessionState.Field));

            // TickIntervalMs 始终返回 1000(任务说明:不论 LockAllHp 是否启用都返回 1000)
            Assert.Equal(TeamModule.LockAllHpTickIntervalMs, module.TickIntervalMs);
            Assert.NotEmpty(module.RequiredSymbols);
        }

        // ============================================================
        // op: list (R3.1)
        // ============================================================

        [Fact]
        public void List_WhenNotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForTeam.Instance = null;

            var resp = module.Handle(new CheatRequest("team", "list",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        [Fact]
        public void List_ReturnsCharacterDicSortedById_WithCatalogJoin()
        {
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData(leaderId: 100);
            sd.m_characterDic[200] = new FakeCharacterForTeam { m_hp = 0.5f, m_mp = 0.6f };
            sd.m_characterDic[100] = new FakeCharacterForTeam { m_hp = 1.0f, m_mp = 1.0f };
            sd.m_characterDic[150] = new FakeCharacterForTeam { m_hp = 0.3f, m_mp = 0.4f };

            FakeCharacterTableForTeam.m_dic[100] = new FakeCharacterDataForTeam { m_name = "李逍遥", m_quality = 5 };
            FakeCharacterTableForTeam.m_dic[150] = new FakeCharacterDataForTeam { m_name = "赵灵儿", m_quality = 4 };
            // 200 故意不放,验证 catalog 缺失时 name/quality 为 null

            var resp = module.Handle(new CheatRequest("team", "list",
                new Dictionary<string, object>(), 1));

            Assert.True(resp.IsOk);
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            Assert.Equal(100L, data["leaderId"]);
            Assert.Equal(3L, data["count"]);

            var members = Assert.IsAssignableFrom<IList<object>>(data["members"]);
            Assert.Equal(3, members.Count);

            // 升序:100 → 150 → 200
            var first = Assert.IsAssignableFrom<IDictionary<string, object>>(members[0]);
            var second = Assert.IsAssignableFrom<IDictionary<string, object>>(members[1]);
            var third = Assert.IsAssignableFrom<IDictionary<string, object>>(members[2]);

            Assert.Equal(100L, first["id"]);
            Assert.Equal(true, first["isLeader"]);
            Assert.Equal(1.0d, (double)first["hp"]);
            Assert.Equal("李逍遥", first["name"]);
            Assert.Equal(5L, first["quality"]);

            Assert.Equal(150L, second["id"]);
            Assert.Equal(false, second["isLeader"]);
            Assert.Equal("赵灵儿", second["name"]);

            Assert.Equal(200L, third["id"]);
            Assert.Null(third["name"]);     // catalog 不含 200,name=null
            Assert.Null(third["quality"]);
        }

        [Fact]
        public void List_WhenCharacterDicEmpty_ReturnsEmptyMembers()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("team", "list",
                new Dictionary<string, object>(), 1));

            Assert.True(resp.IsOk);
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            Assert.Equal(0L, data["count"]);
            var members = Assert.IsAssignableFrom<IList<object>>(data["members"]);
            Assert.Empty(members);
        }

        // ============================================================
        // op: heal-one (R3.2)
        // ============================================================

        [Fact]
        public void HealOne_CallsSetCharacterInfoWithFullPercent()
        {
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_characterDic[42] = new FakeCharacterForTeam { m_hp = 0.1f, m_mp = 0.2f };

            var resp = module.Handle(new CheatRequest("team", "heal-one",
                new Dictionary<string, object> { { "characterId", 42L } }, 1));

            Assert.True(resp.IsOk);
            var call = Assert.Single(sd.SetCharacterInfoCalls);
            Assert.Equal((42, 1.0f, 1.0f), call);
            Assert.Equal(1.0f, sd.m_characterDic[42].m_hp);
            Assert.Equal(1.0f, sd.m_characterDic[42].m_mp);
        }

        [Fact]
        public void HealOne_MissingCharacterId_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("team", "heal-one",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void HealOne_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForTeam.Instance = null;

            var resp = module.Handle(new CheatRequest("team", "heal-one",
                new Dictionary<string, object> { { "characterId", 1L } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: heal-all (R3.3)
        // ============================================================

        [Fact]
        public void HealAll_IteratesAllKeysAndAggregatesCounts()
        {
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_characterDic[1] = new FakeCharacterForTeam { m_hp = 0.1f };
            sd.m_characterDic[2] = new FakeCharacterForTeam { m_hp = 0.2f };
            sd.m_characterDic[3] = new FakeCharacterForTeam { m_hp = 0.3f };

            var resp = module.Handle(new CheatRequest("team", "heal-all",
                new Dictionary<string, object>(), 1));

            Assert.True(resp.IsOk);
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            Assert.Equal(3L, data["succeeded"]);
            Assert.Equal(0L, data["failed"]);

            // 三个 key 都被调用
            Assert.Equal(3, sd.SetCharacterInfoCalls.Count);
            Assert.All(sd.m_characterDic.Values, v =>
            {
                Assert.Equal(1.0f, v.m_hp);
                Assert.Equal(1.0f, v.m_mp);
            });
        }

        [Fact]
        public void HealAll_EmptyDic_ReturnsZeroCounts()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("team", "heal-all",
                new Dictionary<string, object>(), 1));

            Assert.True(resp.IsOk);
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            Assert.Equal(0L, data["succeeded"]);
            Assert.Equal(0L, data["failed"]);
        }

        // ============================================================
        // op: lock-all-hp (R3.4)
        // ============================================================

        [Fact]
        public void LockAllHp_OnlyChangesConfig_NotSaveData()
        {
            var (module, _, store, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_characterDic[1] = new FakeCharacterForTeam { m_hp = 0.5f };

            var resp = module.Handle(new CheatRequest("team", "lock-all-hp",
                new Dictionary<string, object> { { "enabled", true } }, 1));

            Assert.True(resp.IsOk);
            Assert.True(GetTeamCfg(store).LockAllHp);
            // 不直接写 SaveData
            Assert.Equal(0.5f, sd.m_characterDic[1].m_hp);
        }

        [Fact]
        public void LockAllHp_MissingEnabled_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();

            var resp = module.Handle(new CheatRequest("team", "lock-all-hp",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void LockAllHp_TogglingFlipsState()
        {
            var (module, _, store, _) = BuildModule();
            ArmFakeSaveData();

            module.Handle(new CheatRequest("team", "lock-all-hp",
                new Dictionary<string, object> { { "enabled", true } }, 1));
            Assert.True(GetTeamCfg(store).LockAllHp);

            module.Handle(new CheatRequest("team", "lock-all-hp",
                new Dictionary<string, object> { { "enabled", false } }, 2));
            Assert.False(GetTeamCfg(store).LockAllHp);
        }

        // ============================================================
        // op: recruit-one (R3.5)
        // ============================================================

        [Fact]
        public void RecruitOne_ValidId_CallsSetCharacterInfo()
        {
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();
            FakeCharacterTableForTeam.m_dic[777] = new FakeCharacterDataForTeam { m_name = "新队友" };

            var resp = module.Handle(new CheatRequest("team", "recruit-one",
                new Dictionary<string, object> { { "characterId", 777L } }, 1));

            Assert.True(resp.IsOk);
            var call = Assert.Single(sd.SetCharacterInfoCalls);
            Assert.Equal(777, call.id);
            // 字典里现在有 777 这条
            Assert.True(sd.m_characterDic.ContainsKey(777));
        }

        [Fact]
        public void RecruitOne_UnknownId_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();
            // FakeCharacterTableForTeam.m_dic 中不放 999

            var resp = module.Handle(new CheatRequest("team", "recruit-one",
                new Dictionary<string, object> { { "characterId", 999L } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            Assert.Contains("999", resp.ErrorMessage);
        }

        [Fact]
        public void RecruitOne_MissingCharacterId_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("team", "recruit-one",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: recruit-all (R3.6) — 仅断言 BatchOperation 已 Submit
        // ============================================================

        [Fact]
        public void RecruitAll_SubmitsBatchOperation()
        {
            var (module, _, _, batch) = BuildModule();
            ArmFakeSaveData();
            FakeCharacterTableForTeam.m_dic[1] = new FakeCharacterDataForTeam();
            FakeCharacterTableForTeam.m_dic[2] = new FakeCharacterDataForTeam();
            FakeCharacterTableForTeam.m_dic[3] = new FakeCharacterDataForTeam();

            int pendingBefore = batch.PendingCount;

            var resp = module.Handle(new CheatRequest("team", "recruit-all",
                new Dictionary<string, object>(), 1));

            Assert.True(resp.IsOk);
            // 响应载荷里包含 batchId
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            Assert.True(data.ContainsKey("batchId"));
            Assert.False(string.IsNullOrEmpty(data["batchId"] as string));

            // 队列长度 +1
            Assert.Equal(pendingBefore + 1, batch.PendingCount);
        }

        [Fact]
        public void RecruitAll_NoCatalog_ReturnsReflectionMissing()
        {
            // 不通过 BuildModule 注入 fake catalog, 直接用最小依赖手搓
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSaveManagerForTeam).FullName,
                recoverTypeName: typeof(FakeTeamRecoverType).FullName,
                effectIdTypeName: typeof(FakeTeamEffectId).FullName,
                saveEnumTypeName: typeof(FakeTeamSaveEnum).FullName);
            var catalog = new DBLoadCatalog(bridge);   // 不注入 FakeCharacterTable
            var store = new ConfigStore(_tmpConfigPath);
            store.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            batch.Configure(events, segment: null, log: null, pendingCounter: () => 0);
            var log = new TaggedLogger("TeamModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, store, hotkeys, ipc, events, batch, log);
            var module = new TeamModule { GameRootProvider = () => _tmpGameRoot };
            module.OnRegister(ctx);
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("team", "recruit-all",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorReflectionMissing, resp.ErrorCode);
        }

        // ============================================================
        // op: reset-team (R3.7)
        // ============================================================

        [Fact]
        public void ResetTeam_WithoutConfirm_ReturnsBadRequest()
        {
            var (module, _, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("team", "reset-team",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void ResetTeam_WithConfirm_KeepsLeaderAndBackupsSave()
        {
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData(leaderId: 100);
            // 写一个临时存档文件,reset-team 会把它复制到 _tmpGameRoot/JinguCheat/SaveBackup
            string saveFile = Path.Combine(_tmpGameRoot, "save_001.dat");
            File.WriteAllText(saveFile, "{\"m_leaderId\":100}");
            sd.m_path = saveFile;

            sd.m_characterDic[100] = new FakeCharacterForTeam { m_hp = 0.5f }; // leader
            sd.m_characterDic[101] = new FakeCharacterForTeam { m_hp = 0.6f };
            sd.m_characterDic[102] = new FakeCharacterForTeam { m_hp = 0.7f };

            var resp = module.Handle(new CheatRequest("team", "reset-team",
                new Dictionary<string, object> { { "confirm", true } }, 1));

            Assert.True(resp.IsOk);
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            Assert.Equal(100L, data["leaderId"]);
            Assert.Equal(3L, data["removed"]);
            Assert.Equal(1L, data["remaining"]);

            // 字典里只剩 leader,且 leader 被 SetCharacterInfo 满血
            Assert.Single(sd.m_characterDic);
            Assert.True(sd.m_characterDic.ContainsKey(100));
            Assert.Equal(1.0f, sd.m_characterDic[100].m_hp);
            Assert.Equal(1.0f, sd.m_characterDic[100].m_mp);

            // 备份文件已生成
            string backupDir = Path.Combine(_tmpGameRoot, TeamModule.BackupSubDir);
            Assert.True(Directory.Exists(backupDir));
            var backups = Directory.GetFiles(backupDir);
            Assert.Single(backups);
            Assert.Contains("save_001.dat_20240102_030405.bak", backups[0]);

            // 响应载荷的 backup 字段包含路径
            Assert.NotNull(data["backup"]);
            Assert.Contains(".bak", (string)data["backup"]);
        }

        [Fact]
        public void ResetTeam_NotReady_ReturnsSessionForbidden()
        {
            var (module, _, _, _) = BuildModule();
            FakeSaveManagerForTeam.Instance = null;

            var resp = module.Handle(new CheatRequest("team", "reset-team",
                new Dictionary<string, object> { { "confirm", true } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // Tick: LockAllHp 启用时把 m_hp 写回 1.0 (R3.4)
        // ============================================================

        [Fact]
        public void Tick_LockAllHpEnabled_WritesHpBackToOne()
        {
            var (module, _, store, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_characterDic[1] = new FakeCharacterForTeam { m_hp = 0.1f };
            sd.m_characterDic[2] = new FakeCharacterForTeam { m_hp = 0.2f };

            GetTeamCfg(store).LockAllHp = true;

            module.Tick(0L);

            Assert.Equal(1.0f, sd.m_characterDic[1].m_hp);
            Assert.Equal(1.0f, sd.m_characterDic[2].m_hp);
        }

        [Fact]
        public void Tick_LockAllHpDisabled_DoesNotWriteHp()
        {
            var (module, _, _, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_characterDic[1] = new FakeCharacterForTeam { m_hp = 0.1f };

            // LockAllHp = false (默认)
            module.Tick(0L);

            Assert.Equal(0.1f, sd.m_characterDic[1].m_hp);
        }

        [Fact]
        public void Tick_WhenSaveDataNull_NoSideEffectAndNoException()
        {
            var (module, _, store, _) = BuildModule();
            FakeSaveManagerForTeam.Instance = null;

            // 即使开关打开也不应抛
            GetTeamCfg(store).LockAllHp = true;

            var ex = Record.Exception(() => module.Tick(0L));
            Assert.Null(ex);
        }

        [Fact]
        public void Tick_EmptyCharacterDic_NoSideEffect()
        {
            var (module, _, store, _) = BuildModule();
            ArmFakeSaveData();
            GetTeamCfg(store).LockAllHp = true;

            var ex = Record.Exception(() => module.Tick(0L));
            Assert.Null(ex);
        }

        // ============================================================
        // Snapshot / Restore: ProfileManager 切换路径
        // ============================================================

        [Fact]
        public void Snapshot_RoundTrip_RestoresLockAllHp()
        {
            var (module, _, store, _) = BuildModule();
            ArmFakeSaveData();
            GetTeamCfg(store).LockAllHp = true;

            string snap = module.Snapshot();
            Assert.False(string.IsNullOrEmpty(snap));

            // 重置后 Restore
            GetTeamCfg(store).LockAllHp = false;
            module.Restore(snap);

            Assert.True(GetTeamCfg(store).LockAllHp);
        }

        [Fact]
        public void Restore_NullOrEmpty_NoOp()
        {
            var (module, _, _, _) = BuildModule();
            var ex1 = Record.Exception(() => module.Restore(null));
            var ex2 = Record.Exception(() => module.Restore(""));
            Assert.Null(ex1);
            Assert.Null(ex2);
        }

        [Fact]
        public void Restore_BrokenJson_NoOp()
        {
            var (module, _, _, _) = BuildModule();
            var ex = Record.Exception(() => module.Restore("{not valid json"));
            Assert.Null(ex);
        }

        // ============================================================
        // 通用错误路径
        // ============================================================

        [Fact]
        public void Handle_UnknownOp_ReturnsOpNotFound()
        {
            var (module, _, _, _) = BuildModule();

            var resp = module.Handle(new CheatRequest("team", "no-such-op",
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
    }
}
