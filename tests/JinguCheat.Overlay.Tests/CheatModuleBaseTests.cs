using System;
using System.Collections;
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

// 给 GameBridge 类型起别名，避免 `GameBridge.GameBridge` 在子类作用域里被解析成
// "命名空间 GameBridge 中找不到类型 GameBridge" 的冲突。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// CheatModuleBase 单元测试。详见 design.md §3 与 tasks.md 6.3。
    /// </summary>
    /// <remarks>
    /// 验证目标：
    /// <list type="bullet">
    /// <item><description>生命周期路由：OnRegister / OnSessionEnter / OnTick / OnSessionExit / Revert
    /// 调用顺序与默认实现一致。</description></item>
    /// <item><description>熔断计数：<see cref="CheatModuleBase.FailureThreshold"/> 次连续 OnTick 异常
    /// 后切到 <c>IsTrippedOpen</c>，并触发一次 <c>OnRevert</c> + toast 推送。</description></item>
    /// <item><description>熔断后短路：<c>Tick</c> / <c>OnSessionEnter</c> / <c>OnSessionExit</c>
    /// 直接 return，不再继续调子类钩子。</description></item>
    /// <item><description>受保护辅助：<c>SnapshotCollection</c> + <c>RestoreCollection</c> round-trip 一致。</description></item>
    /// </list>
    /// 全部测试都通过一段进程内匿名 MMF + mini ring 来构造 CheatContext，
    /// 使得 <c>Ctx.Events.PushToast</c> 真正写入事件帧；测试再从 ring 上取出并 UTF-8 解码断言。
    /// </remarks>
    public sealed class CheatModuleBaseTests : IDisposable
    {
        // ---- 共享 fixture --------------------------------------------------

        private const long RingOffset = 0;
        private const uint Capacity = 4096;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;
        private readonly string _tmpConfigPath;

        public CheatModuleBaseTests()
        {
            _mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            _acc = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_acc, RingOffset, Capacity);

            _eventReader = new RingBufferReader(_acc, RingOffset, Capacity);
            _eventWriter = new RingBufferWriter(_acc, RingOffset, Capacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_CheatModuleBase_" + Guid.NewGuid().ToString("N") + ".json");
        }

        public void Dispose()
        {
            try { _acc?.Dispose(); } catch { /* ignore */ }
            try { _mmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
        }

        /// <summary>
        /// 构造一个完整的 <see cref="CheatContext"/>，事件流接到本测试夹具的 ring 上，
        /// 其它 8 个依赖给最小可行实例（不关心其行为）。
        /// </summary>
        private CheatContext CreateContext()
        {
            var bridge = new GameBridgeImpl();
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            var hotkeys = new HotkeyProfile();

            // CheatIpcServer 需要请求 ring 的 reader 与响应 ring 的 writer，复用同一段 mmf 也无所谓——
            // 本测试不会走 Pump 路径，构造完即闲置。
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("CheatModuleBaseTests");

            return new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);
        }

        /// <summary>
        /// 从事件 ring 取下一帧，验证统一头并返回 JSON 文本（与 CheatEventStreamTests 同款）。
        /// </summary>
        private string DequeueEventJson()
        {
            Assert.True(_eventReader.TryDequeue(out var frame), "期望事件 ring 中有一帧");
            uint length = BitConverter.ToUInt32(frame, 0);
            uint kind = BitConverter.ToUInt32(frame, 4);
            Assert.Equal(CheatRequest.KindEvent, kind);
            int bodyLen = (int)(length - CheatControlConstants.FrameHeaderSize);
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }

        // ---- 测试用模块 -----------------------------------------------------

        /// <summary>
        /// 记录所有钩子调用顺序的测试模块；可配置 <see cref="OnTick"/> 是否抛异常、
        /// <see cref="TakeSnapshot"/> 是否抛异常等，覆盖各分支。
        /// </summary>
        private sealed class RecordingModule : CheatModuleBase
        {
            public override string Id => "test-module";
            public override string DisplayName => "测试模块";
            public override SessionMask AvailableIn => SessionMask.All;
            public override CheatResponse Handle(CheatRequest req) => CheatResponse.Ok();

            public List<string> Calls { get; } = new List<string>();

            /// <summary>测试入口：把基类受保护的 <c>Originals</c> 暴露给外部断言。</summary>
            public IDictionary<string, object> ExposedOriginals => Originals;

            /// <summary>测试入口：把基类受保护的 <c>SnapshotTaken</c> 暴露给外部断言。</summary>
            public bool ExposedSnapshotTaken => SnapshotTaken;

            public bool ThrowOnRegister { get; set; }
            public bool ThrowOnTakeSnapshot { get; set; }
            public bool ThrowOnEnter { get; set; }
            public bool ThrowOnExit { get; set; }

            /// <summary>下一次 OnTick 是否抛；测试逐次设置以模拟"3 次连续异常"。</summary>
            public bool ThrowOnTick { get; set; }

            /// <summary>OnRevert 是否抛异常，验证熔断对 OnRevert 的容错。</summary>
            public bool ThrowOnRevert { get; set; }

            protected override void OnRegisterCore()
            {
                Calls.Add("OnRegisterCore");
                if (ThrowOnRegister) throw new InvalidOperationException("boom-register");
            }

            protected override void TakeSnapshot()
            {
                Calls.Add("TakeSnapshot");
                if (ThrowOnTakeSnapshot) throw new InvalidOperationException("boom-snapshot");
                Originals["m_hp"] = 123f;
                Originals["m_tiLi"] = 9;
            }

            protected override void OnEnter(SessionState state)
            {
                Calls.Add("OnEnter:" + state);
                if (ThrowOnEnter) throw new InvalidOperationException("boom-enter");
            }

            protected override void OnExit(SessionState state)
            {
                Calls.Add("OnExit:" + state);
                if (ThrowOnExit) throw new InvalidOperationException("boom-exit");
            }

            protected override void OnTick(long nowMs)
            {
                Calls.Add("OnTick:" + nowMs);
                if (ThrowOnTick) throw new InvalidOperationException("boom-tick");
            }

            protected override void OnRevert()
            {
                Calls.Add("OnRevert");
                if (ThrowOnRevert) throw new InvalidOperationException("boom-revert");
            }
        }

        // ---- OnRegister ----------------------------------------------------

        [Fact]
        public void OnRegister_NullContext_Throws()
        {
            var m = new RecordingModule();
            Assert.Throws<ArgumentNullException>(() => m.OnRegister(null));
        }

        [Fact]
        public void OnRegister_InvokesOnRegisterCore_AndRecordsCtx()
        {
            var m = new RecordingModule();
            var ctx = CreateContext();

            m.OnRegister(ctx);

            Assert.Equal(new[] { "OnRegisterCore" }, m.Calls);
            Assert.False(m.IsTrippedOpen);
        }

        [Fact]
        public void OnRegister_ExceptionTripsModule_AndPushesToast()
        {
            var m = new RecordingModule { ThrowOnRegister = true };
            m.OnRegister(CreateContext());

            Assert.True(m.IsTrippedOpen);
            // 熔断走 OnRevert，但此时 _snapshotTaken=false → OnRevert 仍会被 Trip 直接调一次
            Assert.Contains("OnRevert", m.Calls);
            // toast 已写入事件 ring
            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicToast + "\"", json);
            Assert.Contains("\"level\":\"error\"", json);
            Assert.Contains("test-module", json);
        }

        // ---- OnSessionEnter / TakeSnapshot ---------------------------------

        [Fact]
        public void OnSessionEnter_FirstTime_PullsSnapshotThenCallsOnEnter()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.Calls.Clear();

            m.OnSessionEnter(SessionState.Field);

            Assert.Equal(new[] { "TakeSnapshot", "OnEnter:Field" }, m.Calls);
            Assert.False(m.IsTrippedOpen);
        }

        [Fact]
        public void OnSessionEnter_SecondTime_DoesNotResnapshot()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);
            m.Calls.Clear();

            m.OnSessionEnter(SessionState.Combat);

            // 第二次进入仅调 OnEnter，不重拍快照（保证 Revert 始终回到首启前状态）
            Assert.Equal(new[] { "OnEnter:Combat" }, m.Calls);
        }

        [Fact]
        public void OnSessionEnter_TakeSnapshotThrows_TripsImmediately()
        {
            var m = new RecordingModule { ThrowOnTakeSnapshot = true };
            m.OnRegister(CreateContext());
            m.Calls.Clear();

            m.OnSessionEnter(SessionState.Field);

            Assert.True(m.IsTrippedOpen);
            // OnEnter 不应被调用——TakeSnapshot 抛异常后立即 return
            Assert.DoesNotContain("OnEnter:Field", m.Calls);
            // 事件 ring 上必须有一帧 toast
            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicToast + "\"", json);
        }

        // ---- OnTick & 熔断计数 ---------------------------------------------

        [Fact]
        public void OnTick_NoException_CountStaysZero()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);

            for (int i = 0; i < 5; i++) m.Tick(i);

            Assert.Equal(0, m.ConsecutiveFailures);
            Assert.False(m.IsTrippedOpen);
        }

        [Fact]
        public void OnTick_OneException_IncrementsButDoesNotTrip()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);
            m.Calls.Clear();

            m.ThrowOnTick = true;
            m.Tick(100);

            Assert.Equal(1, m.ConsecutiveFailures);
            Assert.False(m.IsTrippedOpen);
        }

        [Fact]
        public void OnTick_TwoExceptions_StillNotTripped()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);
            m.ThrowOnTick = true;

            m.Tick(1);
            m.Tick(2);

            Assert.Equal(2, m.ConsecutiveFailures);
            Assert.False(m.IsTrippedOpen);
        }

        [Fact]
        public void OnTick_ThreeExceptions_TripsAndCallsRevertAndPushesToast()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);

            // 拍完快照后清掉记录，便于断言后续顺序
            Assert.Equal(2, m.ExposedOriginals.Count);
            m.Calls.Clear();

            // 把上一帧 toast（如果有）也吞掉。OnSessionEnter 路径不应推 toast，做防御断言：
            Assert.False(_eventReader.TryDequeue(out _),
                "OnSessionEnter 成功路径不应产生事件帧");

            m.ThrowOnTick = true;
            m.Tick(1);
            m.Tick(2);
            m.Tick(3);

            Assert.True(m.IsTrippedOpen);
            // OnRevert 在熔断路径上同步触发一次
            Assert.Contains("OnRevert", m.Calls);
            // toast 帧必须落到事件 ring
            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicToast + "\"", json);
            Assert.Contains("\"level\":\"error\"", json);
            Assert.Contains("已自动禁用", json);
        }

        [Fact]
        public void OnTick_SuccessAfterTwoFailures_ResetsCounter()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);

            m.ThrowOnTick = true;
            m.Tick(1);
            m.Tick(2);
            Assert.Equal(2, m.ConsecutiveFailures);

            // 中间一次成功 → 计数清零，再连续 2 次抛也不会熔断
            m.ThrowOnTick = false;
            m.Tick(3);
            Assert.Equal(0, m.ConsecutiveFailures);

            m.ThrowOnTick = true;
            m.Tick(4);
            m.Tick(5);
            Assert.False(m.IsTrippedOpen);
            Assert.Equal(2, m.ConsecutiveFailures);
        }

        // ---- 熔断后短路 -----------------------------------------------------

        [Fact]
        public void AfterTripped_TickAndOnSessionEnterAndOnSessionExitAreNoop()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);

            m.ThrowOnTick = true;
            m.Tick(1); m.Tick(2); m.Tick(3);
            Assert.True(m.IsTrippedOpen);

            // 清掉熔断本身写入的 toast 帧，便于后续 ring 断言
            DequeueEventJson();

            // 清空记录后再触发任何生命周期方法都不应跑子类钩子
            m.Calls.Clear();
            m.ThrowOnTick = false;

            m.Tick(100);
            m.OnSessionEnter(SessionState.Combat);
            m.OnSessionExit(SessionState.Combat);

            Assert.Empty(m.Calls);
            // 再次 Tick 也不应推送任何事件
            Assert.False(_eventReader.TryDequeue(out _));
        }

        [Fact]
        public void AfterTripped_HandleStillRoutesToSubclass()
        {
            // Handle 是子类自己实现的；基类没有"熔断短路 Handle"的语义（IPC 入口由 router 决定）。
            // 这里仅作为反向断言，避免后续重构时把 Handle 也短路掉。
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);

            m.ThrowOnTick = true;
            m.Tick(1); m.Tick(2); m.Tick(3);

            var resp = m.Handle(new CheatRequest("test-module", "ping", new Dictionary<string, object>(), 0));
            Assert.True(resp.IsOk);
        }

        // ---- Revert ---------------------------------------------------------

        [Fact]
        public void Revert_BeforeSnapshot_IsNoop()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());

            m.Revert();

            Assert.DoesNotContain("OnRevert", m.Calls);
            Assert.Empty(m.ExposedOriginals);
        }

        [Fact]
        public void Revert_AfterSnapshot_CallsOnRevertAndClearsOriginals()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);
            Assert.NotEmpty(m.ExposedOriginals);

            m.Calls.Clear();
            m.Revert();

            Assert.Equal(new[] { "OnRevert" }, m.Calls);
            Assert.Empty(m.ExposedOriginals);
            Assert.False(m.ExposedSnapshotTaken);
        }

        [Fact]
        public void Revert_OnRevertThrows_StillClearsSnapshotState()
        {
            // 即便子类 OnRevert 抛异常，基类也必须把 _snapshotTaken / Originals 清掉，
            // 否则下次 OnSessionEnter 会跳过 TakeSnapshot 导致快照与现状错位。
            var m = new RecordingModule { ThrowOnRevert = true };
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);
            m.Calls.Clear();

            m.Revert();

            Assert.Empty(m.ExposedOriginals);
            Assert.False(m.ExposedSnapshotTaken);
        }

        [Fact]
        public void Revert_AfterRevert_CanResnapshotOnNextEnter()
        {
            var m = new RecordingModule();
            m.OnRegister(CreateContext());

            m.OnSessionEnter(SessionState.Field);
            m.Revert();
            m.Calls.Clear();

            m.OnSessionEnter(SessionState.Field);

            // 第二次进入应当重新 TakeSnapshot（首次进入语义）
            Assert.Equal(new[] { "TakeSnapshot", "OnEnter:Field" }, m.Calls);
        }

        // ---- OnSessionExit 异常隔离 ----------------------------------------

        [Fact]
        public void OnSessionExit_Throws_DoesNotTripModule()
        {
            // 退场异常常见于"游戏对象已被销毁"，不应升级为熔断。
            var m = new RecordingModule { ThrowOnExit = true };
            m.OnRegister(CreateContext());
            m.OnSessionEnter(SessionState.Field);

            m.OnSessionExit(SessionState.Field);

            Assert.False(m.IsTrippedOpen);
            Assert.Equal(0, m.ConsecutiveFailures);
        }

        // ---- SnapshotCollection / RestoreCollection -----------------------

        /// <summary>
        /// 暴露受保护静态辅助方法的中转模块，方便测试不通过反射访问。
        /// </summary>
        private sealed class HelperHost : CheatModuleBase
        {
            public override string Id => "helper";
            public override string DisplayName => "helper";
            public override CheatResponse Handle(CheatRequest req) => CheatResponse.Ok();

            public new static Dictionary<TKey, TValue> SnapshotCollection<TKey, TValue>(IDictionary src)
                => CheatModuleBase.SnapshotCollection<TKey, TValue>(src);

            public new static void RestoreCollection<TKey, TValue>(IDictionary tgt, Dictionary<TKey, TValue> snap)
                => CheatModuleBase.RestoreCollection<TKey, TValue>(tgt, snap);
        }

        [Fact]
        public void SnapshotCollection_NullSource_ReturnsEmptyDictionary()
        {
            var snap = HelperHost.SnapshotCollection<int, string>(null);
            Assert.NotNull(snap);
            Assert.Empty(snap);
        }

        [Fact]
        public void SnapshotCollection_CopiesEntries_AndIsIndependentOfSource()
        {
            var src = new Hashtable
            {
                { 1, "a" },
                { 2, "b" },
                { 3, "c" },
            };

            var snap = HelperHost.SnapshotCollection<int, string>(src);

            Assert.Equal(3, snap.Count);
            Assert.Equal("a", snap[1]);
            Assert.Equal("b", snap[2]);
            Assert.Equal("c", snap[3]);

            // 修改原集合不影响快照
            src[1] = "z";
            src.Remove(2);
            src.Add(4, "d");
            Assert.Equal("a", snap[1]);
            Assert.Contains(2, snap.Keys);
            Assert.DoesNotContain(4, snap.Keys);
        }

        [Fact]
        public void SnapshotCollection_TypeMismatchEntries_AreSkipped()
        {
            // 游戏更新让某条目类型漂移时，宁可拍不完整快照也不要让 OnEnter 整个失败。
            var src = new Hashtable
            {
                { 1, "ok" },
                { "string-key-skipped", "x" },
                { 2, 42 },           // value 类型不符 → 跳过
            };

            var snap = HelperHost.SnapshotCollection<int, string>(src);
            Assert.Single(snap);
            Assert.Equal("ok", snap[1]);
        }

        [Fact]
        public void RestoreCollection_RoundTrip_ReproducesOriginal()
        {
            // 模拟"游戏字典 → 快照 → 业务往字典塞东西 → Revert"的全流程。
            var game = new Hashtable
            {
                { 1, "a" },
                { 2, "b" },
            };
            var snap = HelperHost.SnapshotCollection<int, string>(game);

            // 模拟批量"全部解锁"：往游戏字典里再塞 5 项
            for (int i = 100; i < 105; i++) game[i] = "auto-" + i;
            Assert.Equal(7, game.Count);

            HelperHost.RestoreCollection<int, string>(game, snap);

            Assert.Equal(2, game.Count);
            Assert.Equal("a", game[1]);
            Assert.Equal("b", game[2]);
            Assert.False(game.ContainsKey(100));
        }

        [Fact]
        public void RestoreCollection_NullTargetOrSnapshot_IsNoop()
        {
            HelperHost.RestoreCollection<int, string>(null, new Dictionary<int, string> { { 1, "a" } });
            HelperHost.RestoreCollection<int, string>(new Hashtable(), null);
            // 仅断言"不抛异常"
        }
    }
}
