using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// <see cref="ProfileManager"/> 切换流水线的单元测试，覆盖 R23.6：
    /// Snapshot all → SwitchProfile → Restore all → 推送 profile-changed。
    /// </summary>
    public sealed class ProfileManagerTests : IDisposable
    {
        private readonly string _tempDir;

        // 与 CheatEventStreamTests 同样的 ring 装配方式，避免复用全局命名段污染并发测试。
        private const long RingOffset = 0;
        private const uint Capacity = 4096;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly RingBufferReader _reader;
        private readonly RingBufferWriter _writer;

        public ProfileManagerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "JinguCheat.ProfileManagerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);

            _mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            _acc = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_acc, RingOffset, Capacity);
            _reader = new RingBufferReader(_acc, RingOffset, Capacity);
            _writer = new RingBufferWriter(_acc, RingOffset, Capacity);
        }

        public void Dispose()
        {
            try { _acc?.Dispose(); } catch { }
            try { _mmf?.Dispose(); } catch { }
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
            catch { }
        }

        // ---- 测试 fixture --------------------------------------------------

        private string ConfigPath() => Path.Combine(_tempDir, "JinguCheat.Cheats.json");

        /// <summary>记录 Snapshot/Restore 调用顺序的桩模块。</summary>
        private sealed class FakeModule : ICheatModule
        {
            public List<string> CallLog { get; } = new List<string>();
            public string LastRestoreState { get; private set; }
            public string SnapshotPayload { get; set; } = "{\"v\":1}";

            public FakeModule(string id, List<string> globalLog = null)
            {
                Id = id;
                _globalLog = globalLog;
            }

            private readonly List<string> _globalLog;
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
            public CheatResponse Handle(CheatRequest req) => CheatResponse.Ok(null);

            public string Snapshot()
            {
                CallLog.Add("snapshot");
                _globalLog?.Add(Id + ":snapshot");
                return SnapshotPayload;
            }

            public void Restore(string state)
            {
                CallLog.Add("restore:" + (state ?? "<null>"));
                LastRestoreState = state;
                _globalLog?.Add(Id + ":restore");
            }
        }

        private (ConfigStore store, CheatEventStream events) NewStoreAndStream()
        {
            var store = new ConfigStore(ConfigPath());
            store.Load();
            var stream = new CheatEventStream(_writer);
            return (store, stream);
        }

        /// <summary>从事件 ring 取下一帧并返回 JSON 文本，复用 CheatEventStreamTests 的解码逻辑。</summary>
        private string DequeueEventJson()
        {
            Assert.True(_reader.TryDequeue(out var frame), "期望事件 ring 中有一帧");
            int bodyLen = (int)(BitConverter.ToUInt32(frame, 0) - CheatControlConstants.FrameHeaderSize);
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }

        // ---- 构造校验 ------------------------------------------------------

        [Fact]
        public void Constructor_NullStore_Throws()
        {
            var (_, events) = NewStoreAndStream();
            Assert.Throws<ArgumentNullException>(() =>
                new ProfileManager(null, events, () => Array.Empty<ICheatModule>()));
        }

        [Fact]
        public void Constructor_NullEvents_Throws()
        {
            var (store, _) = NewStoreAndStream();
            Assert.Throws<ArgumentNullException>(() =>
                new ProfileManager(store, null, () => Array.Empty<ICheatModule>()));
        }

        [Fact]
        public void Constructor_NullModulesProvider_Throws()
        {
            var (store, events) = NewStoreAndStream();
            Assert.Throws<ArgumentNullException>(() =>
                new ProfileManager(store, events, null));
        }

        // ---- ListProfiles --------------------------------------------------

        [Fact]
        public void ListProfiles_ReturnsAtLeastDefault()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            var list = pm.ListProfiles();
            Assert.Contains(CheatConfig.DefaultProfileName, list);
        }

        // ---- SwitchProfile -------------------------------------------------

        [Fact]
        public void SwitchProfile_EmptyName_ReturnsFalseAndDoesNotPush()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            Assert.False(pm.SwitchProfile(null));
            Assert.False(pm.SwitchProfile(string.Empty));
            Assert.False(_reader.TryDequeue(out _));
        }

        [Fact]
        public void SwitchProfile_SameAsActive_NoOpAndDoesNotPush()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            Assert.True(pm.SwitchProfile(CheatConfig.DefaultProfileName));
            // no-op：不应推送 profile-changed 事件
            Assert.False(_reader.TryDequeue(out _));
            Assert.Equal(CheatConfig.DefaultProfileName, pm.ActiveProfile);
        }

        [Fact]
        public void SwitchProfile_CallsSnapshotOnAllModulesBeforeRestore()
        {
            var (store, events) = NewStoreAndStream();

            var globalLog = new List<string>();
            var modA = new FakeModule("player", globalLog) { SnapshotPayload = "{\"hp\":1}" };
            var modB = new FakeModule("inventory", globalLog) { SnapshotPayload = "{\"items\":[1,2]}" };

            var pm = new ProfileManager(store, events, () => new ICheatModule[] { modA, modB });

            Assert.True(pm.SwitchProfile("Profile1"));

            // 顺序：所有 snapshot 必须先于所有 restore
            int firstRestoreIndex = globalLog.FindIndex(e => e.EndsWith(":restore"));
            int lastSnapshotIndex = globalLog.FindLastIndex(e => e.EndsWith(":snapshot"));
            Assert.True(firstRestoreIndex > lastSnapshotIndex,
                "所有模块的 Snapshot 必须先于任意 Restore：log=" + string.Join(",", globalLog));

            // 每个模块都有一次 snapshot + 一次 restore
            Assert.Contains("snapshot", modA.CallLog);
            Assert.Contains("snapshot", modB.CallLog);
            Assert.Equal(2, modA.CallLog.Count);
            Assert.Equal(2, modB.CallLog.Count);
        }

        [Fact]
        public void SwitchProfile_PersistsSnapshotIntoOldProfile()
        {
            var (store, events) = NewStoreAndStream();
            var mod = new FakeModule("player") { SnapshotPayload = "{\"hp\":42}" };
            var pm = new ProfileManager(store, events, () => new[] { (ICheatModule)mod });

            Assert.True(pm.SwitchProfile("Profile1"));

            // 旧 default profile 的 Other["player"] 应当存了我们的 snapshot 字符串
            var defaultProfile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            Assert.True(defaultProfile.Modules.Other.TryGetValue("player", out var stored));
            Assert.Equal("{\"hp\":42}", stored);
        }

        [Fact]
        public void SwitchProfile_RestoresFromTargetProfileWhenStateExists()
        {
            var (store, events) = NewStoreAndStream();

            // 预置 Profile1 中已有 "player" → "{\"hp\":99}"
            var p1 = new ProfileConfig();
            p1.Modules.Other["player"] = "{\"hp\":99}";
            store.Current.Profiles["Profile1"] = p1;

            var mod = new FakeModule("player") { SnapshotPayload = "{\"hp\":1}" };
            var pm = new ProfileManager(store, events, () => new[] { (ICheatModule)mod });

            Assert.True(pm.SwitchProfile("Profile1"));

            Assert.Equal("{\"hp\":99}", mod.LastRestoreState);
        }

        [Fact]
        public void SwitchProfile_ToNewProfile_RestoreReceivesNullState()
        {
            var (store, events) = NewStoreAndStream();
            var mod = new FakeModule("player");
            var pm = new ProfileManager(store, events, () => new[] { (ICheatModule)mod });

            Assert.True(pm.SwitchProfile("FreshSlot"));

            // 目标 profile 之前不存在，restore 时应收到 null（接口约定为"使用默认配置"）。
            Assert.Null(mod.LastRestoreState);
            Assert.Contains("restore:<null>", mod.CallLog);
        }

        [Fact]
        public void SwitchProfile_UpdatesActiveProfileField()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            Assert.True(pm.SwitchProfile("Profile2"));
            Assert.Equal("Profile2", pm.ActiveProfile);
            Assert.Equal("Profile2", store.Current.ActiveProfile);
        }

        [Fact]
        public void SwitchProfile_PushesProfileChangedEventWithFromAndTo()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            Assert.True(pm.SwitchProfile("Profile1"));

            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicProfileChanged + "\"", json);
            Assert.Contains("\"from\":\"" + CheatConfig.DefaultProfileName + "\"", json);
            Assert.Contains("\"to\":\"Profile1\"", json);
        }

        [Fact]
        public void SwitchProfile_MarksConfigStoreDirty()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            Assert.False(store.IsDirty);
            Assert.True(pm.SwitchProfile("Profile1"));
            Assert.True(store.IsDirty);
        }

        [Fact]
        public void SwitchProfile_ToleratesModuleSnapshotException()
        {
            var (store, events) = NewStoreAndStream();

            var modA = new FailingSnapshotModule("bad");
            var modB = new FakeModule("good");
            var pm = new ProfileManager(store, events, () => new ICheatModule[] { modA, modB });

            // 单模块抛异常不应阻断切换流程：另一个模块仍应被 Snapshot+Restore，profile-changed 仍应推送
            Assert.True(pm.SwitchProfile("Profile1"));
            Assert.Equal("Profile1", store.Current.ActiveProfile);
            Assert.Equal(2, modB.CallLog.Count); // snapshot + restore
        }

        [Fact]
        public void SwitchProfile_ExceedingMaxUserProfiles_RefusesNewSlot()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            // 先创建 5 个 user profile，等于上限
            for (int i = 1; i <= ProfileManager.MaxUserProfiles; i++)
            {
                Assert.True(pm.SwitchProfile("Profile" + i),
                    "在上限内的切换应该成功，i=" + i);
            }

            // 第 6 个新槽位：应该被拒绝
            Assert.False(pm.SwitchProfile("Profile6"));

            // 但是切到已存在的 profile 应仍然成功
            Assert.True(pm.SwitchProfile("Profile1"));
        }

        // ---- CreateProfile / DeleteProfile --------------------------------

        [Fact]
        public void CreateProfile_AddsEmptySlotAndMarksDirty()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            Assert.True(pm.CreateProfile("Slot1"));
            Assert.Contains("Slot1", store.Current.Profiles.Keys);
            Assert.True(store.IsDirty);
        }

        [Fact]
        public void CreateProfile_DuplicateName_ReturnsFalse()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            Assert.True(pm.CreateProfile("Slot1"));
            Assert.False(pm.CreateProfile("Slot1"));
        }

        [Fact]
        public void DeleteProfile_DefaultName_IsRefused()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            Assert.False(pm.DeleteProfile(CheatConfig.DefaultProfileName));
            Assert.Contains(CheatConfig.DefaultProfileName, store.Current.Profiles.Keys);
        }

        [Fact]
        public void DeleteProfile_NonExistent_ReturnsFalse()
        {
            var (store, events) = NewStoreAndStream();
            var pm = new ProfileManager(store, events, () => Array.Empty<ICheatModule>());

            Assert.False(pm.DeleteProfile("Ghost"));
        }

        [Fact]
        public void DeleteProfile_ActiveOne_FallsBackToDefaultBeforeRemoval()
        {
            var (store, events) = NewStoreAndStream();
            var mod = new FakeModule("player");
            var pm = new ProfileManager(store, events, () => new[] { (ICheatModule)mod });

            Assert.True(pm.SwitchProfile("Profile1"));
            // 清空 ring 中 profile-changed 帧，便于后续断言只剩一帧
            Assert.True(_reader.TryDequeue(out _));

            Assert.True(pm.DeleteProfile("Profile1"));
            Assert.Equal(CheatConfig.DefaultProfileName, store.Current.ActiveProfile);
            Assert.DoesNotContain("Profile1", store.Current.Profiles.Keys);

            // 删除前的 fallback 切换应该推过一次 profile-changed
            string json = DequeueEventJson();
            Assert.Contains("\"to\":\"" + CheatConfig.DefaultProfileName + "\"", json);
        }

        // ---- helpers -------------------------------------------------------

        /// <summary>Snapshot 阶段抛异常的桩模块，用以验证容错。</summary>
        private sealed class FailingSnapshotModule : ICheatModule
        {
            public FailingSnapshotModule(string id) { Id = id; }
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
            public CheatResponse Handle(CheatRequest req) => CheatResponse.Ok(null);
            public string Snapshot() => throw new InvalidOperationException("boom");
            public void Restore(string state) { /* tolerate */ }
        }
    }
}
