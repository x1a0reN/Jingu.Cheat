using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

// 命名空间 GameBridge 与类型 GameBridge 同名,直接全限定会触发 CS0426。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// task 14.2 / 14.3 / 14.4 / 14.5 集成测试合集（覆盖 R1.2、R1.3、R1.7、R1.8、R23.6、R24.7）。
    ///
    /// 设计要点：
    /// <list type="bullet">
    /// <item><description>每个 [Fact] 对应一个 14.x 子任务，避免分散文件。</description></item>
    /// <item><description>桩模块复用 <see cref="IntegrationModule"/>（CheatModuleBase 子类），不依赖 Unity 程序集。</description></item>
    /// <item><description>Fake SaveManager / FightGamePlay / SceneMgr 单例同 <see cref="CheatManagerTests"/> 风格的"独立类型 + 静态字段"，
    ///     每个测试 ResetFakeSingletons 避免串扰。</description></item>
    /// <item><description>14.7 端到端冒烟脚本是手动跑游戏，本文件只覆盖代码侧可断言部分。</description></item>
    /// </list>
    /// </summary>
    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class IntegrationFlowTests : IDisposable
    {
        // ---- ring fixture --------------------------------------------------

        private const long EventRingOffset = 0;
        private const uint EventCapacity = 16 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private const long ReqRingOffset = 0;
        private const uint ReqCapacity = 16 * 1024;
        private const long RespRingOffset = CheatControlConstants.RingHeaderSize + ReqCapacity;
        private const uint RespCapacity = 16 * 1024;
        private const long IpcTotalSize =
            CheatControlConstants.RingHeaderSize + ReqCapacity +
            CheatControlConstants.RingHeaderSize + RespCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;

        private readonly MemoryMappedFile _ipcMmf;
        private readonly MemoryMappedViewAccessor _ipcAccessor;
        private readonly RingBufferReader _reqReader;
        private readonly RingBufferWriter _respWriter;

        private readonly string _tempConfigPath;

        public IntegrationFlowTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _ipcMmf = MemoryMappedFile.CreateNew(null, IpcTotalSize);
            _ipcAccessor = _ipcMmf.CreateViewAccessor(0, IpcTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_ipcAccessor, ReqRingOffset, ReqCapacity);
            RingBufferLayout.WriteHeader(_ipcAccessor, RespRingOffset, RespCapacity);
            _reqReader = new RingBufferReader(_ipcAccessor, ReqRingOffset, ReqCapacity);
            _respWriter = new RingBufferWriter(_ipcAccessor, RespRingOffset, RespCapacity);

            _tempConfigPath = Path.Combine(Path.GetTempPath(),
                "IntegrationFlowTests_" + Guid.NewGuid().ToString("N") + ".json");

            ResetFakeSingletons();
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { _ipcAccessor?.Dispose(); } catch { /* ignore */ }
            try { _ipcMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tempConfigPath)) File.Delete(_tempConfigPath); } catch { /* ignore */ }
            ResetFakeSingletons();
        }

        // =========================================================================
        // 14.2  Boot → Field 完整流程（R1.2 / R1.7 / R1.8）
        // =========================================================================

        [Fact]
        public void Field_FullLifecycle_BootToFieldThenWriteThenRevert()
        {
            using (var mgr = BuildManager())
            {
                var module = new IntegrationModule("player", SessionMask.Field);
                mgr.RegisterModule(module);

                Assert.Equal(SessionState.Boot, mgr.CurrentState);
                Assert.False(module.SnapshotTakenInternal);

                IntegrationFakeSaveManager.Instance = new IntegrationFakeSaveManager
                {
                    m_saveData = new IntegrationFakeSaveData(),
                };
                mgr.Tick(150);

                Assert.Equal(SessionState.Field, mgr.CurrentState);
                Assert.True(module.SnapshotTakenInternal);
                Assert.Equal(42, module.Originals_IntValue);

                module.WriteIntValue(999);
                Assert.Equal(999, module.IntValue);

                module.Revert();
                Assert.Equal(42, module.IntValue);
                Assert.False(module.SnapshotTakenInternal);
            }
        }

        // =========================================================================
        // 14.3  Combat 进入与退出（R1.3 + 战斗模块只读保留）
        // =========================================================================

        [Fact]
        public void Combat_EnterAndExit_ManagesSnapshotsCorrectly()
        {
            var mgr = BuildManager();
            try
            {
                // R1.3: 同时支持 Field+Combat 的模块在 Field→Combat 切换时不应被 Exit/Enter
                var fieldAndCombat = new IntegrationModule("inv", SessionMask.Field | SessionMask.Combat);
                // 仅 Combat 模块在 Field→Combat 时应被 Enter,反向时应被 Exit
                var combatOnly = new IntegrationModule("combat", SessionMask.Combat);
                mgr.RegisterModule(fieldAndCombat);
                mgr.RegisterModule(combatOnly);

                IntegrationFakeSaveManager.Instance = new IntegrationFakeSaveManager
                {
                    m_saveData = new IntegrationFakeSaveData(),
                };
                mgr.Tick(150);
                Assert.Equal(SessionState.Field, mgr.CurrentState);
                Assert.True(fieldAndCombat.SnapshotTakenInternal);
                Assert.False(combatOnly.SnapshotTakenInternal);

                fieldAndCombat.Calls.Clear();
                combatOnly.Calls.Clear();

                IntegrationFakeFightGamePlay.Instance = new IntegrationFakeFightGamePlay
                {
                    m_actionRole = new object(),
                };
                mgr.Tick(300);
                Assert.Equal(SessionState.Combat, mgr.CurrentState);

                // R1.3: 双可用模块不被 Exit/Enter,保持已拍快照状态
                Assert.DoesNotContain(fieldAndCombat.Calls, c => c.StartsWith("OnExit"));
                Assert.DoesNotContain(fieldAndCombat.Calls, c => c.StartsWith("OnEnter"));
                Assert.True(fieldAndCombat.SnapshotTakenInternal);

                // combatOnly 在 Combat 中被 Enter + 拍快照
                Assert.Contains("OnEnter:Combat", combatOnly.Calls);
                Assert.True(combatOnly.SnapshotTakenInternal);

                fieldAndCombat.Calls.Clear();
                combatOnly.Calls.Clear();

                // 退出战斗:combatOnly 应被 OnSessionExit
                IntegrationFakeFightGamePlay.Instance.m_actionRole = null;
                mgr.Tick(450);
                Assert.Equal(SessionState.Field, mgr.CurrentState);

                Assert.Contains("OnExit:Combat", combatOnly.Calls);
                Assert.DoesNotContain(fieldAndCombat.Calls, c => c.StartsWith("OnExit"));

                // CheatManager 的 OnSessionExit 不自动调 Revert（design.md §1 约定:
                // 状态切换只清"可写"权限,真正的 Revert 由 EmergencyDisable 或 Dispose 触发）。
                // 验证 Dispose 时 combatOnly 的 OnRevert 被触发把字段还原。
                Assert.True(combatOnly.SnapshotTakenInternal);
                int beforeRevertCount = combatOnly.RevertCount;
                mgr.Dispose();
                Assert.True(combatOnly.RevertCount > beforeRevertCount,
                    "Dispose 应触发 combatOnly.Revert 把字段回滚");
            }
            finally
            {
                mgr.Dispose(); // 幂等
            }
        }

        // =========================================================================
        // 14.4  Profile 切换 round-trip（R23.6）
        // =========================================================================

        [Fact]
        public void Profile_RoundTrip_All22ModulesSnapshotAndRestore()
        {
            var store = new ConfigStore(_tempConfigPath);
            store.Load();
            var events = new CheatEventStream(_eventWriter);

            var modules = new List<ICheatModule>();
            for (int i = 0; i < 22; i++)
            {
                modules.Add(new IntegrationModule("m" + i, SessionMask.All));
            }

            var pm = new ProfileManager(store, events, () => modules);

            Assert.True(pm.SwitchProfile("Profile1"));
            Assert.Equal("Profile1", pm.ActiveProfile);

            foreach (var m in modules)
            {
                var im = (IntegrationModule)m;
                Assert.True(im.SnapshotCalled, "模块 " + m.Id + " 应被调用 Snapshot");
                Assert.True(im.RestoreCalled, "模块 " + m.Id + " 应被调用 Restore");
            }

            Assert.True(_eventReader.TryDequeue(out var frame), "应推送 profile-changed 帧");
            string json = DecodeFrameJson(frame);
            Assert.Contains("\"topic\":\"profile-changed\"", json);
            Assert.Contains("\"from\":\"default\"", json);
            Assert.Contains("\"to\":\"Profile1\"", json);
        }

        // =========================================================================
        // 14.6  Assembly hash 不匹配仍允许模块启用（R24.1）
        // =========================================================================

        /// <summary>
        /// **Validates: Requirement 24.1**
        ///
        /// KnownAssemblyHashes 为空时 RunAssemblyCompatibilityCheck 会推 Banner（覆盖在 AssemblyCompatibilityCheckTests），
        /// 但 CheatManager 自身仍应允许全部模块注册 + TransitionTo + Tick：hash 不匹配是"非阻塞自检"。
        /// </summary>
        [Fact]
        public void AssemblyHashMismatch_DoesNotBlockModuleRegistration()
        {
            // 模拟 RunCheck 推过 Banner 之后的状态,直接看 CheatManager 是否仍能正常工作。
            // 这里不重复 AssemblyCompatibilityCheckTests 的 Banner 断言,只验证"模块依旧可启用"。
            using (var mgr = BuildManager())
            {
                // 给两个真实业务模块的"哑替身"——AvailableIn 覆盖典型场景
                var fieldModule = new IntegrationModule("inv", SessionMask.Field);
                var combatModule = new IntegrationModule("combat", SessionMask.Combat);
                mgr.RegisterModule(fieldModule);
                mgr.RegisterModule(combatModule);

                IntegrationFakeSaveManager.Instance = new IntegrationFakeSaveManager
                {
                    m_saveData = new IntegrationFakeSaveData(),
                };
                mgr.Tick(150);
                Assert.Equal(SessionState.Field, mgr.CurrentState);
                Assert.True(fieldModule.SnapshotTakenInternal);

                // 进入 Combat 也应正常工作
                IntegrationFakeFightGamePlay.Instance = new IntegrationFakeFightGamePlay
                {
                    m_actionRole = new object(),
                };
                mgr.Tick(300);
                Assert.Equal(SessionState.Combat, mgr.CurrentState);
                Assert.True(combatModule.SnapshotTakenInternal);

                // HealthReport 仅是降级提示,模块本身的 GetHealth 也应可调（不抛异常）
                Assert.NotNull(fieldModule.GetHealth());
                Assert.NotNull(combatModule.GetHealth());
            }
        }

        // =========================================================================
        // 14.5  紧急关闭（R24.7）
        // =========================================================================
        [Fact]
        public void Emergency_Trigger_RevertAllAndSetFlag()
        {
            string segName = "JinguCheatTest_IntegFlow_" + Guid.NewGuid().ToString("N");
            using (var segment = new CheatSharedSegment(segName, capacity: CheatControlConstants.TotalSize))
            {
                var modules = new List<ICheatModule>();
                for (int i = 0; i < 5; i++)
                {
                    var m = new IntegrationModule("m" + i, SessionMask.All);
                    // 模拟"模块已进入可用集合并拍过快照"——只有这种状态下 Revert 才会真正执行 OnRevert,
                    // 这与 EmergencyDisable 在生产环境中的触发时机一致。
                    m.OnSessionEnter(SessionState.Field);
                    modules.Add(m);
                }

                Assert.False(segment.EmergencyFlag);

                var emergency = new EmergencyDisable(() => modules, events: null, segment: segment);
                emergency.Trigger();

                Assert.True(segment.EmergencyFlag);
                foreach (var m in modules)
                {
                    var im = (IntegrationModule)m;
                    Assert.Equal(1, im.RevertCount);
                }
            }
        }

        // =========================================================================
        // 工厂 + Fake 单例
        // =========================================================================

        private CheatManager BuildManager()
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(IntegrationFakeSaveManager).FullName,
                recoverTypeName: typeof(FakeRecoverType).FullName,
                effectIdTypeName: typeof(FakeEffectId).FullName,
                saveEnumTypeName: typeof(FakeSaveEnum).FullName);

            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tempConfigPath);
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_reqReader, _respWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("IntegrationFlowTests");

            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            var detector = new SessionDetector(
                bridge,
                save,
                ui: null,
                fightTypeName: typeof(IntegrationFakeFightGamePlay).FullName,
                fightActionRoleField: "m_actionRole",
                sceneMgrTypeName: typeof(IntegrationFakeSceneMgr).FullName,
                sceneMgrCurSceneField: "m_curScene",
                sceneEnumTypeName: typeof(IntegrationFakeSceneEnum).FullName,
                sceneEnumLoginMember: "Login");

            return new CheatManager(ctx, detector);
        }

        private static void ResetFakeSingletons()
        {
            IntegrationFakeSaveManager.Instance = null;
            IntegrationFakeFightGamePlay.Instance = null;
            IntegrationFakeSceneMgr.Instance = null;
        }

        private static string DecodeFrameJson(byte[] frame)
        {
            int bodyLen = (int)(BitConverter.ToUInt32(frame, 0) - CheatControlConstants.FrameHeaderSize);
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }

        // =========================================================================
        // Fake 类型（独立命名,避免与 CheatManagerTests 静态字段串扰）
        // =========================================================================

        public sealed class IntegrationFakeSaveManager
        {
            public static IntegrationFakeSaveManager Instance;
            public object m_saveData;
            public object m_globalData;
        }

        public sealed class IntegrationFakeSaveData { }

        public sealed class IntegrationFakeFightGamePlay
        {
            public static IntegrationFakeFightGamePlay Instance;
            public object m_actionRole;
        }

        public sealed class IntegrationFakeSceneMgr
        {
            public static IntegrationFakeSceneMgr Instance;
            public IntegrationFakeSceneEnum m_curScene = IntegrationFakeSceneEnum.None;
        }

        public enum IntegrationFakeSceneEnum { None, Login, Field, Combat }

        public sealed class IntegrationModule : CheatModuleBase
        {
            private const string KeyIntValue = "intValue";

            private readonly string _id;
            private readonly SessionMask _avail;

            public IntegrationModule(string id, SessionMask avail)
            {
                _id = id;
                _avail = avail;
            }

            public override string Id => _id;
            public override string DisplayName => _id;
            public override SessionMask AvailableIn => _avail;
            public override CheatResponse Handle(CheatRequest req) => CheatResponse.Ok();

            public int IntValue { get; private set; } = 42;
            public List<string> Calls { get; } = new List<string>();
            public bool SnapshotCalled { get; private set; }
            public bool RestoreCalled { get; private set; }
            public int RevertCount { get; private set; }
            public int Originals_IntValue
            {
                get => Originals.TryGetValue(KeyIntValue, out var v) ? (int)v : 0;
            }
            public bool SnapshotTakenInternal => SnapshotTaken;

            public void WriteIntValue(int value) => IntValue = value;

            protected override void OnEnter(SessionState state) { Calls.Add("OnEnter:" + state); }
            protected override void OnExit(SessionState state) { Calls.Add("OnExit:" + state); }

            protected override void TakeSnapshot()
            {
                Originals[KeyIntValue] = IntValue;
            }

            protected override void OnRevert()
            {
                if (Originals.TryGetValue(KeyIntValue, out var v) && v is int i)
                {
                    IntValue = i;
                }
                RevertCount++;
            }

            public override string Snapshot()
            {
                SnapshotCalled = true;
                return "{\"v\":1}";
            }

            public override void Restore(string state)
            {
                RestoreCalled = true;
            }
        }
    }
}
