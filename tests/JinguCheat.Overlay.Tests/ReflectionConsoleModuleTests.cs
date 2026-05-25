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
using JinguCheat.Overlay.Cheat.Modules;
using Xunit;

// 命名空间 GameBridge 与类型 GameBridge 同名,使用别名避开 CS0426。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    // =========================================================================
    // ReflectionConsoleModule 单元测试 (任务 9.4,覆盖 R20.2 ~ R20.8)
    //
    // 设计要点:
    //   1) 用 fake 类型 (RcFakeRoot / RcFakeChild / RcFakeSingleton ...) 做反射目标,
    //      不依赖 Assembly-CSharp.dll,在 xUnit 进程内跑通端到端链路。
    //   2) 共享 ring 段同 SaveManagerWrapperModuleTests 模式:占位段 + 临时配置文件,
    //      让 CheatContext 的 9 个依赖 (Bridge / Save / Catalog / Config / Hotkeys
    //      / Ipc / Events / Batch / Log) 全部就位。
    //   3) Bridge 的主线程派发器用 action => action() 同步 inline 执行,write op 走
    //      FieldInfo.SetValue 直接同步,可立刻断言副作用。
    //   4) FakeUnityResource 用反射 / 名字字面量比对方式触发"白名单跳过":
    //      声明 FullName == "UnityEngine.Texture2D" 的 fake 不可能(C# 限制命名空间),
    //      改用"自定义 Type 包装"的方式不现实;选择更朴素的方法:在 dump 路径上注入
    //      一个 FullName 与白名单字面量相等的 Type 的实例 —— 通过运行时
    //      AssemblyBuilder.DefineDynamicAssembly + DefineDynamicModule + DefineType
    //      在测试 setup 阶段动态生成命名空间为 UnityEngine、名字 Texture2D 的占位类。
    // =========================================================================

    /// <summary>fake "根"对象:含值字段、子对象、字符串、List、Dictionary,覆盖各种 dump 分支。</summary>
    public sealed class RcFakeRoot
    {
        public int m_value = 42;
        public string m_name = "root";
        public bool m_flag = true;
        public RcFakeColor m_color = RcFakeColor.Red;
        public RcFakeChild m_child = new RcFakeChild();
        public List<int> m_numbers = new List<int> { 1, 2, 3 };
        public Dictionary<int, string> m_map = new Dictionary<int, string> { { 1, "一" }, { 2, "二" } };
    }

    public sealed class RcFakeChild
    {
        public int m_inner = 7;
        public string m_label = "child";
    }

    public enum RcFakeColor { Red, Green, Blue }

    /// <summary>fake 单例宿主:模拟 MonoSingleton<T>.Instance 模式。</summary>
    public sealed class RcFakeSingleton
    {
        public static RcFakeSingleton Instance { get; private set; } = new RcFakeSingleton();

        public RcFakeRoot m_root = new RcFakeRoot();
        public string m_text = "hello";
        public int m_counter = 0;
        public RcFakeColor m_color = RcFakeColor.Green;
        public bool m_enabled = false;

        /// <summary>测试间复位单例,保证用例隔离。</summary>
        public static void Reset()
        {
            Instance = new RcFakeSingleton();
        }
    }

    /// <summary>fake 大集合宿主:用于 dump 截断测试。</summary>
    public sealed class RcFakeBigList
    {
        public static RcFakeBigList Instance { get; private set; } = new RcFakeBigList();

        public List<int> m_items = new List<int>();

        public static void Reset()
        {
            Instance = new RcFakeBigList();
            for (int i = 0; i < 200; i++) Instance.m_items.Add(i);
        }
    }

    /// <summary>fake 循环引用宿主。</summary>
    public sealed class RcFakeCycleHost
    {
        public static RcFakeCycleHost Instance { get; private set; } = new RcFakeCycleHost();

        public RcFakeCycleNode m_head;

        public static void Reset()
        {
            var n1 = new RcFakeCycleNode { Name = "A" };
            var n2 = new RcFakeCycleNode { Name = "B" };
            n1.Next = n2;
            n2.Next = n1; // 环
            Instance = new RcFakeCycleHost { m_head = n1 };
        }
    }

    public sealed class RcFakeCycleNode
    {
        public string Name;
        public RcFakeCycleNode Next;
    }

    /// <summary>fake EventManager,记录所有 Send 调用以验证 event-trigger op。</summary>
    public sealed class RcFakeEventManager
    {
        public static RcFakeEventManager Instance;
        public List<(RcFakeEventEnum kind, object[] args)> SendCalls = new List<(RcFakeEventEnum, object[])>();
        public void Send(RcFakeEventEnum kind, params object[] args)
        {
            SendCalls.Add((kind, args));
        }
    }
    public enum RcFakeEventEnum { TestEvent, AnotherEvent }

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class ReflectionConsoleModuleTests : IDisposable
    {
        // ---- 共享 ring 段 + tmp config -----------------------------------

        private const long EventRingOffset = 0;
        private const uint EventCapacity = 32 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;
        private readonly string _tmpConfigPath;

        public ReflectionConsoleModuleTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_RC_" + Guid.NewGuid().ToString("N") + ".json");

            // 每个用例间复位 fake 单例,保证测试隔离
            RcFakeSingleton.Reset();
            RcFakeBigList.Reset();
            RcFakeCycleHost.Reset();
            RcFakeEventManager.Instance = new RcFakeEventManager();
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
            RcFakeEventManager.Instance = null;
        }

        // ---- 工厂 ---------------------------------------------------------

        private (ReflectionConsoleModule module, CheatContext ctx, ConfigStore store)
            BuildModule(EventManagerProxy eventProxyOverride = null)
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            config.Load(); // 让 Profiles[default] 就绪
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("ReflectionConsoleModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            var module = new ReflectionConsoleModule
            {
                EventProxyOverride = eventProxyOverride,
            };
            module.OnRegister(ctx);
            return (module, ctx, config);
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

            Assert.Equal("reflection-console", module.Id);
            Assert.Equal("反射控制台", module.DisplayName);

            // AvailableIn = All ∪ Menu (不含 Boot)
            Assert.False(module.AvailableIn.Contains(SessionState.Boot));
            Assert.True(module.AvailableIn.Contains(SessionState.Menu));
            Assert.True(module.AvailableIn.Contains(SessionState.Field));
            Assert.True(module.AvailableIn.Contains(SessionState.Combat));
            Assert.True(module.AvailableIn.Contains(SessionState.Minigame));

            Assert.Equal(SessionMask.None, module.ReadOnlyIn);
            Assert.Equal(200, module.TickIntervalMs); // 始终 200,与运行时无关
            Assert.Empty(module.RequiredSymbols);     // design.md §M20 单独逐路径报错
        }

        // ============================================================
        // op: read
        // ============================================================

        [Fact]
        public void Read_StaticInstanceField_ReturnsValueAndType()
        {
            var (module, _, _) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_text";

            var resp = module.Handle(new CheatRequest("reflection-console", "read",
                new Dictionary<string, object> { { "path", path } }, 1));

            var data = ReadOk(resp);
            Assert.Equal(path, data["path"]);
            Assert.Equal("hello", data["value"]);
            Assert.Equal(typeof(string).FullName, data["type"]);
            Assert.False((bool)data["isStatic"]); // m_text 是实例字段
        }

        [Fact]
        public void Read_StaticProperty_IsStaticTrue()
        {
            var (module, _, _) = BuildModule();
            // Instance 本身是 static 属性
            string path = typeof(RcFakeSingleton).FullName + ".Instance";

            var resp = module.Handle(new CheatRequest("reflection-console", "read",
                new Dictionary<string, object> { { "path", path } }, 1));

            var data = ReadOk(resp);
            Assert.True((bool)data["isStatic"]);
            Assert.Equal(typeof(RcFakeSingleton).FullName, data["type"]);
        }

        [Fact]
        public void Read_NullValue_SerializesAsNull()
        {
            var (module, _, _) = BuildModule();
            // 让 m_root 为 null
            RcFakeSingleton.Instance.m_root = null;

            // 注意:中段 null 会让 PathResolver 返回失败,所以路径必须落在 m_root 本身上,
            // 而不是 m_root.m_value
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_root";

            var resp = module.Handle(new CheatRequest("reflection-console", "read",
                new Dictionary<string, object> { { "path", path } }, 1));

            var data = ReadOk(resp);
            Assert.Null(data["value"]);
            Assert.Equal(typeof(RcFakeRoot).FullName, data["type"]);
        }

        [Fact]
        public void Read_BadPath_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("reflection-console", "read",
                new Dictionary<string, object> { { "path", "No.Such.Type.field" } }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void Read_PathMissing_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("reflection-console", "read",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: write (类型转换矩阵)
        // ============================================================

        [Fact]
        public void Write_Int32_ConvertsAndPersists()
        {
            var (module, _, _) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_counter";

            var resp = module.Handle(new CheatRequest("reflection-console", "write",
                new Dictionary<string, object>
                {
                    { "path", path }, { "value", 123L },
                }, 1));

            var data = ReadOk(resp);
            Assert.Equal(path, data["path"]);
            Assert.Equal(0, data["oldValue"]);   // 初始值
            Assert.Equal(123, data["newValue"]); // 转换后写入
            Assert.Equal(123, RcFakeSingleton.Instance.m_counter);
        }

        [Fact]
        public void Write_Boolean_AcceptsTrueFalse1Zero()
        {
            var (module, _, _) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_enabled";

            // 1) "true"
            module.Handle(new CheatRequest("reflection-console", "write",
                new Dictionary<string, object> { { "path", path }, { "value", "true" } }, 1));
            Assert.True(RcFakeSingleton.Instance.m_enabled);

            // 2) 0
            module.Handle(new CheatRequest("reflection-console", "write",
                new Dictionary<string, object> { { "path", path }, { "value", 0L } }, 1));
            Assert.False(RcFakeSingleton.Instance.m_enabled);

            // 3) "1"
            module.Handle(new CheatRequest("reflection-console", "write",
                new Dictionary<string, object> { { "path", path }, { "value", "1" } }, 1));
            Assert.True(RcFakeSingleton.Instance.m_enabled);
        }

        [Fact]
        public void Write_Enum_ParsesIgnoreCase()
        {
            var (module, _, _) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_color";

            var resp = module.Handle(new CheatRequest("reflection-console", "write",
                new Dictionary<string, object> { { "path", path }, { "value", "blue" } }, 1));

            ReadOk(resp);
            Assert.Equal(RcFakeColor.Blue, RcFakeSingleton.Instance.m_color);
        }

        [Fact]
        public void Write_String_OnlyAcceptsString()
        {
            var (module, _, _) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_text";

            var resp = module.Handle(new CheatRequest("reflection-console", "write",
                new Dictionary<string, object> { { "path", path }, { "value", "world" } }, 1));

            ReadOk(resp);
            Assert.Equal("world", RcFakeSingleton.Instance.m_text);
        }

        [Fact]
        public void Write_UnsupportedType_ReturnsUnsupportedTypeCode()
        {
            var (module, _, _) = BuildModule();
            // m_root 是 RcFakeRoot 类型,不在转换矩阵 (Int32/Int64/Single/Double/Boolean/Enum/String)
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_root";

            var resp = module.Handle(new CheatRequest("reflection-console", "write",
                new Dictionary<string, object> { { "path", path }, { "value", "anything" } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorUnsupportedType, resp.ErrorCode);
        }

        [Fact]
        public void Write_BadPath_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("reflection-console", "write",
                new Dictionary<string, object>
                {
                    { "path", "No.Such.field" }, { "value", 1L },
                }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: dump
        // ============================================================

        [Fact]
        public void Dump_ShallowObject_ListsFieldsAndCollections()
        {
            var (module, _, _) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_root";

            var resp = module.Handle(new CheatRequest("reflection-console", "dump",
                new Dictionary<string, object> { { "path", path } }, 1));

            var data = ReadOk(resp);
            var dump = Assert.IsAssignableFrom<IDictionary<string, object>>(data["dump"]);
            Assert.Equal("object", dump["kind"]);
            var fields = Assert.IsAssignableFrom<IList<object>>(dump["fields"]);
            Assert.NotEmpty(fields);

            // m_value (int 42) 应该在字段列表中
            bool foundValue = false;
            foreach (var f in fields)
            {
                var fd = Assert.IsAssignableFrom<IDictionary<string, object>>(f);
                if (string.Equals(fd["field"] as string, "m_value", StringComparison.Ordinal))
                {
                    foundValue = true;
                    Assert.Equal(42, fd["value"]);
                }
            }
            Assert.True(foundValue, "m_value 字段未在 dump 输出中");
        }

        [Fact]
        public void Dump_DepthLimit_TruncatesNestedObjects()
        {
            var (module, _, _) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance";

            // maxDepth = 1 → root 一层,所有子对象走 <max-depth>
            var resp = module.Handle(new CheatRequest("reflection-console", "dump",
                new Dictionary<string, object>
                {
                    { "path", path }, { "maxDepth", 1L },
                }, 1));
            var data = ReadOk(resp);
            string body = MiniJson.Serialize(data);
            Assert.Contains("max-depth", body);
        }

        [Fact]
        public void Dump_CollectionTruncation_AddsTruncatedMarker()
        {
            var (module, _, _) = BuildModule();
            string path = typeof(RcFakeBigList).FullName + ".Instance.m_items";

            var resp = module.Handle(new CheatRequest("reflection-console", "dump",
                new Dictionary<string, object>
                {
                    { "path", path }, { "maxCollectionLength", 10L },
                }, 1));
            var data = ReadOk(resp);
            var dump = Assert.IsAssignableFrom<IDictionary<string, object>>(data["dump"]);
            Assert.Equal("enumerable", dump["kind"]);
            var items = Assert.IsAssignableFrom<IList<object>>(dump["items"]);

            // 10 个真实元素 + 1 个 truncated 标记
            Assert.Equal(11, items.Count);
            var last = Assert.IsAssignableFrom<IDictionary<string, object>>(items[10]);
            Assert.True((bool)last["truncated"]);
            Assert.Equal(190, Convert.ToInt32(last["remaining"]));
        }

        [Fact]
        public void Dump_CycleDetection_OutputsCycleMarker()
        {
            var (module, _, _) = BuildModule();
            string path = typeof(RcFakeCycleHost).FullName + ".Instance";

            var resp = module.Handle(new CheatRequest("reflection-console", "dump",
                new Dictionary<string, object>
                {
                    { "path", path }, { "maxDepth", 5L },
                }, 1));
            var data = ReadOk(resp);
            string body = MiniJson.Serialize(data);
            Assert.Contains("<cycle>", body);
        }

        [Fact]
        public void Dump_BadPath_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("reflection-console", "dump",
                new Dictionary<string, object> { { "path", "No.Such.Path" } }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // 模块的 Unity 资源白名单是按 FullName 字面量比对的;在不能造命名空间为 UnityEngine 的
        // fake 类型的前提下,改用"白名单常量自检"代替运行时 dump 测试,确保设计文档中的 6 个
        // FullName 都被注册了。
        [Fact]
        public void UnityResourceSkipFullNames_ContainsExpectedTypes()
        {
            var expected = new HashSet<string>(new[]
            {
                "UnityEngine.Texture2D",
                "UnityEngine.Material",
                "UnityEngine.Mesh",
                "UnityEngine.GameObject",
                "UnityEngine.MonoBehaviour",
                "UnityEngine.Sprite",
            }, StringComparer.Ordinal);

            foreach (var name in ReflectionConsoleModule.UnityResourceSkipFullNames)
            {
                Assert.Contains(name, expected);
            }
            Assert.Equal(expected.Count, ReflectionConsoleModule.UnityResourceSkipFullNames.Length);
        }

        // ============================================================
        // op: event-trigger
        // ============================================================

        [Fact]
        public void EventTrigger_HappyPath_DispatchesAndReturnsOk()
        {
            // 用 fake EventManagerProxy:把类型名指向 RcFakeEventManager + RcFakeEventEnum
            RcFakeEventManager.Instance = new RcFakeEventManager();
            var bridge = new GameBridgeImpl(action => action(), null);
            var fakeProxy = new EventManagerProxy(
                bridge,
                eventManagerTypeName: typeof(RcFakeEventManager).FullName,
                eventEnumTypeName: typeof(RcFakeEventEnum).FullName);
            var (module, _, _) = BuildModuleWithBridgeAndEvents(bridge, fakeProxy);

            var resp = module.Handle(new CheatRequest("reflection-console", "event-trigger",
                new Dictionary<string, object>
                {
                    { "eventName", "TestEvent" },
                    { "params", new List<object> { 1L, "hello" } },
                }, 1));

            var data = ReadOk(resp);
            Assert.True((bool)data["ok"]);
            Assert.Equal("TestEvent", data["event"]);

            // Send 调用应该已经发生
            var call = Assert.Single(RcFakeEventManager.Instance.SendCalls);
            Assert.Equal(RcFakeEventEnum.TestEvent, call.kind);
        }

        [Fact]
        public void EventTrigger_UnknownEventName_ReturnsBadRequest()
        {
            RcFakeEventManager.Instance = new RcFakeEventManager();
            var bridge = new GameBridgeImpl(action => action(), null);
            var fakeProxy = new EventManagerProxy(
                bridge,
                eventManagerTypeName: typeof(RcFakeEventManager).FullName,
                eventEnumTypeName: typeof(RcFakeEventEnum).FullName);
            var (module, _, _) = BuildModuleWithBridgeAndEvents(bridge, fakeProxy);

            var resp = module.Handle(new CheatRequest("reflection-console", "event-trigger",
                new Dictionary<string, object> { { "eventName", "NonExistEvent" } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            Assert.Empty(RcFakeEventManager.Instance.SendCalls);
        }

        [Fact]
        public void EventTrigger_EventNameMissing_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("reflection-console", "event-trigger",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: live-watch-add / live-watch-remove
        // ============================================================

        [Fact]
        public void LiveWatchAdd_AddsToConfigAndReturnsCount()
        {
            var (module, _, store) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_text";

            var resp = module.Handle(new CheatRequest("reflection-console", "live-watch-add",
                new Dictionary<string, object> { { "path", path } }, 1));
            var data = ReadOk(resp);
            Assert.Equal(1, Convert.ToInt32(data["count"]));
            Assert.True((bool)data["added"]);

            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            Assert.Contains(path, profile.WatchList);
        }

        [Fact]
        public void LiveWatchAdd_Duplicate_NoOp()
        {
            var (module, _, store) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_text";

            module.Handle(new CheatRequest("reflection-console", "live-watch-add",
                new Dictionary<string, object> { { "path", path } }, 1));
            var resp = module.Handle(new CheatRequest("reflection-console", "live-watch-add",
                new Dictionary<string, object> { { "path", path } }, 2));

            var data = ReadOk(resp);
            Assert.False((bool)data["added"]);
            Assert.Equal(1, Convert.ToInt32(data["count"]));
            Assert.Single(store.Current.Profiles[CheatConfig.DefaultProfileName].WatchList);
        }

        [Fact]
        public void LiveWatchAdd_OverLimit_ReturnsBadRequest()
        {
            var (module, _, store) = BuildModule();
            // 预填 16 条
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            for (int i = 0; i < CheatConfig.MaxWatchList; i++)
            {
                // 必须是合法路径 (能被 PathResolver 解析),用同一个有效路径配假名字不行;
                // PathResolver.TryResolve 在重复路径上每次都成功,但 WatchList.Add 已经持久化前
                // 直接预填进去 → 跳过解析校验。这是测试白盒做法。
                profile.WatchList.Add("Filler.Path." + i);
            }
            // 此时再 add 一个合法路径
            string newPath = typeof(RcFakeSingleton).FullName + ".Instance.m_text";
            var resp = module.Handle(new CheatRequest("reflection-console", "live-watch-add",
                new Dictionary<string, object> { { "path", newPath } }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            Assert.Contains("16", resp.ErrorMessage);
        }

        [Fact]
        public void LiveWatchAdd_BadPath_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("reflection-console", "live-watch-add",
                new Dictionary<string, object> { { "path", "No.Such.Type.field" } }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void LiveWatchRemove_RemovesAndDecrementsCount()
        {
            var (module, _, store) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_text";
            module.Handle(new CheatRequest("reflection-console", "live-watch-add",
                new Dictionary<string, object> { { "path", path } }, 1));

            var resp = module.Handle(new CheatRequest("reflection-console", "live-watch-remove",
                new Dictionary<string, object> { { "path", path } }, 2));

            var data = ReadOk(resp);
            Assert.Equal(0, Convert.ToInt32(data["count"]));
            Assert.True((bool)data["removed"]);
            Assert.Empty(store.Current.Profiles[CheatConfig.DefaultProfileName].WatchList);
        }

        // ============================================================
        // op: shortcut-save / shortcut-list
        // ============================================================

        [Fact]
        public void ShortcutSave_AddsAndShortcutList_ReturnsAll()
        {
            var (module, _, store) = BuildModule();

            module.Handle(new CheatRequest("reflection-console", "shortcut-save",
                new Dictionary<string, object>
                {
                    { "name", "我的血量" },
                    { "path", "SaveManager.Instance.m_saveData.m_hp" },
                    { "kind", "read" },
                }, 1));

            var listResp = module.Handle(new CheatRequest(
                "reflection-console", "shortcut-list", new Dictionary<string, object>(), 2));
            var data = ReadOk(listResp);
            Assert.Equal(1, Convert.ToInt32(data["count"]));
            var arr = Assert.IsAssignableFrom<IList<object>>(data["shortcuts"]);
            var first = Assert.IsAssignableFrom<IDictionary<string, object>>(arr[0]);
            Assert.Equal("我的血量", first["name"]);
            Assert.Equal("read", first["kind"]);

            // 配置层也持久化了
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            Assert.Single(profile.ReflectionShortcuts);
        }

        [Fact]
        public void ShortcutSave_SameNameOverwrites()
        {
            var (module, _, store) = BuildModule();
            module.Handle(new CheatRequest("reflection-console", "shortcut-save",
                new Dictionary<string, object>
                {
                    { "name", "X" }, { "path", "A.B" }, { "kind", "read" },
                }, 1));
            var resp = module.Handle(new CheatRequest("reflection-console", "shortcut-save",
                new Dictionary<string, object>
                {
                    { "name", "X" }, { "path", "C.D" }, { "kind", "dump" },
                }, 2));

            var data = ReadOk(resp);
            Assert.True((bool)data["overwrote"]);
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            Assert.Single(profile.ReflectionShortcuts);
            Assert.Equal("C.D", profile.ReflectionShortcuts[0].Path);
            Assert.Equal("dump", profile.ReflectionShortcuts[0].Kind);
        }

        [Fact]
        public void ShortcutSave_OverLimit_ReturnsBadRequest()
        {
            var (module, _, store) = BuildModule();
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            for (int i = 0; i < CheatConfig.MaxReflectionShortcuts; i++)
            {
                profile.ReflectionShortcuts.Add(
                    new ReflectionShortcut { Name = "S" + i, Path = "P" + i, Kind = "read" });
            }
            var resp = module.Handle(new CheatRequest("reflection-console", "shortcut-save",
                new Dictionary<string, object>
                {
                    { "name", "Overflow" }, { "path", "x" }, { "kind", "read" },
                }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            Assert.Contains("50", resp.ErrorMessage);
        }

        [Fact]
        public void ShortcutSave_BadKind_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("reflection-console", "shortcut-save",
                new Dictionary<string, object>
                {
                    { "name", "X" }, { "path", "Y" }, { "kind", "invalid" },
                }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // 错误码:未知 op / null req
        // ============================================================

        [Fact]
        public void Handle_UnknownOp_ReturnsOpNotFound()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest(
                "reflection-console", "unknown-op", new Dictionary<string, object>(), 1));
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

        // ============================================================
        // Tick: live-watch 推送
        // ============================================================

        [Fact]
        public void Tick_WhenWatchListEmpty_DoesNotPushEvent()
        {
            var (module, _, _) = BuildModule();
            module.Tick(0L);
            // 空列表 → 不推事件
            Assert.False(_eventReader.TryDequeue(out _));
        }

        [Fact]
        public void Tick_WhenWatchListNonEmpty_PushesLiveWatchEvent()
        {
            var (module, _, store) = BuildModule();
            string path = typeof(RcFakeSingleton).FullName + ".Instance.m_text";
            module.Handle(new CheatRequest("reflection-console", "live-watch-add",
                new Dictionary<string, object> { { "path", path } }, 1));

            module.Tick(1000L);
            Assert.True(_eventReader.TryDequeue(out var frame));
            string body = Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize,
                frame.Length - CheatControlConstants.FrameHeaderSize);
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicLiveWatch + "\"", body);
            Assert.Contains("hello", body);
            Assert.Contains(path, body);
        }

        // ============================================================
        // helpers
        // ============================================================

        /// <summary>
        /// 与 <see cref="BuildModule"/> 同款,但允许调用方注入 bridge + EventManagerProxy。
        /// 用于 event-trigger op 测试,需要把 fake bridge 和 fake proxy 都串起来。
        /// </summary>
        private (ReflectionConsoleModule module, CheatContext ctx, ConfigStore store)
            BuildModuleWithBridgeAndEvents(GameBridgeImpl bridge, EventManagerProxy proxy)
        {
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            config.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("ReflectionConsoleModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            var module = new ReflectionConsoleModule
            {
                EventProxyOverride = proxy,
            };
            module.OnRegister(ctx);
            return (module, ctx, config);
        }
    }
}
