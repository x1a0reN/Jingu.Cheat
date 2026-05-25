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

// 命名空间 GameBridge 与类型 GameBridge 同名，需要显式别名
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// <see cref="CheatManager.NotifyConfigChanged"/> 单元测试（tasks.md 7.3、design.md §冲突功能提示、R24.9）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="CheatManagerTests"/> 同款 ring fixture：
    /// 用进程内匿名 MMF 织出请求 / 响应 / 事件三段，配合 internal 构造的 CheatManager
    /// 注入手搓的 CheatContext，绕过真实共享段命名冲突。
    /// </remarks>
    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class CheatManagerConflictNotifyTests : IDisposable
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

        public CheatManagerConflictNotifyTests()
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

            _tempConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_ConflictNotify_" + Guid.NewGuid().ToString("N") + ".json");
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { }
            try { _eventMmf?.Dispose(); } catch { }
            try { _ipcAccessor?.Dispose(); } catch { }
            try { _ipcMmf?.Dispose(); } catch { }
            try { if (File.Exists(_tempConfigPath)) File.Delete(_tempConfigPath); } catch { }
        }

        // ---- helpers ------------------------------------------------------

        private CheatContext BuildContext()
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tempConfigPath);
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_reqReader, _respWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("CheatManagerConflictNotifyTests");
            return new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);
        }

        /// <summary>
        /// 构造一个仅装配 Context 的 CheatManager；SessionDetector 用 null 安全的最小实现，
        /// 因为本套测试不触发 Tick → Detect 路径。
        /// </summary>
        private CheatManager BuildManager(out CheatContext ctx)
        {
            ctx = BuildContext();
            // SessionDetector 的真实构造需要反射类型名；本测试不需要它工作，
            // 仅传一个 fake 类型名，永远返回 Boot。
            var detector = new SessionDetector(
                ctx.Bridge,
                ctx.Save,
                ui: null,
                fightTypeName: "Conflict_NoFight",
                fightActionRoleField: "m_actionRole",
                sceneMgrTypeName: "Conflict_NoSceneMgr",
                sceneMgrCurSceneField: "m_curScene",
                sceneEnumTypeName: "Conflict_NoScene",
                sceneEnumLoginMember: "Login");
            return new CheatManager(ctx, detector);
        }

        private List<string> DrainEventJsons()
        {
            var jsons = new List<string>();
            while (_eventReader.TryDequeue(out var frame))
            {
                int bodyLen = frame.Length - CheatControlConstants.FrameHeaderSize;
                jsons.Add(Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen));
            }
            return jsons;
        }

        // ---- 基本路径 ------------------------------------------------------

        [Fact]
        public void NotifyConfigChanged_BeforeInitialize_NoThrow_ReturnsZero()
        {
            // 默认构造的 CheatManager 尚未 Initialize，应安全返回 0 而不抛异常。
            using (var mgr = new CheatManager())
            {
                Assert.Equal(0, mgr.NotifyConfigChanged());
            }
        }

        [Fact]
        public void NotifyConfigChanged_AfterDispose_ReturnsZero()
        {
            using (var mgr = BuildManager(out _))
            {
                mgr.Dispose();
                Assert.Equal(0, mgr.NotifyConfigChanged());
            }
        }

        [Fact]
        public void NotifyConfigChanged_NoConflicts_PushesNothing()
        {
            using (var mgr = BuildManager(out var ctx))
            {
                // 默认配置一切都是 false。
                Assert.Equal(0, mgr.NotifyConfigChanged());
                Assert.Empty(DrainEventJsons());
                Assert.Empty(mgr.ActiveConflicts);
            }
        }

        // ---- 边沿触发 ------------------------------------------------------

        [Fact]
        public void NotifyConfigChanged_FirstTimeBothEnabled_PushesInfoToast()
        {
            using (var mgr = BuildManager(out var ctx))
            {
                var profile = ctx.Config.Current.Profiles[CheatConfig.DefaultProfileName];
                profile.Modules.Player.LockHp = true;
                profile.Modules.Combat.PlayerInvincible = true;

                int pushed = mgr.NotifyConfigChanged();

                Assert.Equal(1, pushed);
                var jsons = DrainEventJsons();
                Assert.Single(jsons);

                // R24.9 要求 Info 级 toast，文案与 ConflictPair.FormatToastText 一致。
                Assert.Contains("\"topic\":\"" + CheatEventStream.TopicToast + "\"", jsons[0]);
                Assert.Contains("\"level\":\"info\"", jsons[0]);
                Assert.Contains("功能 锁血 与 玩家无敌 重复，建议关闭其中一个", jsons[0]);
            }
        }

        [Fact]
        public void NotifyConfigChanged_AllThreeConflicts_PushesThreeToastsInOrder()
        {
            using (var mgr = BuildManager(out var ctx))
            {
                var profile = ctx.Config.Current.Profiles[CheatConfig.DefaultProfileName];
                profile.Modules.Player.LockHp = true;
                profile.Modules.Player.LockMp = true;
                profile.Modules.Combat.PlayerInvincible = true;
                profile.Modules.Combat.InfiniteMp = true;
                profile.Modules.Time.SkipBehaviorCost = true;
                profile.Modules.Time.InfiniteTiLi = true;

                int pushed = mgr.NotifyConfigChanged();

                Assert.Equal(3, pushed);
                var jsons = DrainEventJsons();
                Assert.Equal(3, jsons.Count);

                // 顺序：lockHp+invincible → lockMp+infiniteMp → skipBehaviorCost+infiniteTiLi
                Assert.Contains("锁血", jsons[0]);
                Assert.Contains("玩家无敌", jsons[0]);
                Assert.Contains("锁蓝", jsons[1]);
                Assert.Contains("无限蓝", jsons[1]);
                Assert.Contains("跳过行为耗时", jsons[2]);
                Assert.Contains("无限体力", jsons[2]);
            }
        }

        [Fact]
        public void NotifyConfigChanged_RepeatedCallSamePair_DoesNotPushAgain()
        {
            // 边沿触发：第一次开启时弹一次，后续相同状态不再重复弹（R24.9 不强制关闭，
            // 也不该轰炸用户）。
            using (var mgr = BuildManager(out var ctx))
            {
                var profile = ctx.Config.Current.Profiles[CheatConfig.DefaultProfileName];
                profile.Modules.Player.LockHp = true;
                profile.Modules.Combat.PlayerInvincible = true;

                Assert.Equal(1, mgr.NotifyConfigChanged());
                Assert.Single(DrainEventJsons());

                Assert.Equal(0, mgr.NotifyConfigChanged());
                Assert.Empty(DrainEventJsons());

                Assert.Equal(0, mgr.NotifyConfigChanged());
                Assert.Empty(DrainEventJsons());
            }
        }

        [Fact]
        public void NotifyConfigChanged_AddSecondConflict_OnlyPushesNewlyHitPair()
        {
            using (var mgr = BuildManager(out var ctx))
            {
                var profile = ctx.Config.Current.Profiles[CheatConfig.DefaultProfileName];
                profile.Modules.Player.LockHp = true;
                profile.Modules.Combat.PlayerInvincible = true;

                Assert.Equal(1, mgr.NotifyConfigChanged());
                DrainEventJsons();

                // 再开第二对 —— 只该推一次"锁蓝/无限蓝"。
                profile.Modules.Player.LockMp = true;
                profile.Modules.Combat.InfiniteMp = true;

                Assert.Equal(1, mgr.NotifyConfigChanged());
                var jsons = DrainEventJsons();
                Assert.Single(jsons);
                Assert.Contains("锁蓝", jsons[0]);
                Assert.Contains("无限蓝", jsons[0]);
            }
        }

        [Fact]
        public void NotifyConfigChanged_ResolveThenReEnable_PushesAgain()
        {
            // 关掉冲突后再次开启 —— 等价于"重新进入冲突态"，应再次推送。
            using (var mgr = BuildManager(out var ctx))
            {
                var profile = ctx.Config.Current.Profiles[CheatConfig.DefaultProfileName];
                profile.Modules.Player.LockHp = true;
                profile.Modules.Combat.PlayerInvincible = true;

                Assert.Equal(1, mgr.NotifyConfigChanged());
                DrainEventJsons();

                // 解除：关掉无敌
                profile.Modules.Combat.PlayerInvincible = false;
                Assert.Equal(0, mgr.NotifyConfigChanged());
                Assert.Empty(DrainEventJsons());
                Assert.Empty(mgr.ActiveConflicts);

                // 重新开启
                profile.Modules.Combat.PlayerInvincible = true;
                Assert.Equal(1, mgr.NotifyConfigChanged());
                Assert.Single(DrainEventJsons());
            }
        }

        [Fact]
        public void NotifyConfigChanged_DoesNotForceCloseFeatures()
        {
            // R24.9 明确：不强制关闭任意一方。验证调用前后字段值未被修改。
            using (var mgr = BuildManager(out var ctx))
            {
                var profile = ctx.Config.Current.Profiles[CheatConfig.DefaultProfileName];
                profile.Modules.Player.LockHp = true;
                profile.Modules.Combat.PlayerInvincible = true;
                profile.Modules.Time.SkipBehaviorCost = true;
                profile.Modules.Time.InfiniteTiLi = true;

                mgr.NotifyConfigChanged();

                Assert.True(profile.Modules.Player.LockHp);
                Assert.True(profile.Modules.Combat.PlayerInvincible);
                Assert.True(profile.Modules.Time.SkipBehaviorCost);
                Assert.True(profile.Modules.Time.InfiniteTiLi);
            }
        }

        // ---- 多 profile ----------------------------------------------------

        [Fact]
        public void NotifyConfigChanged_OnlyChecksActiveProfile()
        {
            // 只检查 ActiveProfile，非激活 profile 上的冲突不应触发提示。
            using (var mgr = BuildManager(out var ctx))
            {
                var cfg = ctx.Config.Current;

                var idle = new ProfileConfig();
                idle.Modules.Player.LockHp = true;
                idle.Modules.Combat.PlayerInvincible = true;
                cfg.Profiles["idle"] = idle;
                // 当前激活仍为 default，里面没冲突。
                Assert.Equal(CheatConfig.DefaultProfileName, cfg.ActiveProfile);

                Assert.Equal(0, mgr.NotifyConfigChanged());
                Assert.Empty(DrainEventJsons());
            }
        }

        [Fact]
        public void NotifyConfigChanged_FollowsActiveProfileSwitch()
        {
            using (var mgr = BuildManager(out var ctx))
            {
                var cfg = ctx.Config.Current;

                // default 无冲突；alt 冲突。
                var alt = new ProfileConfig();
                alt.Modules.Player.LockHp = true;
                alt.Modules.Combat.PlayerInvincible = true;
                cfg.Profiles["alt"] = alt;

                Assert.Equal(0, mgr.NotifyConfigChanged());
                DrainEventJsons();

                // 切换到 alt → 应推一次。
                cfg.ActiveProfile = "alt";
                Assert.Equal(1, mgr.NotifyConfigChanged());
                var jsons = DrainEventJsons();
                Assert.Single(jsons);
                Assert.Contains("锁血", jsons[0]);
            }
        }
    }
}
