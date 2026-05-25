using System;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

// 与 SessionDetectorTests.cs 同款 alias：避免 GameBridge 命名空间名 / 类型名歧义。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// SessionDetector 唯一性属性测试。对应任务 6.8 / Property 1。
    ///
    /// 设计契约（design.md §1 / requirements 1.1–1.5）：
    /// 对任意游戏快照 (saveReady, fightReady, actionRoleNotNull, minigameOpened, loginOpened, sceneIsLogin)：
    /// <list type="number">
    /// <item><description>fightReady &amp;&amp; actionRoleNotNull → Combat（最高优先级）；</description></item>
    /// <item><description>否则 minigameOpened → Minigame；</description></item>
    /// <item><description>否则 saveReady → Field；</description></item>
    /// <item><description>否则 loginOpened OR sceneIsLogin → Menu；</description></item>
    /// <item><description>否则 → Boot。</description></item>
    /// </list>
    ///
    /// 三条子属性分工：
    /// <list type="bullet">
    /// <item><description><b>1.A 唯一性</b>：实际返回值与上述公式期望值字面相等。</description></item>
    /// <item><description><b>1.B 确定性</b>：同一输入连续调用 5 次 <see cref="SessionDetector.Detect"/>
    ///     必须始终返回同一值（缓存 / 反射 lazy resolve 不引入抖动）。</description></item>
    /// <item><description><b>1.C 纯函数</b>：调用前后 fake 单例字段引用 / 字段值未被改写
    ///     —— SessionDetector 只读不写。</description></item>
    /// </list>
    ///
    /// 静态状态隔离：与 <see cref="SessionDetectorTests"/> 共用同一组 fake 单例
    /// （<see cref="FakeFightGamePlay.Instance"/> / <see cref="FakeSessionSaveManager.Instance"/> /
    /// <see cref="FakeSessionSceneMgr.Instance"/>），通过
    /// <see cref="SessionDetectorStaticStateCollection"/> 串行执行避免并行串扰；
    /// 每次 FsCheck 迭代结束在 <see cref="ResetFakes"/> 中清理，
    /// 整个测试类生命周期结束在 <see cref="Dispose"/> 中再清理一次兜底。
    /// </summary>
    [Collection(SessionDetectorStaticStateCollection.Name)]
    public sealed class SessionDetectorPropertyTests : IDisposable
    {
        // ============================================================
        // 工厂：复用 SessionDetectorTests 的 fake 类型 + GameBridge 同步调度器装配。
        // 每个属性迭代重新建一个 GameBridge / Wrapper / Detector 实例，
        // 避免 ReflectionCache 在不同测试间继承的"已确认缺失"短路结果污染本次判定。
        // ============================================================

        private static GameBridgeImpl MakeBridge()
            => new GameBridgeImpl(action => action(), null);

        private static SaveManagerWrapper MakeSave(GameBridgeImpl bridge)
            => new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSessionSaveManager).FullName,
                // 这三个 enum 类型 SessionDetector 用不到，但 SaveManagerWrapper 构造仍需要；
                // 复用 SaveManagerWrapperTests 已有的 fake enum 避免重复造轮子。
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

        // ============================================================
        // 静态字段清理。属性测试主体里每次"装配 → Detect → 断言"完成后必须立即调用，
        // 否则 FsCheck 的下一次迭代会读到上一轮残留的 fake 单例引用导致假阳。
        // ============================================================

        private static void ResetFakes()
        {
            FakeFightGamePlay.Instance = null;
            FakeSessionSaveManager.Instance = null;
            FakeSessionSceneMgr.Instance = null;
        }

        public void Dispose() => ResetFakes();

        // ============================================================
        // 公式：把 6 个布尔信号映射到期望 SessionState
        // ============================================================

        private static SessionState Expected(SessionInput x)
        {
            // Combat：必须同时满足 fightReady（Fight.GamePlay.Instance != null）和
            // actionRoleNotNull（m_actionRole != null）。少一个都退到下一档。
            if (x.FightReady && x.ActionRoleNotNull) return SessionState.Combat;
            if (x.MinigameOpened) return SessionState.Minigame;
            if (x.SaveReady) return SessionState.Field;
            if (x.LoginOpened || x.SceneIsLogin) return SessionState.Menu;
            return SessionState.Boot;
        }

        // ============================================================
        // 装配 fake 单例 / UI 代理。返回的句柄可在断言前后做 referential identity 比较。
        // ============================================================

        private static Setup ArrangeFakes(SessionInput x)
        {
            ResetFakes();

            // SaveData：仅判 SaveDataObj 是否为 null，给一个空 placeholder 即可让 IsField 命中。
            FakeSessionSaveData savePayload = null;
            if (x.SaveReady)
            {
                savePayload = new FakeSessionSaveData();
                FakeSessionSaveManager.Instance = new FakeSessionSaveManager
                {
                    m_saveData = savePayload
                };
            }

            // Fight.GamePlay：fightReady 决定 Instance 是否非 null；
            // actionRoleNotNull 决定 m_actionRole 是否非 null —— 在 Instance == null
            // 时该位被 IsCombat 短路忽略，依然纳入生成集以增加 fuzz 覆盖。
            object actionRolePayload = null;
            if (x.FightReady)
            {
                if (x.ActionRoleNotNull) actionRolePayload = new object();
                FakeFightGamePlay.Instance = new FakeFightGamePlay
                {
                    m_actionRole = actionRolePayload
                };
            }

            // SceneMgr：sceneIsLogin 决定 m_curScene == Login；其它枚举值（Field）作为
            // "存在但非 Login" 的对照场景，覆盖 IsMenu 兜底分支的 false 路径。
            if (x.SceneIsLogin)
            {
                FakeSessionSceneMgr.Instance = new FakeSessionSceneMgr
                {
                    m_curScene = FakeSessionSceneEnum.Login
                };
            }
            else
            {
                FakeSessionSceneMgr.Instance = new FakeSessionSceneMgr
                {
                    m_curScene = FakeSessionSceneEnum.Field
                };
            }

            var ui = new TestableUIManagerProxy
            {
                MinigameOpened = x.MinigameOpened,
                LoginOpened = x.LoginOpened,
            };

            return new Setup
            {
                Save = FakeSessionSaveManager.Instance,
                SaveDataPayload = savePayload,
                Fight = FakeFightGamePlay.Instance,
                ActionRolePayload = actionRolePayload,
                Scene = FakeSessionSceneMgr.Instance,
                Ui = ui,
            };
        }

        // ============================================================
        // **Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5**
        // Property 1.A — 唯一性：返回值字面等于公式期望值
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(SessionInputArbitrary) })]
        public Property Detect_Uniqueness_ReturnsExpectedState(SessionInput x)
        {
            return new Func<bool>(() =>
            {
                try
                {
                    var setup = ArrangeFakes(x);
                    var bridge = MakeBridge();
                    var save = MakeSave(bridge);
                    var detector = MakeDetector(bridge, save, setup.Ui);

                    var actual = detector.Detect();
                    return actual == Expected(x);
                }
                finally
                {
                    ResetFakes();
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 1.A: SessionDetector 唯一映射 (saveReady, fightReady, actionRole, minigame, login, sceneLogin) → SessionState");
        }

        // ============================================================
        // **Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5**
        // Property 1.B — 确定性：同一输入多次调用结果完全一致
        //
        // 真实运行中 SessionDetector 每 100ms 被 CheatManager 调一次，
        // 必须保证在没有外部状态变化时连续调用返回稳定值，
        // 否则 OnSessionEnter / OnSessionExit 会因为反复"切回切去"被错误触发。
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(SessionInputArbitrary) })]
        public Property Detect_Determinism_StableAcrossRepeatedCalls(SessionInput x)
        {
            return new Func<bool>(() =>
            {
                try
                {
                    var setup = ArrangeFakes(x);
                    var bridge = MakeBridge();
                    var save = MakeSave(bridge);
                    var detector = MakeDetector(bridge, save, setup.Ui);

                    var first = detector.Detect();
                    for (int i = 0; i < 4; i++)
                    {
                        if (detector.Detect() != first) return false;
                    }
                    // 同时与公式期望值对齐，防止 detector 把 5 次调用都 stuck 在某个错误值上。
                    return first == Expected(x);
                }
                finally
                {
                    ResetFakes();
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 1.B: SessionDetector 多次调用结果稳定");
        }

        // ============================================================
        // **Validates: Requirements 1.1, 1.2, 1.3, 1.4, 1.5**
        // Property 1.C — 纯函数：Detect 不修改外部状态
        //
        // SessionDetector 只读不写。校验调用前后：
        //   * fake 单例字段引用未变；
        //   * SaveData / m_actionRole / m_curScene 等关键字段未被改写；
        //   * UIManagerProxy 上的标志位未被改写。
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(SessionInputArbitrary) })]
        public Property Detect_Purity_DoesNotMutateGameState(SessionInput x)
        {
            return new Func<bool>(() =>
            {
                try
                {
                    var setup = ArrangeFakes(x);
                    var bridge = MakeBridge();
                    var save = MakeSave(bridge);
                    var detector = MakeDetector(bridge, save, setup.Ui);

                    // 调用 3 次（包括首次反射 lazy resolve + 2 次缓存命中）
                    detector.Detect();
                    detector.Detect();
                    detector.Detect();

                    // 单例字段引用稳定
                    if (!ReferenceEquals(FakeSessionSaveManager.Instance, setup.Save)) return false;
                    if (!ReferenceEquals(FakeFightGamePlay.Instance, setup.Fight)) return false;
                    if (!ReferenceEquals(FakeSessionSceneMgr.Instance, setup.Scene)) return false;

                    // SaveData 内容稳定
                    if (setup.Save != null)
                    {
                        if (!ReferenceEquals(setup.Save.m_saveData, setup.SaveDataPayload)) return false;
                    }

                    // m_actionRole 内容稳定
                    if (setup.Fight != null)
                    {
                        if (!ReferenceEquals(setup.Fight.m_actionRole, setup.ActionRolePayload)) return false;
                    }

                    // m_curScene 字段未被改写
                    if (setup.Scene != null)
                    {
                        var expectedScene = x.SceneIsLogin
                            ? FakeSessionSceneEnum.Login
                            : FakeSessionSceneEnum.Field;
                        if (setup.Scene.m_curScene != expectedScene) return false;
                    }

                    // UI 代理标志位未被改写
                    if (setup.Ui.MinigameOpened != x.MinigameOpened) return false;
                    if (setup.Ui.LoginOpened != x.LoginOpened) return false;

                    return true;
                }
                finally
                {
                    ResetFakes();
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 1.C: SessionDetector 纯函数（不修改外部状态）");
        }
    }

    #region 输入模型 + 辅助容器

    /// <summary>
    /// SessionDetector 输入信号六元组：覆盖 design.md §1 全部判定支路。
    /// 每个布尔位都对应一个真实可观察的游戏状态，组合空间 2^6 = 64 种。
    /// </summary>
    public sealed class SessionInput
    {
        /// <summary><c>SaveManager.Instance.m_saveData != null</c>。Field 状态硬指标。</summary>
        public bool SaveReady { get; set; }

        /// <summary><c>Fight.GamePlay.Instance != null</c>。Combat 必要条件。</summary>
        public bool FightReady { get; set; }

        /// <summary><c>m_actionRole != null</c>。仅当 <see cref="FightReady"/> 同时为 true 才进 Combat。</summary>
        public bool ActionRoleNotNull { get; set; }

        /// <summary>任意一个 7 种小游戏窗口已打开（由 <see cref="TestableUIManagerProxy"/> 控制）。</summary>
        public bool MinigameOpened { get; set; }

        /// <summary><c>LoginWindow</c> 已打开（由 <see cref="TestableUIManagerProxy"/> 控制）。</summary>
        public bool LoginOpened { get; set; }

        /// <summary><c>SceneMgr.m_curScene == SceneEnum.Login</c>。Menu 兜底信号。</summary>
        public bool SceneIsLogin { get; set; }

        public override string ToString() =>
            $"Input(save={SaveReady}, fight={FightReady}, action={ActionRoleNotNull}, mini={MinigameOpened}, login={LoginOpened}, sceneLogin={SceneIsLogin})";
    }

    /// <summary>装配后的句柄集合，用于 1.C 的"不修改外部状态"反断言。</summary>
    internal sealed class Setup
    {
        public FakeSessionSaveManager Save;
        public FakeSessionSaveData SaveDataPayload;
        public FakeFightGamePlay Fight;
        public object ActionRolePayload;
        public FakeSessionSceneMgr Scene;
        public TestableUIManagerProxy Ui;
    }

    #endregion

    #region FsCheck Arbitrary

    /// <summary>
    /// 6 个独立布尔位均匀采样。FsCheck 默认 <see cref="bool"/> shrink 路径会把 true 收敛到 false，
    /// 因此触发反例时打印的最小 counterexample 自然落在"刚好启用某个标志位"的最小输入上。
    /// </summary>
    public static class SessionInputArbitrary
    {
        public static Arbitrary<SessionInput> Inputs()
        {
            var gen = from save in Arb.Default.Bool().Generator
                      from fight in Arb.Default.Bool().Generator
                      from action in Arb.Default.Bool().Generator
                      from mini in Arb.Default.Bool().Generator
                      from login in Arb.Default.Bool().Generator
                      from sceneLogin in Arb.Default.Bool().Generator
                      select new SessionInput
                      {
                          SaveReady = save,
                          FightReady = fight,
                          ActionRoleNotNull = action,
                          MinigameOpened = mini,
                          LoginOpened = login,
                          SceneIsLogin = sceneLogin,
                      };
            return Arb.From(gen);
        }
    }

    #endregion
}
