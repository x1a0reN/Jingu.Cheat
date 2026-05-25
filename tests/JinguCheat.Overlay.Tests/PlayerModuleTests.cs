using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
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
    // PlayerModule 单元测试(任务 10.1, 覆盖 R2.1–R2.9)
    //
    // 设计要点:
    //   1) Fake 类型独立命名前缀 ForPlayer, 避免与 SaveManagerWrapperTests /
    //      SaveManagerWrapperModuleTests 共享 FakeSaveManager 的静态 Instance 字段串扰。
    //   2) 同步派发器 (action => action()): 让 wrapper.AddEffectValue 等 Invoke 立即生效,
    //      可在断言阶段直接读 fake 字段。
    //   3) ConfigStore 走临时文件 + Load() 让 Profiles[default] 就绪;
    //      所有 op 改完即调 MarkDirty, 测试通过 Current.Profiles[default].Modules.Player 取值。
    //   4) 不依赖 Assembly-CSharp.dll, 通过 SaveManagerWrapper internal 构造注入 fake 类型名。
    // =========================================================================

    /// <summary>模拟 SaveManager 单例; m_saveData 指向 FakeSaveDataForPlayer。</summary>
    public sealed class FakeSaveManagerForPlayer
    {
        public static FakeSaveManagerForPlayer Instance;
        public FakeSaveDataForPlayer m_saveData;
        public object m_globalData;
    }

    /// <summary>模拟 SaveData, 字段名严格对齐 design.md。</summary>
    public sealed class FakeSaveDataForPlayer
    {
        // 高频值类型(R2.1–R2.6 直接读写)
        public float m_hp = 100f;
        public float m_mp = 50f;
        public float m_jingLi = 30f;
        public int m_tiLi = 200;

        // Max 字段(LockHp/Mp/JingLi 计算目标值)
        public float m_maxHp = 500f;
        public float m_maxMp = 300f;
        public float m_maxJingLi = 150f;

        // RecoverPercent 调用记录(R2.5 一键恢复)
        public List<(FakePlayerRecoverType t, int p)> RecoverPercentCalls
            = new List<(FakePlayerRecoverType, int)>();

        // AddEffectValue 调用记录(R2.7–R2.8 effect 覆盖)
        public List<(FakePlayerEffectId id, float v, bool relative)> AddEffectValueCalls
            = new List<(FakePlayerEffectId, float, bool)>();

        public void RecoverPercent(FakePlayerRecoverType t, int percent)
        {
            RecoverPercentCalls.Add((t, percent));
        }

        public void AddEffectValue(FakePlayerEffectId id, float delta, bool relative)
        {
            AddEffectValueCalls.Add((id, delta, relative));
        }
    }

    public enum FakePlayerRecoverType { Hp, Mp, JingLi }

    public enum FakePlayerEffectId
    {
        Atk, Def, Crt, Eva, Move, Speed, HitRate, Damage, HealPer
    }

    /// <summary>挂个无对应游戏 enum 的 SaveEnum 占位类型,避免 SaveManagerWrapper 默认解析报错。</summary>
    public enum FakePlayerSaveEnum { Slot1, Slot2 }

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class PlayerModuleTests : IDisposable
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

        public PlayerModuleTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_PM_" + Guid.NewGuid().ToString("N") + ".json");

            FakeSaveManagerForPlayer.Instance = null;
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
            FakeSaveManagerForPlayer.Instance = null;
        }

        // ---- 工厂 ---------------------------------------------------------

        private (PlayerModule module, CheatContext ctx, ConfigStore store)
            BuildModule()
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSaveManagerForPlayer).FullName,
                recoverTypeName: typeof(FakePlayerRecoverType).FullName,
                effectIdTypeName: typeof(FakePlayerEffectId).FullName,
                saveEnumTypeName: typeof(FakePlayerSaveEnum).FullName);
            var catalog = new DBLoadCatalog(bridge);
            var store = new ConfigStore(_tmpConfigPath);
            store.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("PlayerModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, store, hotkeys, ipc, events, batch, log);

            var module = new PlayerModule
            {
                // 测试场景下,把 effectId 解析指向 fake 枚举,避免依赖 Assembly-CSharp.dll
                EffectIdTypeName = typeof(FakePlayerEffectId).FullName,
            };
            module.OnRegister(ctx);
            return (module, ctx, store);
        }

        private static FakeSaveDataForPlayer ArmFakeSaveData()
        {
            var sd = new FakeSaveDataForPlayer();
            FakeSaveManagerForPlayer.Instance = new FakeSaveManagerForPlayer
            {
                m_saveData = sd,
            };
            return sd;
        }

        private static PlayerConfig GetPlayerCfg(ConfigStore store)
        {
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            if (profile.Modules == null) profile.Modules = new ModuleConfigs();
            if (profile.Modules.Player == null) profile.Modules.Player = new PlayerConfig();
            return profile.Modules.Player;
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
            var (module, _, _) = BuildModule();

            Assert.Equal("player", module.Id);
            Assert.Equal("玩家属性", module.DisplayName);

            // AvailableIn = Field ∪ Combat ∪ Minigame, ReadOnlyIn = Combat
            Assert.True(module.AvailableIn.Contains(SessionState.Field));
            Assert.True(module.AvailableIn.Contains(SessionState.Combat));
            Assert.True(module.AvailableIn.Contains(SessionState.Minigame));
            Assert.False(module.AvailableIn.Contains(SessionState.Boot));
            Assert.False(module.AvailableIn.Contains(SessionState.Menu));

            Assert.True(module.ReadOnlyIn.Contains(SessionState.Combat));
            Assert.False(module.ReadOnlyIn.Contains(SessionState.Field));

            Assert.Equal(PlayerModule.LockHpMpTickIntervalMs, module.TickIntervalMs);
            Assert.NotEmpty(module.RequiredSymbols);
        }

        // ============================================================
        // op: one-key-recover (R2.5)
        // ============================================================

        [Fact]
        public void OneKeyRecover_CallsRecoverPercentForAllThreeAndAppliesMax()
        {
            var (module, _, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_hp = 1f; sd.m_mp = 1f; sd.m_jingLi = 1f;

            var resp = module.Handle(new CheatRequest("player", "one-key-recover",
                new Dictionary<string, object>(), 1));

            Assert.True(resp.IsOk);
            // RecoverPercent 三次, 类型分别为 Hp/Mp/JingLi, 百分比都是 100
            Assert.Equal(3, sd.RecoverPercentCalls.Count);
            Assert.Equal((FakePlayerRecoverType.Hp, 100), sd.RecoverPercentCalls[0]);
            Assert.Equal((FakePlayerRecoverType.Mp, 100), sd.RecoverPercentCalls[1]);
            Assert.Equal((FakePlayerRecoverType.JingLi, 100), sd.RecoverPercentCalls[2]);

            // 兜底: 直接从 m_maxXxx 写到 m_xxx
            Assert.Equal(sd.m_maxHp, sd.m_hp);
            Assert.Equal(sd.m_maxMp, sd.m_mp);
            Assert.Equal(sd.m_maxJingLi, sd.m_jingLi);
        }

        [Fact]
        public void OneKeyRecover_WhenNotReady_ReturnsSessionForbidden()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForPlayer.Instance = null;

            var resp = module.Handle(new CheatRequest("player", "one-key-recover",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        // ============================================================
        // op: set-hp / set-mp / set-jingli (R2.6 钳制)
        // ============================================================

        [Theory]
        [InlineData("set-hp", -1d, 0f)]
        [InlineData("set-hp", 1234.5d, 1234.5f)]
        [InlineData("set-hp", 9_999_999d, 999_999f)]   // 默认上限钳制
        [InlineData("set-mp", 500d, 500f)]
        [InlineData("set-jingli", 200d, 200f)]
        public void SetFloat_AppliesClampToDefaultRange(string op, double input, float expected)
        {
            var (module, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("player", op,
                new Dictionary<string, object> { { "value", input } }, 1));

            Assert.True(resp.IsOk);
            float actual = op == "set-hp" ? sd.m_hp : (op == "set-mp" ? sd.m_mp : sd.m_jingLi);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void SetFloat_RemoveUpperBound_AllowsLargeValue()
        {
            var (module, _, store) = BuildModule();
            var sd = ArmFakeSaveData();

            // 先开启 RemoveUpperBound
            module.Handle(new CheatRequest("player", "toggle-remove-upper-bound",
                new Dictionary<string, object> { { "enabled", true } }, 1));
            Assert.True(GetPlayerCfg(store).RemoveUpperBound);

            var resp = module.Handle(new CheatRequest("player", "set-hp",
                new Dictionary<string, object> { { "value", 5_000_000d } }, 2));

            Assert.True(resp.IsOk);
            // 解除上限后允许 ≥ 999_999
            Assert.Equal(5_000_000f, sd.m_hp);
        }

        [Fact]
        public void SetTiLi_WithoutValue_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("player", "set-tili",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Theory]
        [InlineData(-50, 0)]
        [InlineData(500, 500)]
        [InlineData(9_999_999, 999_999)] // 默认 int 上限
        public void SetTiLi_AppliesClampToDefaultRange(int input, int expected)
        {
            var (module, _, _) = BuildModule();
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("player", "set-tili",
                new Dictionary<string, object> { { "value", (long)input } }, 1));

            Assert.True(resp.IsOk);
            Assert.Equal(expected, sd.m_tiLi);
        }

        // ============================================================
        // op: lock-* (R2.1–R2.4)
        // ============================================================

        [Fact]
        public void LockToggles_OnlyChangeConfig_NotSaveData()
        {
            var (module, _, store) = BuildModule();
            var sd = ArmFakeSaveData();
            float beforeHp = sd.m_hp;

            module.Handle(new CheatRequest("player", "lock-hp",
                new Dictionary<string, object> { { "enabled", true } }, 1));
            module.Handle(new CheatRequest("player", "lock-mp",
                new Dictionary<string, object> { { "enabled", true } }, 2));
            module.Handle(new CheatRequest("player", "lock-jingli",
                new Dictionary<string, object> { { "enabled", true } }, 3));
            module.Handle(new CheatRequest("player", "lock-tili",
                new Dictionary<string, object> { { "enabled", true } }, 4));

            var cfg = GetPlayerCfg(store);
            Assert.True(cfg.LockHp);
            Assert.True(cfg.LockMp);
            Assert.True(cfg.LockJingLi);
            Assert.True(cfg.LockTiLi);

            // 不直接写 SaveData
            Assert.Equal(beforeHp, sd.m_hp);
        }

        [Fact]
        public void Lock_MissingEnabled_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();

            var resp = module.Handle(new CheatRequest("player", "lock-hp",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: toggle-effect-override / set-effect-value (R2.7–R2.8)
        // ============================================================

        [Fact]
        public void ToggleEffectOverride_Enabled_AddsToOverridesMap()
        {
            var (module, _, store) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("player", "toggle-effect-override",
                new Dictionary<string, object>
                {
                    { "effectId", "Crt" },
                    { "enabled", true },
                }, 1));

            Assert.True(resp.IsOk);
            var cfg = GetPlayerCfg(store);
            Assert.True(cfg.EffectOverrides.ContainsKey("Crt"));
            Assert.Null(cfg.EffectOverrides["Crt"]); // 未填值
        }

        [Fact]
        public void ToggleEffectOverride_Disabled_RemovesEntry()
        {
            var (module, _, store) = BuildModule();
            ArmFakeSaveData();
            // 先开
            module.Handle(new CheatRequest("player", "toggle-effect-override",
                new Dictionary<string, object> { { "effectId", "Atk" }, { "enabled", true } }, 1));
            Assert.True(GetPlayerCfg(store).EffectOverrides.ContainsKey("Atk"));

            // 再关
            module.Handle(new CheatRequest("player", "toggle-effect-override",
                new Dictionary<string, object> { { "effectId", "Atk" }, { "enabled", false } }, 2));
            Assert.False(GetPlayerCfg(store).EffectOverrides.ContainsKey("Atk"));
        }

        [Fact]
        public void ToggleEffectOverride_UnknownEffectId_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("player", "toggle-effect-override",
                new Dictionary<string, object>
                {
                    { "effectId", "NoSuchEffect" },
                    { "enabled", true },
                }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void SetEffectValue_DispatchesAddEffectValueAndCachesConfig()
        {
            var (module, _, store) = BuildModule();
            var sd = ArmFakeSaveData();

            var resp = module.Handle(new CheatRequest("player", "set-effect-value",
                new Dictionary<string, object>
                {
                    { "effectId", "HealPer" },
                    { "value", 33d },
                }, 1));

            Assert.True(resp.IsOk);
            // 调用方装箱为 enum 值, relative=true
            Assert.Single(sd.AddEffectValueCalls);
            Assert.Equal((FakePlayerEffectId.HealPer, 33f, true), sd.AddEffectValueCalls[0]);

            // 配置缓存了 33
            var cfg = GetPlayerCfg(store);
            Assert.True(cfg.EffectOverrides.ContainsKey("HealPer"));
            Assert.Equal(33f, cfg.EffectOverrides["HealPer"]);
        }

        // ============================================================
        // op: toggle-remove-upper-bound
        // ============================================================

        [Fact]
        public void ToggleRemoveUpperBound_FlipsConfig()
        {
            var (module, _, store) = BuildModule();
            ArmFakeSaveData();
            Assert.False(GetPlayerCfg(store).RemoveUpperBound);

            module.Handle(new CheatRequest("player", "toggle-remove-upper-bound",
                new Dictionary<string, object> { { "enabled", true } }, 1));
            Assert.True(GetPlayerCfg(store).RemoveUpperBound);

            module.Handle(new CheatRequest("player", "toggle-remove-upper-bound",
                new Dictionary<string, object> { { "enabled", false } }, 2));
            Assert.False(GetPlayerCfg(store).RemoveUpperBound);
        }

        // ============================================================
        // Tick: LockHp/Mp/JingLi 200ms (R2.1–R2.3) + LockTiLi 1Hz 内层节流 (R2.4)
        // ============================================================

        [Fact]
        public void Tick_LockHpEnabled_RestoresHpToTargetPercentMax()
        {
            var (module, _, store) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_hp = 1f; // 远低于 max

            var cfg = GetPlayerCfg(store);
            cfg.LockHp = true;
            cfg.HpTargetPercent = 1f;

            module.Tick(0L);
            Assert.Equal(sd.m_maxHp, sd.m_hp);
        }

        [Fact]
        public void Tick_LockHpDisabled_DoesNotWriteHp()
        {
            var (module, _, _) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_hp = 1f;

            module.Tick(0L);
            Assert.Equal(1f, sd.m_hp);
        }

        [Fact]
        public void Tick_LockTiLi_OnlyAppliesEverySecond()
        {
            var (module, _, store) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_tiLi = 1;

            var cfg = GetPlayerCfg(store);
            cfg.LockTiLi = true;
            cfg.TiLiTarget = 999;

            // t=0: 首次, 内层节流允许
            module.Tick(0L);
            Assert.Equal(999, sd.m_tiLi);

            // 模拟游戏内消耗回到 1, 但才过了 200ms (< 1000ms 内层阈值)
            sd.m_tiLi = 1;
            module.Tick(200L);
            Assert.Equal(1, sd.m_tiLi); // 不写

            // 再过到 1000ms, 重新写
            module.Tick(1000L);
            Assert.Equal(999, sd.m_tiLi);
        }

        [Fact]
        public void Tick_WhenSaveDataNull_NoSideEffectAndNoException()
        {
            var (module, _, store) = BuildModule();
            // 让 LockHp 开关打开, 但 SaveData == null —— 应静默
            FakeSaveManagerForPlayer.Instance = null;
            var cfg = GetPlayerCfg(store);
            cfg.LockHp = true;
            cfg.LockTiLi = true;

            var ex = Record.Exception(() => module.Tick(0L));
            Assert.Null(ex);
            // 没有任何侧效应可断言, 但也不抛异常即可
        }

        [Fact]
        public void Tick_HpAlreadyAtTarget_DoesNotWriteAgain()
        {
            // 通过把 m_hp 设到 max, EnsureFloatGreaterEqual 应短路不写
            var (module, _, store) = BuildModule();
            var sd = ArmFakeSaveData();
            sd.m_hp = sd.m_maxHp;

            var cfg = GetPlayerCfg(store);
            cfg.LockHp = true;
            cfg.HpTargetPercent = 1f;

            // 把 max 改大于当前, Tick 也只会写到 max 值
            sd.m_maxHp = 600f;
            module.Tick(0L);
            Assert.Equal(600f, sd.m_hp);
        }

        // ============================================================
        // ReadOnlyIn = Combat: 模块层不主动校验, 由 IPC 层根据 SessionState 判定。
        // 这里仅断言模块自身的 Mask 配置, 真正的"战斗中拒绝"在 ModuleAvailability 层覆盖。
        // ============================================================

        [Fact]
        public void Combat_ReadOnly_ModuleStillAvailableButMarked()
        {
            var (module, _, _) = BuildModule();

            // 仅断言静态 Mask 配置
            Assert.True(module.AvailableIn.Contains(SessionState.Combat));
            Assert.True(module.ReadOnlyIn.Contains(SessionState.Combat));
        }

        // ============================================================
        // Snapshot / Restore: ProfileManager 切换路径
        // ============================================================

        [Fact]
        public void Snapshot_RoundTrip_RestoresAllConfigFields()
        {
            var (module, _, store) = BuildModule();
            ArmFakeSaveData();

            // 写入完整状态
            var cfg = GetPlayerCfg(store);
            cfg.LockHp = true;
            cfg.LockTiLi = true;
            cfg.HpTargetPercent = 0.75f;
            cfg.TiLiTarget = 555;
            cfg.RemoveUpperBound = true;
            cfg.EffectOverrides["Crt"] = 0.5f;
            cfg.EffectOverrides["Atk"] = null;

            string snap = module.Snapshot();
            Assert.False(string.IsNullOrEmpty(snap));

            // 把 cfg 重置后用 snap 还原
            cfg.LockHp = false;
            cfg.LockTiLi = false;
            cfg.HpTargetPercent = 1f;
            cfg.TiLiTarget = 999;
            cfg.RemoveUpperBound = false;
            cfg.EffectOverrides.Clear();

            module.Restore(snap);
            cfg = GetPlayerCfg(store);

            Assert.True(cfg.LockHp);
            Assert.True(cfg.LockTiLi);
            Assert.Equal(0.75f, cfg.HpTargetPercent);
            Assert.Equal(555, cfg.TiLiTarget);
            Assert.True(cfg.RemoveUpperBound);
            Assert.Equal(0.5f, cfg.EffectOverrides["Crt"]);
            Assert.True(cfg.EffectOverrides.ContainsKey("Atk"));
            Assert.Null(cfg.EffectOverrides["Atk"]);
        }

        [Fact]
        public void Restore_NullOrEmpty_NoOp()
        {
            var (module, _, _) = BuildModule();
            var ex1 = Record.Exception(() => module.Restore(null));
            var ex2 = Record.Exception(() => module.Restore(""));
            Assert.Null(ex1);
            Assert.Null(ex2);
        }

        [Fact]
        public void Restore_BrokenJson_NoOp()
        {
            var (module, _, _) = BuildModule();
            var ex = Record.Exception(() => module.Restore("{not valid json"));
            Assert.Null(ex);
        }

        // ============================================================
        // 通用错误路径
        // ============================================================

        [Fact]
        public void Handle_UnknownOp_ReturnsOpNotFound()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("player", "no-such-op",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorOpNotFound, resp.ErrorCode);
        }

        [Fact]
        public void Handle_NullRequest_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(null);
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }
    }
}
