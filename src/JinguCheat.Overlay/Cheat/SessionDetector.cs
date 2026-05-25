using System;
using JinguCheat.Overlay.Cheat.GameBridge;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// 会话状态判定器。Cheat_Manager 每 100ms 调用一次
    /// <see cref="Detect"/>，按 Combat &gt; Minigame &gt; Field &gt; Menu &gt; Boot
    /// 的优先级返回当前 <see cref="SessionState"/>。详见 design.md §1 与 requirements.md R1.1–R1.5。
    /// </summary>
    /// <remarks>
    /// 设计要点：
    /// <list type="bullet">
    /// <item><description><b>纯函数语义</b>：判定本身不持有可变状态，状态机由 Cheat_Manager 维护；
    ///     这样既方便单元测试构造任意"游戏快照"，也便于后续 Property Test（任务 6.8）覆盖三元组。</description></item>
    /// <item><description><b>容忍依赖缺失</b>：<see cref="GameBridge.GameBridge"/> 必须传入
    ///     —— 它是反射缓存唯一入口；<see cref="SaveManagerWrapper"/> 与 <see cref="UIManagerProxy"/>
    ///     允许 null（对应任务 6.2 尚未装配的过渡期 / 单元测试场景）；为 null 时直接跳过对应分支。</description></item>
    /// <item><description><b>Combat 优先于 Minigame</b>：某些剧情会同时打开小游戏窗口和战斗结算流程，
    ///     此时应判定为 Combat 让 Combat_Module 接管（design.md §1 注解）。</description></item>
    /// <item><description><b>Boot 兜底</b>：所有信号都为 false / null 时返回 <see cref="SessionState.Boot"/>，
    ///     不再尝试通过 <see cref="SaveManagerWrapper.IsReady"/> 推断 Menu，
    ///     避免误把"游戏未初始化"识别为"主菜单"。仅当
    ///     <c>SceneMgr.m_curScene == SceneEnum.Login</c> 或 LoginWindow 打开 才视为 Menu。</description></item>
    /// </list>
    /// </remarks>
    public sealed class SessionDetector
    {
        // ---- 反射符号常量（避免 magic string 散落） ------------------------

        /// <summary><c>Fight.GamePlay</c> 单例类型全名。Combat 判定的关键依赖。</summary>
        public const string FightGamePlayTypeName = "Fight.GamePlay";

        /// <summary><c>Fight.GamePlay.m_actionRole</c> 字段：当前正在行动的 Role；非 null 时确认战斗已实际开始。</summary>
        public const string FightActionRoleField = "m_actionRole";

        /// <summary><c>SceneMgr</c> 单例类型全名。Menu 判定兜底依赖。</summary>
        public const string SceneMgrTypeName = "SceneMgr";

        /// <summary><c>SceneMgr.m_curScene</c> 字段：当前场景枚举（<c>SceneEnum</c>）。</summary>
        public const string SceneMgrCurSceneField = "m_curScene";

        /// <summary><c>SceneEnum</c> 类型全名。<c>EnumValue</c> 通过它解析 <c>Login</c> 字面量。</summary>
        public const string SceneEnumTypeName = "SceneEnum";

        /// <summary><c>SceneEnum.Login</c> 字面量。等于此值时视为主菜单。</summary>
        public const string SceneEnumLoginMember = "Login";

        // ---- 依赖 -----------------------------------------------------------
        private readonly GameBridge.GameBridge _bridge;
        private readonly SaveManagerWrapper _save;
        private readonly UIManagerProxy _ui;

        // 类型 / 字段名（可由 internal 构造覆盖供测试注入 fake 类型）
        private readonly string _fightTypeName;
        private readonly string _fightActionRoleField;
        private readonly string _sceneMgrTypeName;
        private readonly string _sceneMgrCurSceneField;
        private readonly string _sceneEnumTypeName;
        private readonly string _sceneEnumLoginMember;

        // ---- 构造 -----------------------------------------------------------

        /// <summary>
        /// 装配 SessionDetector。<paramref name="bridge"/> 必须；
        /// <paramref name="save"/> / <paramref name="ui"/> 允许 null（在任务 6.2 / 6.4 把整套依赖串起来之前），
        /// 缺失时对应判定分支静默跳过。
        /// </summary>
        public SessionDetector(
            GameBridge.GameBridge bridge,
            SaveManagerWrapper save = null,
            UIManagerProxy ui = null)
            : this(bridge, save, ui,
                  FightGamePlayTypeName,
                  FightActionRoleField,
                  SceneMgrTypeName,
                  SceneMgrCurSceneField,
                  SceneEnumTypeName,
                  SceneEnumLoginMember)
        {
        }

        /// <summary>
        /// 测试 / 主控装配用构造：注入自定义类型名。
        /// </summary>
        /// <remarks>
        /// 单元测试通过此重载把 <c>Fight.GamePlay</c> / <c>SceneMgr</c> / <c>SceneEnum</c>
        /// 替换为 fake 类型，避免在测试程序集里再造一份与游戏完全同名的类型造成符号冲突。
        /// </remarks>
        internal SessionDetector(
            GameBridge.GameBridge bridge,
            SaveManagerWrapper save,
            UIManagerProxy ui,
            string fightTypeName,
            string fightActionRoleField,
            string sceneMgrTypeName,
            string sceneMgrCurSceneField,
            string sceneEnumTypeName,
            string sceneEnumLoginMember)
        {
            _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _save = save;
            _ui = ui;
            _fightTypeName = string.IsNullOrEmpty(fightTypeName) ? FightGamePlayTypeName : fightTypeName;
            _fightActionRoleField = string.IsNullOrEmpty(fightActionRoleField) ? FightActionRoleField : fightActionRoleField;
            _sceneMgrTypeName = string.IsNullOrEmpty(sceneMgrTypeName) ? SceneMgrTypeName : sceneMgrTypeName;
            _sceneMgrCurSceneField = string.IsNullOrEmpty(sceneMgrCurSceneField) ? SceneMgrCurSceneField : sceneMgrCurSceneField;
            _sceneEnumTypeName = string.IsNullOrEmpty(sceneEnumTypeName) ? SceneEnumTypeName : sceneEnumTypeName;
            _sceneEnumLoginMember = string.IsNullOrEmpty(sceneEnumLoginMember) ? SceneEnumLoginMember : sceneEnumLoginMember;
        }

        // ---- 判定主入口 ----------------------------------------------------

        /// <summary>
        /// 计算并返回当前会话状态。
        /// </summary>
        /// <remarks>
        /// 判定顺序：
        /// <list type="number">
        /// <item><description>Combat：<c>Fight.GamePlay.Instance != null &amp;&amp; m_actionRole != null</c>；</description></item>
        /// <item><description>Minigame：<see cref="UIManagerProxy.AnyMinigameWindowOpened"/>；</description></item>
        /// <item><description>Field：<see cref="SaveManagerWrapper.SaveDataObj"/> 不为 null；</description></item>
        /// <item><description>Menu：<see cref="UIManagerProxy.IsLoginWindowOpened"/> 或
        ///     <c>SceneMgr.Instance.m_curScene == SceneEnum.Login</c>；</description></item>
        /// <item><description>Boot：以上均不满足。</description></item>
        /// </list>
        /// 任意分支内的反射 / 字段读取异常都被 <see cref="GameBridge.GameBridge"/> 内部吞掉
        /// 降级为 null，因此本方法不需要再包 try / catch。
        /// </remarks>
        public SessionState Detect()
        {
            if (IsCombat()) return SessionState.Combat;
            if (IsMinigame()) return SessionState.Minigame;
            if (IsField()) return SessionState.Field;
            if (IsMenu()) return SessionState.Menu;
            return SessionState.Boot;
        }

        // ---- 各状态判定（拆开便于单测覆盖与未来扩展） ----------------------

        private bool IsCombat()
        {
            // 走 ReflectionCache + MonoSingletonProbe 链路，保留对"Fight.GamePlay 类型缺失"的容忍：
            // ResolveType 会把不存在的类型记进 _knownMissing，下次直接 O(1) 短路。
            var fightType = _bridge.Cache.ResolveType(_fightTypeName);
            if (fightType == null) return false;

            var fightInstance = _bridge.Singletons.GetInstance(fightType);
            if (fightInstance == null) return false;

            // 行动 Role 非 null 时才算"战斗已开始"——
            // FightBegin 调用后到第一回合 actionRole 装载前，仍按 Field/Menu 处理。
            var actionRole = _bridge.ReadField<object>(fightInstance, _fightActionRoleField);
            return actionRole != null;
        }

        private bool IsMinigame()
        {
            // UI 代理在任务 6.2 前为 stub，AnyMinigameWindowOpened 恒返回 false，本分支不会命中。
            return _ui != null && _ui.AnyMinigameWindowOpened();
        }

        private bool IsField()
        {
            // SaveData 引用是 Field 状态的唯一硬指标：玩家已读档（含新建存档）。
            // SaveManagerWrapper 在 SaveManager 缺失时返回 null，等价于"读档未完成"。
            return _save != null && _save.SaveDataObj != null;
        }

        private bool IsMenu()
        {
            // 1) UI 代理的快速路径：LoginWindow 打开即认定为主菜单。
            if (_ui != null && _ui.IsLoginWindowOpened()) return true;

            // 2) 兜底：SceneMgr.Instance.m_curScene == SceneEnum.Login。
            //    走两次 ResolveType + 一次 EnumValue，全部命中后续都走缓存零开销。
            var sceneMgrType = _bridge.Cache.ResolveType(_sceneMgrTypeName);
            if (sceneMgrType == null) return false;

            var sceneMgr = _bridge.Singletons.GetInstance(sceneMgrType);
            if (sceneMgr == null) return false;

            var curScene = _bridge.ReadField<object>(sceneMgr, _sceneMgrCurSceneField);
            if (curScene == null) return false;

            var loginEnum = _bridge.EnumValue(_sceneEnumTypeName, _sceneEnumLoginMember);
            if (loginEnum == null) return false;

            // curScene 反射读出来已经是装箱 enum（与 EnumValue 返回值一致），用 Equals 比较底层值即可。
            return curScene.Equals(loginEnum);
        }
    }
}
