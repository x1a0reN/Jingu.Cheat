using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

// 与 SessionDetectorTests 同款的命名空间消歧 alias：避免 GameBridge.GameBridge 的 CS0426。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // Fake 游戏类型：模拟 UIManager 单例 + WindowType 枚举
    // —— 复刻游戏内 UIManager.Instance.Opened / OpenUI / GetWindow 三个方法
    // —— WindowType 用 fake 枚举替身，包含 Cheat 用到的全部窗口名
    // ============================================================

    /// <summary>
    /// 模拟 <c>WindowType</c> 枚举：覆盖 7 种小游戏 + LoginWindow + GmWindow。
    /// 命名与游戏完全一致，UIManagerProxy 通过
    /// <c>GameBridge.EnumValue("FakeWindowType", "LianDanWindow")</c> 解析。
    /// </summary>
    public enum FakeWindowType
    {
        None,
        // 7 种小游戏窗口（与 UIManagerProxy.MinigameWindowNames 顺序一致）
        LianDanWindow,
        DaZaoWindow,
        EatWindow,
        XiuLianWindow,
        ChessWindow,
        FishWindow,
        HuntWindow,
        // 状态判定窗口
        LoginWindow,
        // GM 控制台
        GmWindow,
    }

    /// <summary>占位 Window 实例：GetWindow 测试时通过引用相等校验。</summary>
    public sealed class FakeWindow
    {
        public string Name;
        public override string ToString() => "FakeWindow(" + Name + ")";
    }

    /// <summary>
    /// 模拟 <c>UIManager</c> 单例：static Instance + 三个反射目标方法。
    /// </summary>
    public sealed class FakeUIManager
    {
        public static FakeUIManager Instance;

        // 当前打开的窗口集合
        public readonly HashSet<FakeWindowType> Opens = new HashSet<FakeWindowType>();
        // 名义上 GetWindow 应返回的实例表
        public readonly Dictionary<FakeWindowType, FakeWindow> Windows = new Dictionary<FakeWindowType, FakeWindow>();

        // 调用记录，用于断言 OpenUI 路由是否正确
        public readonly List<(FakeWindowType type, object[] args)> OpenCalls = new List<(FakeWindowType, object[])>();
        public readonly List<FakeWindowType> GetCalls = new List<FakeWindowType>();

        public bool Opened(FakeWindowType type) => Opens.Contains(type);

        public void OpenUI(FakeWindowType type, params object[] args)
        {
            OpenCalls.Add((type, args ?? Array.Empty<object>()));
            Opens.Add(type);
        }

        public FakeWindow GetWindow(FakeWindowType type)
        {
            GetCalls.Add(type);
            return Windows.TryGetValue(type, out var w) ? w : null;
        }
    }

    /// <summary>
    /// 任务 6.2 UIManagerProxy 单元测试。覆盖：
    /// <list type="bullet">
    /// <item><description><see cref="UIManagerProxy.Opened"/> 命中 / 未命中两类路径；</description></item>
    /// <item><description><see cref="UIManagerProxy.OpenUI"/> 异步派发 + 参数透传；</description></item>
    /// <item><description><see cref="UIManagerProxy.GetWindow"/> 返回反射拿到的窗口实例；</description></item>
    /// <item><description><see cref="UIManagerProxy.AnyMinigameWindowOpened"/> 短路扫描 7 种窗口；</description></item>
    /// <item><description><see cref="UIManagerProxy.IsLoginWindowOpened"/> 等价 <c>Opened("LoginWindow")</c>；</description></item>
    /// <item><description>UIManager 单例缺失 / WindowType 缺失 / Bridge 为空时全静默返回。</description></item>
    /// </list>
    /// </summary>
    public class UIManagerProxyTests : IDisposable
    {
        // ---- 工厂 ----------------------------------------------------------

        private static GameBridgeImpl MakeBridge()
            => new GameBridgeImpl(action => action(), null);

        private static UIManagerProxy MakeProxy(GameBridgeImpl bridge = null)
        {
            bridge ??= MakeBridge();
            return new UIManagerProxy(
                bridge,
                uiManagerTypeName: typeof(FakeUIManager).FullName,
                windowTypeEnumName: typeof(FakeWindowType).FullName);
        }

        // 静态单例需要在每个测试结束后清理，避免污染其他用例
        public void Dispose()
        {
            FakeUIManager.Instance = null;
        }

        // ---- Opened --------------------------------------------------------

        [Fact]
        public void Opened_ReturnsTrue_WhenWindowMarkedOpen()
        {
            FakeUIManager.Instance = new FakeUIManager();
            FakeUIManager.Instance.Opens.Add(FakeWindowType.LianDanWindow);
            var proxy = MakeProxy();

            Assert.True(proxy.Opened("LianDanWindow"));
            Assert.False(proxy.Opened("DaZaoWindow"));
        }

        [Fact]
        public void Opened_IsCaseInsensitive_OnEnumName()
        {
            // GameBridge.EnumValue 用 Enum.Parse(ignoreCase: true)，UIManagerProxy 自身不用关心大小写。
            // 校验小写 / 全大写都能解析到同一个枚举值。
            FakeUIManager.Instance = new FakeUIManager();
            FakeUIManager.Instance.Opens.Add(FakeWindowType.GmWindow);
            var proxy = MakeProxy();

            Assert.True(proxy.Opened("gmwindow"));
            Assert.True(proxy.Opened("GMWINDOW"));
        }

        [Fact]
        public void Opened_ReturnsFalse_WhenSingletonMissing()
        {
            FakeUIManager.Instance = null;
            var proxy = MakeProxy();

            Assert.False(proxy.Opened("LianDanWindow"));
        }

        [Fact]
        public void Opened_ReturnsFalse_WhenWindowNameUnknown()
        {
            FakeUIManager.Instance = new FakeUIManager();
            var proxy = MakeProxy();

            Assert.False(proxy.Opened("NonExistentWindow"));
            Assert.False(proxy.Opened(""));
            Assert.False(proxy.Opened(null));
        }

        // ---- OpenUI --------------------------------------------------------

        [Fact]
        public void OpenUI_DispatchesToUIManager_WithEnumAndArgs()
        {
            FakeUIManager.Instance = new FakeUIManager();
            var proxy = MakeProxy();

            proxy.OpenUI("LianDanWindow", 42);

            var call = Assert.Single(FakeUIManager.Instance.OpenCalls);
            Assert.Equal(FakeWindowType.LianDanWindow, call.type);
            // params object[] 透传：第一个参数为 42
            Assert.Single(call.args);
            Assert.Equal(42, call.args[0]);
            // OpenUI 副作用：窗口被加入 Opens 集合
            Assert.Contains(FakeWindowType.LianDanWindow, FakeUIManager.Instance.Opens);
        }

        [Fact]
        public void OpenUI_AcceptsNoExtraArgs()
        {
            FakeUIManager.Instance = new FakeUIManager();
            var proxy = MakeProxy();

            proxy.OpenUI("GmWindow");

            var call = Assert.Single(FakeUIManager.Instance.OpenCalls);
            Assert.Equal(FakeWindowType.GmWindow, call.type);
            Assert.Empty(call.args);
        }

        [Fact]
        public void OpenUI_SilentlySkips_WhenSingletonMissing()
        {
            FakeUIManager.Instance = null;
            var proxy = MakeProxy();

            // 不应抛任何异常
            var ex = Record.Exception(() => proxy.OpenUI("LianDanWindow", 1, 2, 3));
            Assert.Null(ex);
        }

        [Fact]
        public void OpenUI_SilentlySkips_WhenWindowNameUnknown()
        {
            FakeUIManager.Instance = new FakeUIManager();
            var proxy = MakeProxy();

            proxy.OpenUI("NonExistentWindow", 1);

            // FakeUIManager 上不应有任何调用记录
            Assert.Empty(FakeUIManager.Instance.OpenCalls);
        }

        // ---- GetWindow ------------------------------------------------------

        [Fact]
        public void GetWindow_ReturnsInstance_FromUIManager()
        {
            var fishWindow = new FakeWindow { Name = "Fish" };
            FakeUIManager.Instance = new FakeUIManager();
            FakeUIManager.Instance.Windows[FakeWindowType.FishWindow] = fishWindow;
            var proxy = MakeProxy();

            object result = proxy.GetWindow("FishWindow");

            Assert.Same(fishWindow, result);
            Assert.Single(FakeUIManager.Instance.GetCalls);
            Assert.Equal(FakeWindowType.FishWindow, FakeUIManager.Instance.GetCalls[0]);
        }

        [Fact]
        public void GetWindow_ReturnsNull_WhenSingletonMissing()
        {
            FakeUIManager.Instance = null;
            var proxy = MakeProxy();

            Assert.Null(proxy.GetWindow("FishWindow"));
        }

        [Fact]
        public void GetWindow_ReturnsNull_WhenWindowNameUnknown()
        {
            FakeUIManager.Instance = new FakeUIManager();
            var proxy = MakeProxy();

            Assert.Null(proxy.GetWindow("NonExistentWindow"));
        }

        // ---- AnyMinigameWindowOpened ---------------------------------------

        [Fact]
        public void AnyMinigameWindowOpened_TrueForEachOf7Windows()
        {
            // 7 种小游戏窗口的字面量必须严格匹配 UIManagerProxy.MinigameWindowNames
            // 这里逐个开窗后断言一定能命中
            var windows = UIManagerProxy.MinigameWindowNames;
            Assert.Equal(7, windows.Length);

            foreach (var name in windows)
            {
                FakeUIManager.Instance = new FakeUIManager();
                // FakeWindowType 的字面量与字符串一致，Enum.Parse 即可装箱
                var enumValue = (FakeWindowType)Enum.Parse(typeof(FakeWindowType), name);
                FakeUIManager.Instance.Opens.Add(enumValue);
                var proxy = MakeProxy();

                Assert.True(proxy.AnyMinigameWindowOpened(),
                    "窗口 " + name + " 应被识别为 minigame");
            }
        }

        [Fact]
        public void AnyMinigameWindowOpened_FalseWhenNoneOpen()
        {
            FakeUIManager.Instance = new FakeUIManager();
            // LoginWindow / GmWindow 都不算 minigame
            FakeUIManager.Instance.Opens.Add(FakeWindowType.LoginWindow);
            FakeUIManager.Instance.Opens.Add(FakeWindowType.GmWindow);
            var proxy = MakeProxy();

            Assert.False(proxy.AnyMinigameWindowOpened());
        }

        [Fact]
        public void AnyMinigameWindowOpened_FalseWhenSingletonMissing()
        {
            FakeUIManager.Instance = null;
            var proxy = MakeProxy();

            Assert.False(proxy.AnyMinigameWindowOpened());
        }

        // ---- IsLoginWindowOpened -------------------------------------------

        [Fact]
        public void IsLoginWindowOpened_TracksLoginWindow()
        {
            FakeUIManager.Instance = new FakeUIManager();
            var proxy = MakeProxy();
            Assert.False(proxy.IsLoginWindowOpened());

            FakeUIManager.Instance.Opens.Add(FakeWindowType.LoginWindow);
            Assert.True(proxy.IsLoginWindowOpened());
        }

        [Fact]
        public void IsLoginWindowOpened_FalseWhenSingletonMissing()
        {
            FakeUIManager.Instance = null;
            var proxy = MakeProxy();

            Assert.False(proxy.IsLoginWindowOpened());
        }

        // ---- 默认无参构造（测试 stub 行为） ----------------------------------

        [Fact]
        public void Default_StubConstructor_AllReturnsFalseOrNull()
        {
            // 任务 6.1 引入的无参构造保留：所有反射 API 静默返回 false / null。
            // 这是 SessionDetectorTests.TestableUIManagerProxy 子类化测试场景的依赖前提。
            var stub = new UIManagerProxy();

            Assert.False(stub.Opened("LianDanWindow"));
            Assert.False(stub.AnyMinigameWindowOpened());
            Assert.False(stub.IsLoginWindowOpened());
            Assert.Null(stub.GetWindow("LianDanWindow"));

            // OpenUI 不抛异常
            var ex = Record.Exception(() => stub.OpenUI("LianDanWindow", 1));
            Assert.Null(ex);
        }

        // ---- 构造期参数校验 -------------------------------------------------

        [Fact]
        public void Constructor_NullBridge_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => new UIManagerProxy(bridge: null));
        }
    }
}
