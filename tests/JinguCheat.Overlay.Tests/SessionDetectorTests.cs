using System;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

// 测试代码里 GameBridge.GameBridge 的全限定写法在 C# 里会和命名空间名 GameBridge 产生歧义，
// 这里用 alias 把类型重命名一下，避免编译期的 CS0426（"命名空间中不存在类型名"）。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // Fake 游戏单例 fixture —— SessionDetector 通过 ReflectionCache 解析
    // 类型名 + MonoSingletonProbe 取 Instance + ReadField 拿 m_actionRole / m_curScene。
    // 这里把测试目标的"游戏侧"全部用纯 C# 类型造出来，让 GameBridge 的反射链路
    // 不依赖 Assembly-CSharp.dll 即可走通。
    //
    // 字段约定与游戏一致：
    //   - 单例通过 public static T Instance 字段暴露（走 MonoSingletonProbe 的 FieldInfo 兜底）
    //   - 字段名 m_actionRole / m_curScene 与游戏相同
    //   - SceneEnum 用 FakeSessionSceneEnum 替代，避免与潜在的 SceneEnum 冲突
    // ============================================================

    /// <summary>模拟 <c>Fight.GamePlay</c> 单例：static Instance + m_actionRole 字段。</summary>
    public sealed class FakeFightGamePlay
    {
        public static FakeFightGamePlay Instance;

        // m_actionRole：行动 Role 引用。Combat 状态判定的关键信号。
        // 用 object 而非具体 Role 类型，避免在 fake 层强行造一份 Role —— 任何非 null 都算"战斗中"。
        public object m_actionRole;
    }

    /// <summary>模拟 <c>SceneMgr</c> 单例：static Instance + m_curScene(SceneEnum) 字段。</summary>
    public sealed class FakeSessionSceneMgr
    {
        public static FakeSessionSceneMgr Instance;
        public FakeSessionSceneEnum m_curScene = FakeSessionSceneEnum.None;
    }

    /// <summary>模拟 <c>SceneEnum</c>：仅需要 Login 一个值能被 GameBridge.EnumValue 解析。</summary>
    public enum FakeSessionSceneEnum
    {
        None,
        Login,
        Field,
        Combat,
    }

    /// <summary>
    /// SessionDetector 专用的 SaveManager fake：与
    /// <see cref="FakeSaveManager"/>（SaveManagerWrapperTests 用）相互独立，
    /// 避免 xUnit 默认按集合并行执行时静态字段串扰。
    /// </summary>
    public sealed class FakeSessionSaveManager
    {
        public static FakeSessionSaveManager Instance;
        public object m_saveData;
        public object m_globalData;
    }

    /// <summary>SaveData 占位 —— SessionDetector 只判断 SaveDataObj 是否为 null，对内部字段无依赖。</summary>
    public sealed class FakeSessionSaveData { }

    /// <summary>
    /// 测试用 UIManagerProxy：通过两个 bool 字段任意组合"小游戏窗口已打开 / LoginWindow 已打开"
    /// 信号，覆盖 SessionDetector 的全部 UI 分支判定。
    /// </summary>
    /// <remarks>
    /// 任务 6.1 的 <see cref="UIManagerProxy"/> 是 stub，AnyMinigameWindowOpened / IsLoginWindowOpened
    /// 都返回 false。子类化 + 重写覆盖测试场景，与任务 6.2 即将填入的真实反射逻辑对齐。
    /// </remarks>
    internal sealed class TestableUIManagerProxy : UIManagerProxy
    {
        public bool MinigameOpened;
        public bool LoginOpened;

        public override bool AnyMinigameWindowOpened() => MinigameOpened;
        public override bool IsLoginWindowOpened() => LoginOpened;
    }

    /// <summary>
    /// 任务 6.1 的 SessionDetector 单元测试。覆盖：
    /// <list type="bullet">
    /// <item><description>Combat &gt; Minigame &gt; Field &gt; Menu &gt; Boot 优先级；</description></item>
    /// <item><description>Combat 必须 <c>m_actionRole != null</c>，单例存在但未行动时不算 Combat；</description></item>
    /// <item><description>Menu 双路径：LoginWindow 打开 OR <c>SceneMgr.m_curScene == SceneEnum.Login</c>；</description></item>
    /// <item><description>SaveManagerWrapper / UIManagerProxy 任一为 null 时静默跳过对应分支；</description></item>
    /// <item><description>纯 Boot 兜底：所有信号缺失时返回 Boot 而非 Menu。</description></item>
    /// </list>
    /// </summary>
    [Collection(SessionDetectorStaticStateCollection.Name)]
    public class SessionDetectorTests : IDisposable
    {
        // ============================================================
        // 工厂：每个测试都拿一个全新的 GameBridge + SaveManagerWrapper +
        // TestableUIManagerProxy，确保 ReflectionCache / 单例字段相互隔离。
        // ============================================================

        private static GameBridgeImpl MakeBridge()
            => new GameBridgeImpl(action => action(), null);

        private static SaveManagerWrapper MakeSave(GameBridgeImpl bridge)
            => new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSessionSaveManager).FullName,
                // 下面三个 enum 类型名 SessionDetector 用不到，但 SaveManagerWrapper 构造仍需要；
                // 复用 SaveManagerWrapperTests 已有的 fake enum，避免再造一份。
                recoverTypeName: typeof(FakeRecoverType).FullName,
                effectIdTypeName: typeof(FakeEffectId).FullName,
                saveEnumTypeName: typeof(FakeSaveEnum).FullName);

        private static SessionDetector MakeDetector(
            GameBridgeImpl bridge,
            SaveManagerWrapper save,
            UIManagerProxy ui)
        {
            return new SessionDetector(
                bridge,
                save,
                ui,
                fightTypeName: typeof(FakeFightGamePlay).FullName,
                fightActionRoleField: "m_actionRole",
                sceneMgrTypeName: typeof(FakeSessionSceneMgr).FullName,
                sceneMgrCurSceneField: "m_curScene",
                sceneEnumTypeName: typeof(FakeSessionSceneEnum).FullName,
                sceneEnumLoginMember: "Login");
        }

        // 每个测试结束前清掉静态单例字段，避免污染其他用例
        public void Dispose()
        {
            FakeFightGamePlay.Instance = null;
            FakeSessionSceneMgr.Instance = null;
            FakeSessionSaveManager.Instance = null;
        }

        // ============================================================
        // Boot：所有信号缺失
        // ============================================================

        [Fact]
        public void Detect_Boot_WhenAllSignalsAbsent()
        {
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy();

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Boot, detector.Detect());
        }

        [Fact]
        public void Detect_Boot_WhenSaveAndUiAreNull()
        {
            // 任务 6.1 ~ 6.2 之间过渡期：UI proxy / SaveWrapper 还没装配；
            // 此时 SessionDetector 应该静默走完所有分支并返回 Boot，不抛 NRE。
            var bridge = MakeBridge();
            var detector = new SessionDetector(bridge);

            Assert.Equal(SessionState.Boot, detector.Detect());
        }

        // ============================================================
        // Menu：LoginWindow / SceneEnum.Login
        // ============================================================

        [Fact]
        public void Detect_Menu_WhenLoginWindowOpened()
        {
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy { LoginOpened = true };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Menu, detector.Detect());
        }

        [Fact]
        public void Detect_Menu_WhenSceneIsLogin()
        {
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy(); // 默认 LoginOpened = false，走 SceneMgr 兜底
            FakeSessionSceneMgr.Instance = new FakeSessionSceneMgr
            {
                m_curScene = FakeSessionSceneEnum.Login
            };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Menu, detector.Detect());
        }

        [Fact]
        public void Detect_Boot_WhenSceneIsNotLogin_AndNoOtherSignals()
        {
            // SceneMgr.Instance 存在但 m_curScene != Login —— 说明已离开主菜单但未读档，
            // 当前模型把这种情形视作 Boot（玩家没有可操作的 cheat 上下文）。
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy();
            FakeSessionSceneMgr.Instance = new FakeSessionSceneMgr
            {
                m_curScene = FakeSessionSceneEnum.Field
            };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Boot, detector.Detect());
        }

        // ============================================================
        // Field：SaveData != null
        // ============================================================

        [Fact]
        public void Detect_Field_WhenSaveDataAvailable()
        {
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy();
            FakeSessionSaveManager.Instance = new FakeSessionSaveManager
            {
                m_saveData = new FakeSessionSaveData()
            };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Field, detector.Detect());
        }

        [Fact]
        public void Detect_Boot_WhenSaveManagerExistsButSaveDataNull()
        {
            // m_saveData 仍为 null：游戏读档未完成，不能算 Field
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy();
            FakeSessionSaveManager.Instance = new FakeSessionSaveManager(); // m_saveData == null

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Boot, detector.Detect());
        }

        // ============================================================
        // Minigame：UIManagerProxy.AnyMinigameWindowOpened()
        // ============================================================

        [Fact]
        public void Detect_Minigame_OverridesField()
        {
            // 已读档 + 小游戏窗口打开：应判定为 Minigame，不再回落 Field
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy { MinigameOpened = true };
            FakeSessionSaveManager.Instance = new FakeSessionSaveManager
            {
                m_saveData = new FakeSessionSaveData()
            };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Minigame, detector.Detect());
        }

        [Fact]
        public void Detect_Minigame_WhenOnlyMinigameSignal()
        {
            // 即使 SaveData 没就绪，单纯小游戏窗口打开也判 Minigame
            //（实战中游戏一般不会在 SaveData null 时打开小游戏窗口，但语义上仍然遵循优先级）
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy { MinigameOpened = true };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Minigame, detector.Detect());
        }

        // ============================================================
        // Combat：Fight.GamePlay.Instance != null && m_actionRole != null
        // ============================================================

        [Fact]
        public void Detect_Combat_WhenFightInstanceAndActionRoleSet()
        {
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy();
            FakeFightGamePlay.Instance = new FakeFightGamePlay
            {
                m_actionRole = new object() // 任意非 null 引用即可
            };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Combat, detector.Detect());
        }

        [Fact]
        public void Detect_NotCombat_WhenActionRoleStillNull()
        {
            // 战斗即将开始但首回合 actionRole 还没装载：保持 Boot/Field（这里为 Boot）
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy();
            FakeFightGamePlay.Instance = new FakeFightGamePlay
            {
                m_actionRole = null
            };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Boot, detector.Detect());
        }

        [Fact]
        public void Detect_Combat_OverridesMinigame_AndField()
        {
            // 优先级最高：Combat 信号必须压过 Minigame、Field、Menu。
            // design.md §1 注解：某些剧情同时触发战斗结算 + 小游戏窗口，应识别为 Combat。
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy
            {
                MinigameOpened = true,
                LoginOpened = true,
            };
            FakeSessionSaveManager.Instance = new FakeSessionSaveManager
            {
                m_saveData = new FakeSessionSaveData()
            };
            FakeFightGamePlay.Instance = new FakeFightGamePlay
            {
                m_actionRole = new object()
            };
            FakeSessionSceneMgr.Instance = new FakeSessionSceneMgr
            {
                m_curScene = FakeSessionSceneEnum.Login
            };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Combat, detector.Detect());
        }

        // ============================================================
        // 优先级：Minigame 优先于 Field
        // ============================================================

        [Fact]
        public void Detect_PriorityOrder_MinigameOverFieldOverMenu()
        {
            // 只验证 Minigame > Field > Menu 三档：Combat 已在上面单独测过
            var bridge = MakeBridge();
            var save = MakeSave(bridge);
            var ui = new TestableUIManagerProxy { MinigameOpened = true };
            FakeSessionSaveManager.Instance = new FakeSessionSaveManager
            {
                m_saveData = new FakeSessionSaveData()
            };
            FakeSessionSceneMgr.Instance = new FakeSessionSceneMgr
            {
                m_curScene = FakeSessionSceneEnum.Login
            };

            var detector = MakeDetector(bridge, save, ui);

            Assert.Equal(SessionState.Minigame, detector.Detect());

            // 关掉小游戏：变 Field
            ui.MinigameOpened = false;
            Assert.Equal(SessionState.Field, detector.Detect());

            // 把 SaveData 撤掉：变 Menu（SceneEnum.Login 仍生效）
            FakeSessionSaveManager.Instance.m_saveData = null;
            Assert.Equal(SessionState.Menu, detector.Detect());

            // 再把 SceneMgr 撤掉：彻底 Boot
            FakeSessionSceneMgr.Instance = null;
            Assert.Equal(SessionState.Boot, detector.Detect());
        }

        // ============================================================
        // 构造期参数校验
        // ============================================================

        [Fact]
        public void Constructor_NullBridge_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => new SessionDetector(null));
        }
    }
}
