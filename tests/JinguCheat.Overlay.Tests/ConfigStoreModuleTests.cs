using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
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
    // ConfigStoreModule 单元测试(任务 9.2,覆盖 R23.4 / R23.5 / R23.6 / R23.8)
    //
    // 设计要点:
    //   1) 完全在 xUnit 进程内,通过共享段 ring + 临时目录 ConfigStore + Fake 模块清单,
    //      不依赖 Assembly-CSharp.dll,也不需要 CheatManager 真实装配。
    //   2) 模块自身无状态,主要观察点是"5 个 op 的 happy / sad path + 元数据 + ProfileManager 委派"。
    //   3) ProfileManager 共享 ConfigStore + CheatEventStream:与生产路径一致地走真实 SwitchProfile,
    //      确保 profile-changed 事件帧落入事件 ring。
    // =========================================================================

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class ConfigStoreModuleTests : IDisposable
    {
        // ---- 共享 ring + temp dirs --------------------------------------------

        private const long EventRingOffset = 0;
        private const uint EventCapacity = 16 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;

        private readonly string _tmpRoot;
        private readonly string _tmpConfigPath;

        public ConfigStoreModuleTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpRoot = Path.Combine(Path.GetTempPath(), "JinguCheatTest_ConfigMod_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tmpRoot);
            _tmpConfigPath = Path.Combine(_tmpRoot, "JinguCheat.Cheats.json");
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (Directory.Exists(_tmpRoot)) Directory.Delete(_tmpRoot, true); } catch { /* ignore */ }
        }

        // ---- Fake 模块 --------------------------------------------------------

        /// <summary>
        /// 记录 Snapshot/Restore 调用与状态的轻量模块,无业务逻辑。
        /// </summary>
        private sealed class FakeModule : ICheatModule
        {
            public List<string> CallLog { get; } = new List<string>();
            public string LastRestoreState { get; private set; }
            public string SnapshotPayload { get; set; } = "";

            public FakeModule(string id) { Id = id; }
            public string Id { get; }
            public string DisplayName => Id;
            public SessionMask AvailableIn => SessionMask.All;
            public SessionMask ReadOnlyIn => 0;
            public int TickIntervalMs => 0;
            public IReadOnlyList<string> RequiredSymbols => Array.Empty<string>();

            public void OnRegister(CheatContext ctx) { }
            public void OnSessionEnter(SessionState state) { }
            public void OnSessionExit(SessionState state) { }
            public void Tick(long nowMs) { }
            public void Revert() { }
            public HealthReport GetHealth() => new HealthReport(Id, 0, 0, Array.Empty<string>());
            public CheatResponse Handle(CheatRequest req) => CheatResponse.Ok();

            public string Snapshot()
            {
                CallLog.Add("snapshot");
                return SnapshotPayload;
            }

            public void Restore(string state)
            {
                CallLog.Add("restore:" + (state ?? "<null>"));
                LastRestoreState = state;
            }
        }

        // ---- 工厂 -------------------------------------------------------------

        private (ConfigStoreModule module, CheatContext ctx, List<ICheatModule> modules) BuildModule()
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            config.Load();
            var hotkeys = new HotkeyProfile();
            // 请求 ring 不会被 ConfigStoreModule 路径触发,这里复用事件 ring 作为占位即可。
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("ConfigStoreModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            // 模块清单包含本 ConfigStoreModule + 两个 FakeModule。
            // ProfileManager 通过 modulesProvider 读到的就是这份清单。
            var moduleList = new List<ICheatModule>();
            var module = new ConfigStoreModule
            {
                ModulesProvider = () => moduleList,
            };
            moduleList.Add(module);
            module.OnRegister(ctx);

            return (module, ctx, moduleList);
        }

        private static IDictionary<string, object> ReadOkData(CheatResponse resp)
        {
            Assert.True(resp.IsOk, "response not ok: " + resp.ErrorCode + " " + resp.ErrorMessage);
            return Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
        }

        // ============================================================
        // 元数据
        // ============================================================

        [Fact]
        public void Metadata_MatchesDesignSection5()
        {
            var (module, _, _) = BuildModule();

            Assert.Equal("config", module.Id);
            Assert.Equal("配置存储", module.DisplayName);

            // AvailableIn = All ∪ Menu ∪ Boot —— 5 种状态全部命中
            Assert.True(module.AvailableIn.Contains(SessionState.Boot));
            Assert.True(module.AvailableIn.Contains(SessionState.Menu));
            Assert.True(module.AvailableIn.Contains(SessionState.Field));
            Assert.True(module.AvailableIn.Contains(SessionState.Combat));
            Assert.True(module.AvailableIn.Contains(SessionState.Minigame));

            Assert.Equal(SessionMask.None, module.ReadOnlyIn);
            Assert.Equal(0, module.TickIntervalMs);
            Assert.Empty(module.RequiredSymbols);
        }

        // ============================================================
        // op: list-profiles(R23.6)
        // ============================================================

        [Fact]
        public void ListProfiles_ReturnsDefaultAndActive()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("config", "list-profiles",
                new Dictionary<string, object>(), 1));

            var data = ReadOkData(resp);
            var profiles = Assert.IsAssignableFrom<IList<object>>(data["profiles"]);
            Assert.Contains(CheatConfig.DefaultProfileName, profiles);
            Assert.Equal(CheatConfig.DefaultProfileName, data["active"]);
        }

        [Fact]
        public void ListProfiles_AfterCreatingMultipleProfiles_ReturnsAll()
        {
            var (module, ctx, _) = BuildModule();
            // 用 ConfigStore 直接预置多 profile,避免依赖 ProfileManager.CreateProfile
            ctx.Config.Current.Profiles["Profile1"] = new ProfileConfig();
            ctx.Config.Current.Profiles["Profile2"] = new ProfileConfig();

            var resp = module.Handle(new CheatRequest("config", "list-profiles",
                new Dictionary<string, object>(), 1));

            var data = ReadOkData(resp);
            var profiles = Assert.IsAssignableFrom<IList<object>>(data["profiles"]);
            Assert.Contains(CheatConfig.DefaultProfileName, profiles);
            Assert.Contains("Profile1", profiles);
            Assert.Contains("Profile2", profiles);
        }

        // ============================================================
        // op: switch-profile(R23.6)
        // ============================================================

        [Fact]
        public void SwitchProfile_HappyPath_ChangesActiveAndPushesEvent()
        {
            var (module, ctx, _) = BuildModule();

            var resp = module.Handle(new CheatRequest("config", "switch-profile",
                new Dictionary<string, object> { { "name", "Profile1" } }, 1));

            var data = ReadOkData(resp);
            Assert.Equal("Profile1", data["active"]);
            Assert.Equal("Profile1", ctx.Config.Current.ActiveProfile);

            // ProfileManager.SwitchProfile 内部调 events.Push("profile-changed", ...) ——
            // 事件帧落在事件 ring,这里读出来确认 topic。
            Assert.True(_eventReader.TryDequeue(out var frame));
            string body = Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize,
                frame.Length - CheatControlConstants.FrameHeaderSize);
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicProfileChanged + "\"", body);
            Assert.Contains("\"to\":\"Profile1\"", body);
        }

        [Fact]
        public void SwitchProfile_TriggersSnapshotRestoreOnAllModules()
        {
            var (module, ctx, modules) = BuildModule();
            var modA = new FakeModule("a") { SnapshotPayload = "a-state" };
            var modB = new FakeModule("b") { SnapshotPayload = "b-state" };
            modules.Add(modA);
            modules.Add(modB);

            // 第一次切换:从 default 切到 Profile1,两个模块各被 Snapshot+Restore 一次
            module.Handle(new CheatRequest("config", "switch-profile",
                new Dictionary<string, object> { { "name", "Profile1" } }, 1));

            Assert.Contains("snapshot", modA.CallLog);
            Assert.Contains("restore:<null>", modA.CallLog); // Profile1 是新建的空 profile,Restore(null)
            Assert.Contains("snapshot", modB.CallLog);
            Assert.Contains("restore:<null>", modB.CallLog);
        }

        [Fact]
        public void SwitchProfile_NameMissing_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("config", "switch-profile",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void SwitchProfile_OverLimit_ReturnsBadRequest()
        {
            var (module, ctx, _) = BuildModule();
            // 预填 5 个 user profile 达到上限
            for (int i = 1; i <= ProfileManager.MaxUserProfiles; i++)
            {
                ctx.Config.Current.Profiles["P" + i] = new ProfileConfig();
            }

            // 第 6 个新名字应被 ProfileManager.SwitchProfile 拒绝
            var resp = module.Handle(new CheatRequest("config", "switch-profile",
                new Dictionary<string, object> { { "name", "Overflow" } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: export(R23.4 / R23.5)
        // ============================================================

        [Fact]
        public void Export_WritesConfigToTargetPath()
        {
            var (module, ctx, _) = BuildModule();
            ctx.Config.Current.Profiles["Profile1"] = new ProfileConfig();

            string dst = Path.Combine(_tmpRoot, "exports", "out.json");
            var resp = module.Handle(new CheatRequest("config", "export",
                new Dictionary<string, object> { { "path", dst } }, 1));

            Assert.True(resp.IsOk);
            Assert.True(File.Exists(dst));
            string text = File.ReadAllText(dst, Encoding.UTF8);
            // 至少能看到 Profile1 这个 key 被序列化进去
            Assert.Contains("Profile1", text);
        }

        [Fact]
        public void Export_PathMissing_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("config", "export",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: import(R23.4 / R23.5)
        // ============================================================

        [Fact]
        public void Import_HappyPath_OverridesCurrentConfig()
        {
            var (module, ctx, _) = BuildModule();

            // 准备一个外部配置文件:含一个 Profile1 + activeProfile=Profile1
            string src = Path.Combine(_tmpRoot, "external.json");
            string json = "{\"schemaVersion\":1,\"activeProfile\":\"Profile1\"," +
                          "\"profiles\":{\"default\":{},\"Profile1\":{}}}";
            File.WriteAllText(src, json, new UTF8Encoding(false));

            var resp = module.Handle(new CheatRequest("config", "import",
                new Dictionary<string, object> { { "path", src } }, 1));

            var data = ReadOkData(resp);
            Assert.Equal("Profile1", data["active"]);
            Assert.Equal("Profile1", ctx.Config.Current.ActiveProfile);
            Assert.True(ctx.Config.Current.Profiles.ContainsKey("Profile1"));
        }

        [Fact]
        public void Import_FileMissing_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            string nonExist = Path.Combine(_tmpRoot, "nope.json");
            var resp = module.Handle(new CheatRequest("config", "import",
                new Dictionary<string, object> { { "path", nonExist } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void Import_PathMissing_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("config", "import",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void Import_AppliesActiveProfileToModules()
        {
            var (module, ctx, modules) = BuildModule();
            var modA = new FakeModule("a");
            modules.Add(modA);

            // 外部配置: default profile 的 Other["a"] = "imported-state"
            string src = Path.Combine(_tmpRoot, "external.json");
            string json = "{\"schemaVersion\":1,\"activeProfile\":\"default\"," +
                          "\"profiles\":{\"default\":{\"modules\":{\"other\":{\"a\":\"imported-state\"}}}}}";
            File.WriteAllText(src, json, new UTF8Encoding(false));

            var resp = module.Handle(new CheatRequest("config", "import",
                new Dictionary<string, object> { { "path", src } }, 1));
            Assert.True(resp.IsOk);

            // 模块 a 应收到 Restore("imported-state")
            Assert.Contains("restore:imported-state", modA.CallLog);
        }

        // ============================================================
        // op: reset-all(R23.8)
        // ============================================================

        [Fact]
        public void ResetAll_RequiresConfirm()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("config", "reset-all",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void ResetAll_WithConfirm_ResetsConfigAndRestoresModules()
        {
            var (module, ctx, modules) = BuildModule();
            var modA = new FakeModule("a");
            modules.Add(modA);

            // 弄脏当前配置,确保 reset-all 能观察到差异
            ctx.Config.Current.ActiveProfile = "Profile1";
            ctx.Config.Current.Profiles["Profile1"] = new ProfileConfig();
            ctx.Config.Current.Profiles[CheatConfig.DefaultProfileName].Modules.Player.LockHp = true;

            var resp = module.Handle(new CheatRequest("config", "reset-all",
                new Dictionary<string, object> { { "confirm", true } }, 1));

            var data = ReadOkData(resp);
            Assert.Equal(CheatConfig.DefaultProfileName, data["active"]);

            // 配置回到默认:active=default,Profiles 仅含 default,Player.LockHp=false
            Assert.Equal(CheatConfig.DefaultProfileName, ctx.Config.Current.ActiveProfile);
            Assert.False(ctx.Config.Current.Profiles[CheatConfig.DefaultProfileName].Modules.Player.LockHp);

            // 模块 a 应收到 Restore(null) 表示"使用默认配置"
            Assert.Contains("restore:<null>", modA.CallLog);
        }

        // ============================================================
        // op 路由错误 + req == null
        // ============================================================

        [Fact]
        public void Handle_NullRequest_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(null);
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void Handle_UnknownOp_ReturnsOpNotFound()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("config", "no-such-op",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorOpNotFound, resp.ErrorCode);
        }
    }
}
