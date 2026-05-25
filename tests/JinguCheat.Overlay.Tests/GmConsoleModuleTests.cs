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
    // GmConsoleModule 单元测试（任务 9.3，覆盖 R20.1）
    //
    // 设计要点:
    //   1) 直接复用 UIManagerProxyTests.cs 中已声明的 FakeUIManager / FakeWindowType,
    //      无需在本文件重复定义。两份测试文件同处一个 assembly,Fake* 类型可见。
    //   2) FakeUIManager.Instance 是静态字段,每个用例 Dispose 时清理,避免测试串扰。
    //      CheatManagerTests / UIManagerProxyTests 也走这套约定。
    //   3) Bridge 用 action => action() 同步调度器:UIManagerProxy.OpenUI 走 Invoke 异步派发,
    //      同步调度让我们在测试方法中能立即断言 FakeUIManager.OpenCalls 的副作用。
    //   4) 共享段事件 ring 仅作占位让 CheatEventStream 构造通过,测试不去断言事件帧 ——
    //      gm-console 当前不推任何事件。
    // =========================================================================

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class GmConsoleModuleTests : IDisposable
    {
        // ---- 共享 ring(占位)+ temp config ------------------------------------

        private const long EventRingOffset = 0;
        private const uint EventCapacity = 16 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;

        private readonly string _tmpConfigPath;

        public GmConsoleModuleTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_GmConsole_" + Guid.NewGuid().ToString("N") + ".json");
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }

            // 静态单例必须每用例清理,避免污染同 assembly 内其他测试
            FakeUIManager.Instance = null;
        }

        // ---- 工厂 -----------------------------------------------------------

        /// <summary>
        /// 构造 GmConsoleModule + 已 OnRegister 的 CheatContext。
        /// 默认让 UIManagerProxy 走 FakeUIManager + FakeWindowType,可以同步驱动出"OpenUI 命中"路径。
        /// </summary>
        /// <param name="windowTypeOverride">注入到 GmConsoleModule.WindowTypeEnumNameOverride;
        /// 传 null 则模块走 DefaultWindowTypeEnumName(<c>WindowType</c>),配合"WindowType 缺失"用例。</param>
        /// <param name="proxyOverride">直接注入 UIManagerProxy;为 null 时模块自行基于 bridge 构造。
        /// 但模块默认构造的 proxy 用的是 DefaultWindowTypeEnumName(<c>WindowType</c>),
        /// 在 xUnit 没有 Assembly-CSharp.dll 的环境下 OpenUI 必然失败 ——
        /// 因此 happy path 测试必须显式注入指向 FakeWindowType 的 proxy。</param>
        private (GmConsoleModule module, CheatContext ctx) BuildModule(
            string windowTypeOverride = null,
            UIManagerProxy proxyOverride = null)
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            config.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("GmConsoleModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            var module = new GmConsoleModule
            {
                WindowTypeEnumNameOverride = windowTypeOverride,
                UIManagerProxyOverride = proxyOverride,
            };
            module.OnRegister(ctx);
            return (module, ctx);
        }

        /// <summary>
        /// 用 FakeUIManager + FakeWindowType 织成的 UIManagerProxy。
        /// EnumValue 走 FakeWindowType 的解析,OpenUI 派发到 FakeUIManager.OpenCalls。
        /// </summary>
        private static UIManagerProxy MakeFakeProxy(GameBridgeImpl bridge)
        {
            return new UIManagerProxy(
                bridge,
                uiManagerTypeName: typeof(FakeUIManager).FullName,
                windowTypeEnumName: typeof(FakeWindowType).FullName);
        }

        // ============================================================
        // 元数据(对应 design.md §5 表 + §M19)
        // ============================================================

        [Fact]
        public void Metadata_MatchesDesignSection5()
        {
            var (module, _) = BuildModule();

            Assert.Equal("gm-console", module.Id);
            Assert.Equal("GM 控制台", module.DisplayName);

            // AvailableIn = All ∪ Menu —— 不含 Boot,其他 4 状态全命中
            Assert.False(module.AvailableIn.Contains(SessionState.Boot));
            Assert.True(module.AvailableIn.Contains(SessionState.Menu));
            Assert.True(module.AvailableIn.Contains(SessionState.Field));
            Assert.True(module.AvailableIn.Contains(SessionState.Combat));
            Assert.True(module.AvailableIn.Contains(SessionState.Minigame));

            Assert.Equal(SessionMask.None, module.ReadOnlyIn);
            Assert.Equal(0, module.TickIntervalMs);

            // RequiredSymbols 至少声明 UIManager + WindowType
            Assert.Contains("UIManager", module.RequiredSymbols);
            Assert.Contains("WindowType", module.RequiredSymbols);
        }

        // ============================================================
        // op: open-gm-window —— happy path
        // ============================================================

        [Fact]
        public void OpenGmWindow_HappyPath_DispatchesOpenUI_AndReturnsOk()
        {
            // arrange:挂上 FakeUIManager.Instance + 把 proxy 指向 FakeWindowType
            FakeUIManager.Instance = new FakeUIManager();
            var bridge = new GameBridgeImpl(action => action(), null);
            var (module, _) = BuildModuleWithBridge(
                bridge,
                windowTypeOverride: typeof(FakeWindowType).FullName,
                proxyOverride: MakeFakeProxy(bridge));

            // act
            var resp = module.Handle(new CheatRequest(
                "gm-console", "open-gm-window",
                new Dictionary<string, object>(), correlationId: 7));

            // assert: 1) 响应 OK + payload.window = "GmWindow"
            Assert.True(resp.IsOk, "expected OK, got " + resp.ErrorCode + " / " + resp.ErrorMessage);
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            Assert.Equal("GmWindow", data["window"]);

            // 2) UIManager.OpenUI 被调用一次,参数为 GmWindow 枚举值
            var call = Assert.Single(FakeUIManager.Instance.OpenCalls);
            Assert.Equal(FakeWindowType.GmWindow, call.type);
            Assert.Empty(call.args); // 没有额外参数

            // 3) 窗口副作用:GmWindow 进入 Opens 集合(由 FakeUIManager.OpenUI 内部添加)
            Assert.Contains(FakeWindowType.GmWindow, FakeUIManager.Instance.Opens);
        }

        // ============================================================
        // op: open-gm-window —— WindowType 不存在
        // ============================================================

        [Fact]
        public void OpenGmWindow_WindowTypeMissing_ReturnsWindowNotFound()
        {
            // arrange: 走默认的 DefaultWindowTypeEnumName(<c>WindowType</c>)。
            // xUnit 进程没有加载 Assembly-CSharp.dll,所以 ReflectionCache.ResolveType("WindowType")
            // 必定返回 null —— 触发 GmConsoleModule 的"WindowType 缺失"分支。
            var (module, _) = BuildModule(windowTypeOverride: null, proxyOverride: null);

            var resp = module.Handle(new CheatRequest(
                "gm-console", "open-gm-window",
                new Dictionary<string, object>(), correlationId: 7));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorWindowNotFound, resp.ErrorCode);
            Assert.Contains("GmWindow", resp.ErrorMessage);
        }

        [Fact]
        public void OpenGmWindow_WindowTypeOverridePointsToMissingType_ReturnsWindowNotFound()
        {
            // arrange: 把 windowType 指向一个不存在的类型。
            // EnumValue 内部 ResolveType -> null -> 进入"缺失"分支。
            var (module, _) = BuildModule(
                windowTypeOverride: "JinguCheat.Overlay.Tests.NoSuchEnum",
                proxyOverride: null);

            var resp = module.Handle(new CheatRequest(
                "gm-console", "open-gm-window",
                new Dictionary<string, object>(), correlationId: 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorWindowNotFound, resp.ErrorCode);
        }

        // ============================================================
        // op: 未知 op
        // ============================================================

        [Fact]
        public void Handle_UnknownOp_ReturnsOpNotFound()
        {
            FakeUIManager.Instance = new FakeUIManager();
            var bridge = new GameBridgeImpl(action => action(), null);
            var (module, _) = BuildModuleWithBridge(
                bridge,
                windowTypeOverride: typeof(FakeWindowType).FullName,
                proxyOverride: MakeFakeProxy(bridge));

            var resp = module.Handle(new CheatRequest(
                "gm-console", "no-such-op",
                new Dictionary<string, object>(), correlationId: 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorOpNotFound, resp.ErrorCode);

            // 未知 op 不应该触发 UIManager.OpenUI
            Assert.Empty(FakeUIManager.Instance.OpenCalls);
        }

        [Fact]
        public void Handle_NullRequest_ReturnsBadRequest()
        {
            var (module, _) = BuildModule();
            var resp = module.Handle(null);

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // helpers
        // ============================================================

        /// <summary>
        /// 与 <see cref="BuildModule"/> 同款,但允许调用方提供已构造的 bridge 实例 ——
        /// happy path 测试需要把同一个 bridge 既塞进 ctx 又用来构造 fake proxy,
        /// 这样 EnumValue 缓存命中后内外路径走的是同一份反射缓存。
        /// </summary>
        private (GmConsoleModule module, CheatContext ctx) BuildModuleWithBridge(
            GameBridgeImpl bridge,
            string windowTypeOverride,
            UIManagerProxy proxyOverride)
        {
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            config.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("GmConsoleModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            var module = new GmConsoleModule
            {
                WindowTypeEnumNameOverride = windowTypeOverride,
                UIManagerProxyOverride = proxyOverride,
            };
            module.OnRegister(ctx);
            return (module, ctx);
        }
    }
}
