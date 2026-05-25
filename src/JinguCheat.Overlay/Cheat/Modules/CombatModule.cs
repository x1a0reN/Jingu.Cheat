using System;
using System.Collections;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 战斗修改模块 <c>combat</c>。详见 design.md §M15 与 requirements.md R15、R17。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>已实现的 op 范围</b>:
    /// <list type="bullet">
    /// <item><description><c>heal-all</c>(R15.8):把所有友方 Role 的 <c>m_curHp</c> 重置为 <c>m_maxHp</c>。</description></item>
    /// <item><description><c>enemy-one-hp</c>(R15.9):args.roleId → 把指定敌方 <c>m_curHp = 1</c>(不立即触发死亡)。</description></item>
    /// <item><description><c>kill-enemy</c>(R17.8):args.roleId → 把指定敌方 <c>m_curHp = 0</c> 并 <c>m_dead = true</c>。</description></item>
    /// <item><description><c>move-role</c>(R17.9):args { x, y } → <see cref="FightProxy.MoveActionRole"/>。</description></item>
    /// <item><description><c>instant-win</c>(R17.1):<see cref="FightProxy.InvokeWin"/>。</description></item>
    /// <item><description><c>instant-lose</c>(R17.2):<see cref="FightProxy.InvokeLose"/>(args.confirm 二次确认)。</description></item>
    /// <item><description><c>skip-enemy</c>(R17.3):<see cref="FightProxy.SkipCurrentAction"/>(仅当 actionRole 是敌方时)。</description></item>
    /// <item><description><c>restart</c>(R17.4):<see cref="FightProxy.InvokeRestart"/>(args.confirm 二次确认)。</description></item>
    /// <item><description><c>cancel</c>(R17.5):<see cref="FightProxy.InvokeCancel"/>(args.confirm 二次确认)。</description></item>
    /// <item><description><c>toggle-player-invincible</c>(R15.1):args.enabled → <c>CombatConfig.PlayerInvincible</c>。</description></item>
    /// <item><description><c>toggle-enemy-one-shot</c>(R15.2):args.enabled → <c>CombatConfig.EnemyOneShot</c>。</description></item>
    /// <item><description><c>toggle-infinite-mp</c>(R15.3):args.enabled → <c>CombatConfig.InfiniteMp</c>。</description></item>
    /// <item><description><c>toggle-no-cooldown</c>(R15.4):args.enabled → <c>CombatConfig.NoCooldown</c>。</description></item>
    /// <item><description><c>toggle-infinite-move</c>(R15.5):args.enabled → <c>CombatConfig.InfiniteMove</c>。</description></item>
    /// <item><description><c>toggle-guaranteed-crit</c>(R15.6):args.enabled → <c>CombatConfig.GuaranteedCrit</c>。</description></item>
    /// <item><description><c>toggle-guaranteed-eva</c>(R15.7):args.enabled → <c>CombatConfig.GuaranteedEva</c>。</description></item>
    /// <item><description><c>toggle-no-action-cost</c>(R17.6):args.enabled → <c>CombatConfig.NoActionCost</c>。</description></item>
    /// <item><description><c>toggle-show-combat-log</c>(R17.7):args.enabled → <c>CombatConfig.ShowCombatLog</c>(只切配置,日志推送在 11.3 段实现)。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>16ms 高频 Tick</b>:仅在 <see cref="FightProxy.IsActive"/> = true 时执行。
    /// 按 <see cref="CombatConfig"/> 的 9 个开关位状态依次调用 <c>Apply*</c> 方法,每个 Apply
    /// 内部用独立 try/catch 包住,单字段写入失败不影响其他开关。<see cref="OnRevert"/> 在战斗结束
    /// 或紧急关闭时把 <see cref="_lastActionRole"/> 上残留的 EnemyOneShot 副作用回写,
    /// 用户开关偏好(<see cref="CombatConfig"/>)保留。
    /// </para>
    /// <para>
    /// <b>EnemyOneShot 状态机</b>:每帧 diff <c>m_actionRole</c>,新值是敌方 Role 时把 <c>m_damage</c>
    /// 原值缓存到 <see cref="_enemyOriginalDamage"/>,写入 <see cref="EnemyOneShotDamageValue"/>;
    /// actionRole 切换或离开战斗时把原值回写上一帧的敌方 Role。Role 上候选字段名
    /// <c>m_damage</c> / <c>m_atk</c> / <c>m_attack</c>。
    /// </para>
    /// <para>
    /// <b>友方阵营判定</b>:Role 上 <c>m_camp</c> 字段是 <c>CampType</c> 枚举的底层 int,
    /// 默认 <c>0 = Player</c>(玩家方);用户可通过
    /// <see cref="CombatConfig.FriendlyCamps"/> 在 UI 把额外阵营加入白名单(剧情同盟 NPC 等)。
    /// 字段缺失或类型不匹配时该 Role 视为敌方(保守语义,避免误把敌人当友方治疗)。
    /// </para>
    /// <para>
    /// <b>候选字段名探测</b>:不同游戏版本字段名可能漂移,模块在首帧用
    /// <see cref="GameBridge.ReflectionCache.ResolveField"/> 逐个候选探测并缓存真实名;
    /// 全部缺失视为该开关在当前版本不可用,记录一次性日志后静默跳过(避免每帧风暴)。
    /// </para>
    /// <para>
    /// <b>Snapshot/Restore</b>:开关偏好走 <see cref="CombatConfig"/> 持久化(由 ConfigStore 自动落盘);
    /// 运行期状态(<see cref="_lastActionRole"/> / <see cref="_enemyOriginalDamage"/>)不入 Snapshot,
    /// 战斗结束 <see cref="OnSessionExit"/> 自动 Revert 即可。
    /// </para>
    /// <para>
    /// <b>SaveData / Fight.GamePlay 缺失静默</b>:所有 op handler 在
    /// <see cref="FightProxy.IsActive"/> = false 时返回 SESSION_FORBIDDEN(R15.10 战斗外不可写);
    /// FightProxy 缺失候选方法时反射调用 no-op,响应仍返回 ok=true(best-effort 语义),
    /// 由 health-check 暴露具体缺失符号给用户。
    /// </para>
    /// </remarks>
    public sealed class CombatModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "combat";

        /// <summary>每帧 tick 间隔(毫秒),与 design.md §5 一致。</summary>
        public const int TickIntervalEachFrameMs = 16;

        /// <summary>"杀掉敌方"的 m_curHp 写入值。</summary>
        public const float KillEnemyHpValue = 0f;

        /// <summary>"敌方 1 滴血"的 m_curHp 写入值(R15.9)。</summary>
        public const float EnemyOneHpValue = 1f;

        /// <summary>EnemyOneShot 写入的临时伤害值(R15.2)。</summary>
        public const float EnemyOneShotDamageValue = 999_999f;

        /// <summary>必定暴击 / 必定闪避写入值(R15.6 / R15.7)。</summary>
        public const float GuaranteedRateValue = 1.0f;

        /// <summary>Role 上当前 HP 字段名。</summary>
        public const string RoleCurHpFieldName = "m_curHp";

        /// <summary>Role 上 HP 上限字段名。</summary>
        public const string RoleMaxHpFieldName = "m_maxHp";

        /// <summary>Role 上"死亡标志"字段名(R17.8)。</summary>
        public const string RoleDeadFieldName = "m_dead";

        /// <summary>Role 上"阵营"字段名。</summary>
        public const string RoleCampFieldName = "m_camp";

        /// <summary>Role 上当前 MP 字段名(R15.3)。</summary>
        public const string RoleCurMpFieldName = "m_curMp";

        /// <summary>Role 上 MP 上限字段名(R15.3)。</summary>
        public const string RoleMaxMpFieldName = "m_maxMp";

        /// <summary>Role 上"id"字段名候选,逐个探测。</summary>
        public static readonly string[] RoleIdFieldCandidates = new[]
        {
            "m_id",
            "Id",
            "m_roleId",
        };

        /// <summary>Role 上"伤害"字段名候选(R15.2 EnemyOneShot)。</summary>
        public static readonly string[] RoleDamageFieldCandidates = new[]
        {
            "m_damage",
            "m_atk",
            "m_attack",
        };

        /// <summary>Role 上"剩余移动力"字段名候选(R15.5 InfiniteMove)。</summary>
        public static readonly string[] RoleMoveLeftFieldCandidates = new[]
        {
            "m_leftMove",
            "m_moveLeft",
            "m_movePoint",
            "m_movePointLeft",
        };

        /// <summary>Role 上"最大移动力"字段名候选(R15.5)。</summary>
        public static readonly string[] RoleMoveMaxFieldCandidates = new[]
        {
            "m_maxMove",
            "m_moveMax",
            "m_movePointMax",
        };

        /// <summary>Role 上"暴击率"字段名候选(R15.6)。</summary>
        public static readonly string[] RoleCritRateFieldCandidates = new[]
        {
            "m_tmpCrt",
            "m_critRate",
            "m_crt",
        };

        /// <summary>Role 上"闪避率"字段名候选(R15.7)。</summary>
        public static readonly string[] RoleEvaRateFieldCandidates = new[]
        {
            "m_tmpEva",
            "m_evaRate",
            "m_eva",
        };

        /// <summary>Role 上"行动点"字段名候选(R17.6 NoActionCost)。</summary>
        public static readonly string[] RoleActionPointFieldCandidates = new[]
        {
            "m_actionPoint",
            "m_ap",
        };

        /// <summary>Role 上"行动点上限"字段名候选(R17.6)。</summary>
        public static readonly string[] RoleActionPointMaxFieldCandidates = new[]
        {
            "m_actionPointMax",
            "m_apMax",
            "m_maxActionPoint",
        };

        /// <summary>Role 上"技能 CD 字典"字段名候选(R15.4 NoCooldown)。</summary>
        public static readonly string[] RoleSkillCdDicFieldCandidates = new[]
        {
            "m_skillCdDic",
            "m_cdDic",
            "m_skillCdMap",
        };

        /// <summary>Role 上"主动技能列表"字段名候选(R15.4 备用路径)。</summary>
        public static readonly string[] RoleActivesFieldCandidates = new[]
        {
            "m_actives",
            "m_activeSkills",
        };

        /// <summary>Role 上"被动技能列表"字段名候选(R15.4 备用路径)。</summary>
        public static readonly string[] RolePassivesFieldCandidates = new[]
        {
            "m_passives",
            "m_passiveSkills",
        };

        /// <summary>SkillInfo / SkillData 上"当前冷却"字段名候选(R15.4)。</summary>
        public static readonly string[] SkillCurCdFieldCandidates = new[]
        {
            "m_curCD",
            "m_curCd",
            "m_cd",
            "m_cooldown",
        };

        /// <summary>Role 上"buff 集合"字段名候选(R17.6 / R17.7)。</summary>
        public static readonly string[] RoleBuffsFieldCandidates = new[]
        {
            "m_buffs",
            "m_buffList",
        };

        /// <summary>Role 上"名称"字段名候选(combat-tick payload.name)。</summary>
        public static readonly string[] RoleNameFieldCandidates = new[]
        {
            "m_name",
            "Name",
        };

        /// <summary>BuffInfo 上"id"字段名候选(R17.6 combat-log diff)。</summary>
        public static readonly string[] BuffIdFieldCandidates = new[]
        {
            "m_id",
            "Id",
            "m_buffId",
        };

        /// <summary>combat-tick 节流间隔(ms)。CheatEventStream 默认表也设了 200ms,这里再做一道本地闸门避免每帧构造 payload。</summary>
        public const int CombatTickPushIntervalMs = 200;

        /// <summary>combat-log 合批推送间隔(ms),与 design.md §9.4 一致。</summary>
        public const int CombatLogPushIntervalMs = 50;

        /// <summary>combat-tick payload 内 roles 单帧上限(R17.7 / design.md "≤ 64 个 Role")。</summary>
        public const int CombatTickMaxRoles = 64;

        /// <summary>combat-log buffer 上限(防止订阅未就绪时无限堆积)。</summary>
        public const int CombatLogBufferLimit = 200;

        // ---- 私有运行期状态 -----------------------------------------------

        /// <summary>
        /// 上一帧观察到的 <c>m_actionRole</c> 引用,用于 EnemyOneShot 状态机做引用 diff。
        /// 引用相同 = 同一 Role 行动持续中,不重复写 <c>m_damage</c>;引用不同 = 切换,
        /// 先把 <see cref="_enemyOriginalDamage"/> 回写老 Role 再处理新 Role。
        /// </summary>
        private object _lastActionRole;

        /// <summary>
        /// EnemyOneShot 写入 999999 之前缓存的原始 <c>m_damage</c>;离场时回写到 <see cref="_lastActionRole"/>。
        /// </summary>
        private float _enemyOriginalDamage;

        /// <summary>
        /// 实际写入 <see cref="_lastActionRole"/> 的字段名(从候选数组探测得到);
        /// 离场回写时必须用同一字段名,避免 m_damage / m_atk / m_attack 错配。
        /// </summary>
        private string _enemyOriginalDamageField;

        /// <summary>
        /// EnemyOneShot 是否已写入临时伤害。仅当为 true 时 <see cref="OnRevert"/> 才回写,
        /// 避免对未被改动的 Role 误把 0 当原值写回。
        /// </summary>
        private bool _enemyOriginalDamageCaptured;

        /// <summary>
        /// 候选字段名探测缓存:语义键 → 真实字段名。<c>null</c> 表示已探测但全部缺失。
        /// 用于避免每帧重复 ResolveField,以及只在首次缺失时记一行日志。
        /// </summary>
        private readonly Dictionary<string, string> _resolvedFieldCache =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// 已经记过"字段缺失"日志的语义键,防止每帧风暴。
        /// </summary>
        private readonly HashSet<string> _fieldMissingLogged =
            new HashSet<string>(StringComparer.Ordinal);

        /// <summary>combat-tick 上一次推送的逻辑时间(ms);初始化为 long.MinValue 让首帧立即推。</summary>
        private long _lastCombatTickMs = long.MinValue;

        /// <summary>combat-log 上一次推送的逻辑时间(ms);初始化为 long.MinValue 让首条立即推。</summary>
        private long _lastCombatLogPushMs = long.MinValue;

        /// <summary>
        /// combat-log buff diff 用的"上一帧每个 Role 的 buff id 集合"快照。
        /// key = Role 引用(<see cref="ReferenceEqualityComparer"/> 等价语义,直接用引用比较),
        /// value = 上一帧观察到的 buff id 集合。Role 离场后会在快照里清掉。
        /// </summary>
        private readonly Dictionary<object, HashSet<int>> _buffSnapshots =
            new Dictionary<object, HashSet<int>>();

        /// <summary>combat-log 合批 buffer。每次推送后清空。</summary>
        private readonly List<object> _combatLogBuffer = new List<object>();



        /// <summary>
        /// 反射代理。OnRegisterCore 时根据 <see cref="CheatContext.Bridge"/> 创建,
        /// Bridge 缺失则保持 null,所有 op 入口会在 <see cref="EnsureProxy"/> 处早返。
        /// </summary>
        /// <remarks>
        /// 用 internal setter 暴露给单元测试覆盖:测试可直接 <c>module.Fight = new TestableFightProxy()</c>
        /// 重写 IsActive / TryReadActionRole / 各 Invoke* 行为,无需启动整个 Bridge。
        /// </remarks>
        internal FightProxy Fight { get; set; }

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "战斗";

        /// <summary>
        /// AvailableIn = Combat。其它会话状态下 IPC 层会返回 SESSION_FORBIDDEN。
        /// 与 design.md §5 22-module 表 combat 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Combat;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.None;

        /// <inheritdoc />
        public override int TickIntervalMs => TickIntervalEachFrameMs;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "Fight.GamePlay",
            "Role.m_curHp",
            "Role.m_maxHp",
            "Role.m_camp",
        };

        // ---- 生命周期 -----------------------------------------------------

        /// <summary>注入依赖之后构建 <see cref="FightProxy"/>。Bridge 缺失静默跳过。</summary>
        protected override void OnRegisterCore()
        {
            if (Fight != null) return; // 测试已注入则尊重
            if (Ctx?.Bridge == null) return;
            try
            {
                // FightProxy 内部 logger 是 Bootstrap.TaggedLogger 类型,与 Cheat.TaggedLogger 不互通;
                // 这里传 null,模块自身的异常处理走 CheatModuleBase 熔断 + Ctx.Log 路径。
                Fight = new FightProxy(Ctx.Bridge);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".OnRegisterCore FightProxy", ex);
            }
        }

        /// <summary>
        /// 16ms 高频 tick:仅在 <see cref="FightProxy.IsActive"/> = true 时执行,
        /// 按 <see cref="CombatConfig"/> 9 个开关位状态依次调用 Apply* 方法。
        /// 每个 Apply 内部独立 try/catch,单字段写入失败不影响其他开关。
        /// </summary>
        protected override void OnTick(long nowMs)
        {
            var fight = Fight;
            if (fight == null || !fight.IsActive)
            {
                // 战斗外清理 EnemyOneShot 残留:Fight.IsActive 翻转通常意味着战斗已结束,
                // OnSessionExit→OnRevert 路径会兜底回写。这里不主动写,避免与 OnRevert 重复。
                return;
            }

            var cfg = GetCombatConfig();
            if (cfg == null) return;

            // 一次性读 actionRole + roles 列表,后续 Apply* 共用,避免每个开关单独反射一次。
            object actionRole = null;
            try
            {
                if (fight.TryReadActionRole(out var ar)) actionRole = ar;
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".OnTick.ReadActionRole", ex); }

            IList<object> roles = null;
            try
            {
                if (fight.TryReadAllRoles(out var rs)) roles = rs;
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".OnTick.ReadAllRoles", ex); }

            var friendlyCamps = ResolveFriendlyCamps();

            // ---- EnemyOneShot 状态机:无论开关是否打开都先 diff,关闭时也要把残留回写。
            ApplyEnemyOneShot(cfg.EnemyOneShot, actionRole, friendlyCamps);

            if (roles != null)
            {
                if (cfg.PlayerInvincible) ApplyPlayerInvincible(roles, friendlyCamps);
                if (cfg.InfiniteMp) ApplyInfiniteMp(roles, friendlyCamps);
                if (cfg.NoCooldown) ApplyNoCooldown(roles, friendlyCamps);
                if (cfg.InfiniteMove) ApplyInfiniteMove(roles, friendlyCamps);
                if (cfg.GuaranteedCrit) ApplyGuaranteedCrit(roles, friendlyCamps);
                else if (cfg.CritRate > 0f) ApplyCritRate(roles, friendlyCamps, ClampRate(cfg.CritRate));
                if (cfg.GuaranteedEva) ApplyGuaranteedEva(roles, friendlyCamps);
                else if (cfg.EvaRate > 0f) ApplyEvaRate(roles, friendlyCamps, ClampRate(cfg.EvaRate));
            }

            if (cfg.NoActionCost) ApplyNoActionCost(actionRole);

            // ---- 11.2 实时数据帧推送(每 200ms 推一次 combat-tick) ----
            try { MaybePushCombatTick(nowMs, fight, actionRole, roles, friendlyCamps); }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".MaybePushCombatTick", ex); }

            // ---- 11.3 战斗日志(diff m_buffs,50ms 合批) ----
            try { MaybePushCombatLog(nowMs, cfg, roles); }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".MaybePushCombatLog", ex); }
        }

        /// <summary>
        /// 战斗结束 / 模块禁用时,把 EnemyOneShot 写入的临时伤害回写,避免战后残留;
        /// 用户开关偏好 (<see cref="CombatConfig"/>) 不动。
        /// </summary>
        protected override void OnRevert()
        {
            RestoreEnemyOriginalDamage();
            _lastActionRole = null;
            _enemyOriginalDamage = 0f;
            _enemyOriginalDamageField = null;
            _enemyOriginalDamageCaptured = false;

            // 战斗结束清掉 buff 快照与 log buffer,避免下一场战斗把上一场的差集"复苏"出来。
            _buffSnapshots.Clear();
            _combatLogBuffer.Clear();
            _lastCombatTickMs = long.MinValue;
            _lastCombatLogPushMs = long.MinValue;
        }

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "heal-all": return HandleHealAll();
                case "enemy-one-hp": return HandleEnemyOneHp(req);
                case "kill-enemy": return HandleKillEnemy(req);
                case "move-role": return HandleMoveRole(req);
                case "instant-win": return HandleInstantWin();
                case "instant-lose": return HandleInstantLose(req);
                case "skip-enemy": return HandleSkipEnemy();
                case "restart": return HandleRestart(req);
                case "cancel": return HandleCancel(req);
                case "toggle-player-invincible":
                    return HandleToggle(req, "playerInvincible",
                        cfg => cfg.PlayerInvincible,
                        (cfg, v) => cfg.PlayerInvincible = v);
                case "toggle-enemy-one-shot":
                    return HandleToggle(req, "enemyOneShot",
                        cfg => cfg.EnemyOneShot,
                        (cfg, v) => cfg.EnemyOneShot = v);
                case "toggle-infinite-mp":
                    return HandleToggle(req, "infiniteMp",
                        cfg => cfg.InfiniteMp,
                        (cfg, v) => cfg.InfiniteMp = v);
                case "toggle-no-cooldown":
                    return HandleToggle(req, "noCooldown",
                        cfg => cfg.NoCooldown,
                        (cfg, v) => cfg.NoCooldown = v);
                case "toggle-infinite-move":
                    return HandleToggle(req, "infiniteMove",
                        cfg => cfg.InfiniteMove,
                        (cfg, v) => cfg.InfiniteMove = v);
                case "toggle-guaranteed-crit":
                    return HandleToggle(req, "guaranteedCrit",
                        cfg => cfg.GuaranteedCrit,
                        (cfg, v) => cfg.GuaranteedCrit = v);
                case "toggle-guaranteed-eva":
                    return HandleToggle(req, "guaranteedEva",
                        cfg => cfg.GuaranteedEva,
                        (cfg, v) => cfg.GuaranteedEva = v);
                case "toggle-no-action-cost":
                    return HandleToggle(req, "noActionCost",
                        cfg => cfg.NoActionCost,
                        (cfg, v) => cfg.NoActionCost = v);
                case "toggle-show-combat-log":
                    return HandleToggle(req, "showCombatLog",
                        cfg => cfg.ShowCombatLog,
                        (cfg, v) => cfg.ShowCombatLog = v);
                case "set-crit-rate": return HandleSetRate(req, true);
                case "set-eva-rate": return HandleSetRate(req, false);
                case "get-state": return HandleGetState();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: heal-all (R15.8)
        // ============================================================

        private CheatResponse HandleHealAll()
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();

            if (!fight.TryReadAllRoles(out var roles) || roles == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "无法读取战斗 Role 列表");
            }

            var friendlyCamps = ResolveFriendlyCamps();
            int healed = 0;
            int total = 0;
            for (int i = 0; i < roles.Count; i++)
            {
                var role = roles[i];
                if (role == null) continue;
                total++;
                if (!IsFriendlyRole(role, friendlyCamps)) continue;

                float maxHp = Ctx.Bridge.ReadField<float>(role, RoleMaxHpFieldName);
                if (maxHp <= 0f) continue;
                Ctx.Bridge.WriteFieldSync(role, RoleCurHpFieldName, maxHp);
                healed++;
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "healed", (long)healed },
                { "total", (long)total },
            });
        }

        // ============================================================
        // op: enemy-one-hp (R15.9)
        // ============================================================

        private CheatResponse HandleEnemyOneHp(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();

            if (req.Args == null || !req.Args.ContainsKey("roleId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 roleId");
            }
            int roleId = req.GetInt("roleId");

            if (!fight.TryReadAllRoles(out var roles) || roles == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "无法读取战斗 Role 列表");
            }

            var friendlyCamps = ResolveFriendlyCamps();
            var target = FindRoleById(roles, roleId);
            if (target == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "未找到 roleId=" + roleId);
            }
            // R15.9 限定"敌方":对友方 Role 走该 op 应被拒绝,避免误改友方为 1 滴血。
            if (IsFriendlyRole(target, friendlyCamps))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "目标 Role 属于友方,enemy-one-hp 仅作用于敌方");
            }

            Ctx.Bridge.WriteFieldSync(target, RoleCurHpFieldName, EnemyOneHpValue);
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "roleId", (long)roleId },
                { "curHp", (double)EnemyOneHpValue },
            });
        }

        // ============================================================
        // op: kill-enemy (R17.8)
        // ============================================================

        private CheatResponse HandleKillEnemy(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();

            if (req.Args == null || !req.Args.ContainsKey("roleId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 roleId");
            }
            int roleId = req.GetInt("roleId");

            if (!fight.TryReadAllRoles(out var roles) || roles == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "无法读取战斗 Role 列表");
            }

            var friendlyCamps = ResolveFriendlyCamps();
            var target = FindRoleById(roles, roleId);
            if (target == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "未找到 roleId=" + roleId);
            }
            if (IsFriendlyRole(target, friendlyCamps))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "目标 Role 属于友方,kill-enemy 仅作用于敌方");
            }

            // R17.8:m_curHp = 0 + m_dead = true。两者顺序不敏感,Bridge.WriteFieldSync 同步派发。
            Ctx.Bridge.WriteFieldSync(target, RoleCurHpFieldName, KillEnemyHpValue);
            Ctx.Bridge.WriteFieldSync(target, RoleDeadFieldName, true);
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "roleId", (long)roleId },
            });
        }

        // ============================================================
        // op: move-role (R17.9)
        // ============================================================

        private CheatResponse HandleMoveRole(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            if (req.Args == null || !req.Args.ContainsKey("x") || !req.Args.ContainsKey("y"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少坐标 x/y");
            }
            int x = req.GetInt("x");
            int y = req.GetInt("y");
            fight.MoveActionRole(x, y);
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "x", (long)x },
                { "y", (long)y },
            });
        }

        // ============================================================
        // op: instant-win (R17.1)
        // ============================================================

        private CheatResponse HandleInstantWin()
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            // R17.1 明确"胜利不弹二次确认",直接派发。
            fight.InvokeWin();
            return CheatResponse.Ok();
        }

        // ============================================================
        // op: instant-lose (R17.2)
        // ============================================================

        private CheatResponse HandleInstantLose(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            // R17.2:失败需二次确认。args.confirm = true 才真正派发。
            if (!req.GetBool("confirm"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "需 args.confirm=true 才能触发战斗失败");
            }
            fight.InvokeLose();
            return CheatResponse.Ok();
        }

        // ============================================================
        // op: skip-enemy (R17.3)
        // ============================================================

        private CheatResponse HandleSkipEnemy()
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();

            if (!fight.TryReadActionRole(out var actionRole) || actionRole == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "当前没有正在行动的 Role");
            }
            // 仅当 actionRole 是敌方时跳过;友方 actionRole 的 skip 由 UI 阻止。
            if (IsFriendlyRole(actionRole, ResolveFriendlyCamps()))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "当前 actionRole 属于友方,skip-enemy 仅作用于敌方");
            }
            fight.SkipCurrentAction();
            return CheatResponse.Ok();
        }

        // ============================================================
        // op: restart (R17.4)
        // ============================================================

        private CheatResponse HandleRestart(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            // R17.4:重启战斗对剧情可能不可逆,要求二次确认。
            if (!req.GetBool("confirm"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "需 args.confirm=true 才能重新开始战斗");
            }
            fight.InvokeRestart();
            return CheatResponse.Ok();
        }

        // ============================================================
        // op: cancel (R17.5)
        // ============================================================

        private CheatResponse HandleCancel(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            // R17.5 默认仅"取消当前操作",但行为可能让回合错乱。保守要求二次确认。
            if (!req.GetBool("confirm"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "需 args.confirm=true 才能取消当前操作");
            }
            fight.InvokeCancel();
            return CheatResponse.Ok();
        }

        // ============================================================
        // 私有辅助
        // ============================================================

        /// <summary>
        /// 确保 <see cref="Fight"/> 已就绪并且当前战斗处于"行动中"。
        /// 不可用时返回 null,调用方应回 SESSION_FORBIDDEN。
        /// </summary>
        private FightProxy EnsureProxy()
        {
            var fight = Fight;
            if (fight == null) return null;
            if (!fight.IsActive) return null;
            return fight;
        }

        private static CheatResponse CombatNotActive()
        {
            return CheatResponse.Error(
                CheatIpcServer.ErrorSessionForbidden,
                "当前不在战斗中,combat 模块不可写");
        }

        /// <summary>
        /// 解析当前 profile 的 <see cref="CombatConfig.FriendlyCamps"/>,缺失或为空时回退到 <c>[0]</c>。
        /// </summary>
        private HashSet<int> ResolveFriendlyCamps()
        {
            var cfg = GetCombatConfig();
            if (cfg == null || cfg.FriendlyCamps == null || cfg.FriendlyCamps.Count == 0)
            {
                // 配置缺失时不强行兜底,返回空集 — 这与 schema 默认 [0] 行为不同,
                // 但只在 ConfigStore 完全不可用时触发,极少发生。退化为空集 = 没有友方,
                // 让 heal-all 等 op 不误伤敌方,符合"宁缺毋滥"原则。
                return cfg == null ? new HashSet<int>() : new HashSet<int>(cfg.FriendlyCamps ?? new List<int>());
            }
            return new HashSet<int>(cfg.FriendlyCamps);
        }

        /// <summary>
        /// Role 是否属于友方:读 <c>m_camp</c> 字段并查白名单。字段缺失返回 false(保守视为敌方)。
        /// </summary>
        private bool IsFriendlyRole(object role, HashSet<int> friendlyCamps)
        {
            if (role == null) return false;
            if (friendlyCamps == null || friendlyCamps.Count == 0) return false;
            // m_camp 在游戏内是 CampType 枚举的底层 int,Bridge.ReadField<int> 通过 CastOrDefault
            // 自动把 enum 拆为 int。字段缺失时返回 0,默认 0 ∈ FriendlyCamps([0]) 会误判;
            // 这里额外用 ResolveField 探一次,字段不存在则保守视为敌方。
            var fi = Ctx?.Bridge?.Cache?.ResolveField(role.GetType(), RoleCampFieldName);
            if (fi == null) return false;
            int camp = Ctx.Bridge.ReadField<int>(role, RoleCampFieldName);
            return friendlyCamps.Contains(camp);
        }

        /// <summary>
        /// 在 <paramref name="roles"/> 中查找 m_id 等于 <paramref name="roleId"/> 的第一个 Role。
        /// 候选字段名按 <see cref="RoleIdFieldCandidates"/> 顺序探测。
        /// </summary>
        private object FindRoleById(IList<object> roles, int roleId)
        {
            if (roles == null) return null;
            for (int i = 0; i < roles.Count; i++)
            {
                var role = roles[i];
                if (role == null) continue;
                for (int k = 0; k < RoleIdFieldCandidates.Length; k++)
                {
                    var fi = Ctx?.Bridge?.Cache?.ResolveField(role.GetType(), RoleIdFieldCandidates[k]);
                    if (fi == null) continue;
                    int id = Ctx.Bridge.ReadField<int>(role, RoleIdFieldCandidates[k]);
                    if (id == roleId) return role;
                    // 不要 break:某些 Role 可能仅 m_roleId 有效而 m_id 是 0,继续探测下一候选。
                }
            }
            return null;
        }

        /// <summary>取当前激活 profile 的 CombatConfig;ConfigStore / Profiles 不可用时返回 null。</summary>
        private CombatConfig GetCombatConfig()
        {
            var current = Ctx?.Config?.Current;
            if (current == null) return null;
            if (current.Profiles == null) return null;
            string activeName = string.IsNullOrEmpty(current.ActiveProfile)
                ? CheatConfig.DefaultProfileName
                : current.ActiveProfile;
            if (!current.Profiles.TryGetValue(activeName, out var profile) || profile == null)
            {
                return null;
            }
            if (profile.Modules == null) profile.Modules = new ModuleConfigs();
            if (profile.Modules.Combat == null) profile.Modules.Combat = new CombatConfig();
            return profile.Modules.Combat;
        }

        // ============================================================
        // toggle-* 通用 handler
        // ============================================================

        /// <summary>
        /// 通用 toggle 路由:写入指定 <see cref="CombatConfig"/> 字段并 <see cref="ConfigStore.MarkDirty"/>。
        /// 不直接触发 SaveData / Role 写入,真正的副作用由 <see cref="OnTick"/> 在 16ms 节奏中按位驱动。
        /// </summary>
        /// <param name="req">原始请求,需 args.enabled。</param>
        /// <param name="responseKey">响应中回显的 key 名(camelCase,与 schema 字段对齐)。</param>
        /// <param name="getter">读取当前值,目前未使用,保留供测试或诊断扩展。</param>
        /// <param name="setter">写入新值。</param>
        private CheatResponse HandleToggle(
            CheatRequest req,
            string responseKey,
            Func<CombatConfig, bool> getter,
            Action<CombatConfig, bool> setter)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetCombatConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            bool enabled = req.GetBool("enabled");
            setter(cfg, enabled);
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { responseKey, enabled },
            });
        }

        // ============================================================
        // op: set-crit-rate / set-eva-rate (UI 滑条 → CombatConfig.CritRate/EvaRate)
        // ============================================================

        /// <summary>
        /// 写入 <see cref="CombatConfig.CritRate"/> 或 <see cref="CombatConfig.EvaRate"/>。
        /// 真正的"按 rate 写 m_tmpCrt/m_tmpEva"在 OnTick 内完成（仅当对应 Guaranteed* 关闭时）。
        /// </summary>
        private CheatResponse HandleSetRate(CheatRequest req, bool isCrit)
        {
            if (req?.Args == null || !req.Args.ContainsKey("value"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 value 参数");
            }
            var cfg = GetCombatConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            float v = (float)req.GetDouble("value");
            float clamped = ClampRate(v);
            if (isCrit) cfg.CritRate = clamped;
            else cfg.EvaRate = clamped;
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { isCrit ? "critRate" : "evaRate", (double)clamped },
                { "clamped", Math.Abs(clamped - v) > float.Epsilon },
            });
        }

        /// <summary>把外部传入的 rate 钳制到 [0, 1]。</summary>
        internal static float ClampRate(float v)
        {
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            return v;
        }

        // ============================================================
        // op: get-state (UI read-back)
        // ============================================================

        /// <summary>
        /// 返回 CombatConfig 全字段，供 Web UI 启动 / Profile 切换时回填面板。
        /// 不带 SaveData 实时数据 —— combat 模块在战斗外不读 Role 列表。
        /// </summary>
        private CheatResponse HandleGetState()
        {
            var cfg = GetCombatConfig() ?? new CombatConfig();
            var camps = new List<object>();
            if (cfg.FriendlyCamps != null)
            {
                foreach (var c in cfg.FriendlyCamps) camps.Add((long)c);
            }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "config", new Dictionary<string, object>
                    {
                        { "playerInvincible", cfg.PlayerInvincible },
                        { "enemyOneShot", cfg.EnemyOneShot },
                        { "infiniteMp", cfg.InfiniteMp },
                        { "noCooldown", cfg.NoCooldown },
                        { "infiniteMove", cfg.InfiniteMove },
                        { "guaranteedCrit", cfg.GuaranteedCrit },
                        { "guaranteedEva", cfg.GuaranteedEva },
                        { "critRate", (double)cfg.CritRate },
                        { "evaRate", (double)cfg.EvaRate },
                        { "noActionCost", cfg.NoActionCost },
                        { "showCombatLog", cfg.ShowCombatLog },
                        { "immuneAllDebuff", cfg.ImmuneAllDebuff },
                        { "friendlyCamps", camps },
                    }
                },
            });
        }

        // ============================================================
        // 候选字段名探测 / 缓存
        // ============================================================

        /// <summary>
        /// 在 <paramref name="role"/> 的类型上按 <paramref name="candidates"/> 顺序探测可用字段名,
        /// 并缓存结果,后续 tick 直接用真实名。<paramref name="cacheKey"/> 用于跨 Role 共享缓存
        /// (假定同一 Role 类型在战斗内不会变化)。
        /// </summary>
        /// <returns>真实字段名;全部缺失返回 null,且首次失败时记一行日志,后续 tick 静默跳过。</returns>
        private string ResolveFieldName(object role, string cacheKey, string[] candidates)
        {
            if (role == null) return null;
            if (_resolvedFieldCache.TryGetValue(cacheKey, out var cached))
            {
                // null 也是一种已知结果(代表全部候选缺失)。
                return cached;
            }
            var type = role.GetType();
            var cache = Ctx?.Bridge?.Cache;
            if (cache == null) return null;

            for (int i = 0; i < candidates.Length; i++)
            {
                var fi = cache.ResolveField(type, candidates[i]);
                if (fi != null)
                {
                    _resolvedFieldCache[cacheKey] = candidates[i];
                    return candidates[i];
                }
            }

            _resolvedFieldCache[cacheKey] = null;
            if (_fieldMissingLogged.Add(cacheKey))
            {
                Ctx?.Log?.Warning(ModuleId + " 字段缺失:" + cacheKey + " 候选 [" +
                                  string.Join(",", candidates) + "] 全部不存在,该开关在当前游戏版本不可用");
            }
            return null;
        }

        // ============================================================
        // Apply* 方法:Tick 内按开关位逐个执行,每个独立 try/catch
        // ============================================================

        /// <summary>R15.1:友方 m_curHp = m_maxHp。已 ≥ max 的不写,避免触发血量变化事件。</summary>
        private void ApplyPlayerInvincible(IList<object> roles, HashSet<int> friendlyCamps)
        {
            for (int i = 0; i < roles.Count; i++)
            {
                var role = roles[i];
                if (role == null || !IsFriendlyRole(role, friendlyCamps)) continue;
                try
                {
                    float maxHp = Ctx.Bridge.ReadField<float>(role, RoleMaxHpFieldName);
                    if (maxHp <= 0f) continue;
                    float curHp = Ctx.Bridge.ReadField<float>(role, RoleCurHpFieldName);
                    if (curHp < maxHp)
                    {
                        Ctx.Bridge.WriteFieldSync(role, RoleCurHpFieldName, maxHp);
                    }
                }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".ApplyPlayerInvincible", ex); }
            }
        }

        /// <summary>R15.3:友方 m_curMp = m_maxMp。</summary>
        private void ApplyInfiniteMp(IList<object> roles, HashSet<int> friendlyCamps)
        {
            for (int i = 0; i < roles.Count; i++)
            {
                var role = roles[i];
                if (role == null || !IsFriendlyRole(role, friendlyCamps)) continue;
                try
                {
                    float maxMp = Ctx.Bridge.ReadField<float>(role, RoleMaxMpFieldName);
                    if (maxMp <= 0f) continue;
                    float curMp = Ctx.Bridge.ReadField<float>(role, RoleCurMpFieldName);
                    if (curMp < maxMp)
                    {
                        Ctx.Bridge.WriteFieldSync(role, RoleCurMpFieldName, maxMp);
                    }
                }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".ApplyInfiniteMp", ex); }
            }
        }

        /// <summary>
        /// R15.4:友方 m_skillCdDic 所有 value 设为 0。优先走字典路径(IDictionary),
        /// 失败回退到遍历 m_actives / m_passives 的 m_curCD 字段。
        /// </summary>
        private void ApplyNoCooldown(IList<object> roles, HashSet<int> friendlyCamps)
        {
            for (int i = 0; i < roles.Count; i++)
            {
                var role = roles[i];
                if (role == null || !IsFriendlyRole(role, friendlyCamps)) continue;
                try
                {
                    if (TryClearSkillCdDic(role)) continue;
                    // 字典路径失效时尝试列表路径(R15.4 设计文档原文用 m_actives/m_passives 的 m_curCD)。
                    TryClearSkillListCd(role, RoleActivesFieldCandidates, "actives");
                    TryClearSkillListCd(role, RolePassivesFieldCandidates, "passives");
                }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".ApplyNoCooldown", ex); }
            }
        }

        private bool TryClearSkillCdDic(object role)
        {
            var fieldName = ResolveFieldName(role, "skillCdDic", RoleSkillCdDicFieldCandidates);
            if (fieldName == null) return false;
            var dic = Ctx.Bridge.ReadField<IDictionary>(role, fieldName);
            if (dic == null) return false;
            // 拷贝 keys 防止迭代中修改值集合(理论上修改 value 不影响 keys 集合,但 IDictionary
            // 的具体实现可能内部触发 ICollection 重新计数,保险起见拷一份)。
            var keys = new object[dic.Count];
            int k = 0;
            foreach (var key in dic.Keys)
            {
                if (k >= keys.Length) break;
                keys[k++] = key;
            }
            for (int i = 0; i < k; i++)
            {
                try { dic[keys[i]] = 0; }
                catch
                {
                    // 字典 value 类型不是 int (可能是 float/SkillInfo),回退到尝试 SkillInfo.m_curCD。
                    var cur = dic[keys[i]];
                    if (cur != null) TryClearSingleSkillCd(cur);
                }
            }
            return true;
        }

        private void TryClearSkillListCd(object role, string[] listFieldCandidates, string listKey)
        {
            var fieldName = ResolveFieldName(role, "skillList:" + listKey, listFieldCandidates);
            if (fieldName == null) return;
            var list = Ctx.Bridge.ReadField<IEnumerable>(role, fieldName);
            if (list == null) return;
            foreach (var skill in list)
            {
                if (skill == null) continue;
                TryClearSingleSkillCd(skill);
            }
        }

        private void TryClearSingleSkillCd(object skill)
        {
            var fieldName = ResolveFieldName(skill, "skill.curCd", SkillCurCdFieldCandidates);
            if (fieldName == null) return;
            try { Ctx.Bridge.WriteFieldSync(skill, fieldName, 0); }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".TryClearSingleSkillCd", ex); }
        }

        /// <summary>R15.5:友方 m_leftMove = m_maxMove(候选字段名按 RoleMoveLeftFieldCandidates)。</summary>
        private void ApplyInfiniteMove(IList<object> roles, HashSet<int> friendlyCamps)
        {
            for (int i = 0; i < roles.Count; i++)
            {
                var role = roles[i];
                if (role == null || !IsFriendlyRole(role, friendlyCamps)) continue;
                try
                {
                    var leftField = ResolveFieldName(role, "moveLeft", RoleMoveLeftFieldCandidates);
                    var maxField = ResolveFieldName(role, "moveMax", RoleMoveMaxFieldCandidates);
                    if (leftField == null || maxField == null) continue;
                    int max = Ctx.Bridge.ReadField<int>(role, maxField);
                    if (max <= 0) continue;
                    int left = Ctx.Bridge.ReadField<int>(role, leftField);
                    if (left < max)
                    {
                        Ctx.Bridge.WriteFieldSync(role, leftField, max);
                    }
                }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".ApplyInfiniteMove", ex); }
            }
        }

        /// <summary>R15.6:友方 m_tmpCrt = 1.0。</summary>
        private void ApplyGuaranteedCrit(IList<object> roles, HashSet<int> friendlyCamps)
        {
            ApplyRateField(roles, friendlyCamps, "critRate", RoleCritRateFieldCandidates,
                GuaranteedRateValue, "ApplyGuaranteedCrit");
        }

        /// <summary>R15.7:友方 m_tmpEva = 1.0。</summary>
        private void ApplyGuaranteedEva(IList<object> roles, HashSet<int> friendlyCamps)
        {
            ApplyRateField(roles, friendlyCamps, "evaRate", RoleEvaRateFieldCandidates,
                GuaranteedRateValue, "ApplyGuaranteedEva");
        }

        /// <summary>
        /// 写自定义 crit/eva 倍率：与 GuaranteedCrit/Eva 互补。
        /// 当 GuaranteedCrit=true 时优先走 1.0 路径；GuaranteedCrit=false 但 CritRate>0
        /// 时走"按 CritRate 写入 m_tmpCrt"的路径，让 UI 上的"暴击触发率滑条"也能生效。
        /// </summary>
        private void ApplyCritRate(IList<object> roles, HashSet<int> friendlyCamps, float rate)
        {
            ApplyRateField(roles, friendlyCamps, "critRate", RoleCritRateFieldCandidates, rate,
                "ApplyCritRate");
        }

        private void ApplyEvaRate(IList<object> roles, HashSet<int> friendlyCamps, float rate)
        {
            ApplyRateField(roles, friendlyCamps, "evaRate", RoleEvaRateFieldCandidates, rate,
                "ApplyEvaRate");
        }

        private void ApplyRateField(
            IList<object> roles,
            HashSet<int> friendlyCamps,
            string cacheKey,
            string[] candidates,
            float targetValue,
            string logTag)
        {
            for (int i = 0; i < roles.Count; i++)
            {
                var role = roles[i];
                if (role == null || !IsFriendlyRole(role, friendlyCamps)) continue;
                try
                {
                    var fieldName = ResolveFieldName(role, cacheKey, candidates);
                    if (fieldName == null) continue;
                    Ctx.Bridge.WriteFieldSync(role, fieldName, targetValue);
                }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + "." + logTag, ex); }
            }
        }

        /// <summary>
        /// R17.6:actionRole 的 m_actionPoint = m_actionPointMax。
        /// 仅作用于"当前正在行动的 Role"(无论敌我都阻止其行动消耗,通常 actionRole 在我方回合时是友方,
        /// 在敌方回合时是敌方;NoActionCost 主要是给我方使用,但配置已通过 toggle 开关守门)。
        /// </summary>
        private void ApplyNoActionCost(object actionRole)
        {
            if (actionRole == null) return;
            try
            {
                var apField = ResolveFieldName(actionRole, "actionPoint", RoleActionPointFieldCandidates);
                var apMaxField = ResolveFieldName(actionRole, "actionPointMax", RoleActionPointMaxFieldCandidates);
                if (apField == null || apMaxField == null) return;
                int max = Ctx.Bridge.ReadField<int>(actionRole, apMaxField);
                if (max <= 0) return;
                int cur = Ctx.Bridge.ReadField<int>(actionRole, apField);
                if (cur < max)
                {
                    Ctx.Bridge.WriteFieldSync(actionRole, apField, max);
                }
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".ApplyNoActionCost", ex); }
        }

        /// <summary>
        /// R15.2 EnemyOneShot 状态机:监听 actionRole 引用变化。
        /// <list type="bullet">
        /// <item><description>新 actionRole 是<b>友方</b> + 开关打开 → 缓存其 <c>m_damage</c> 原值并写 999999,
        ///     让我方此次行动一击秒杀敌方(R15.2 / design.md §M15)。</description></item>
        /// <item><description>actionRole 切换 / 离场 / 开关关闭 → 把缓存原值回写到上一帧的 actionRole。</description></item>
        /// </list>
        /// 用引用比较(<see cref="object.ReferenceEquals"/>)而非 Equals,避免误把"同 id 不同实例"当成同一 Role。
        /// </summary>
        private void ApplyEnemyOneShot(bool enabled, object actionRole, HashSet<int> friendlyCamps)
        {
            // 引用相同:同一 Role 行动持续中,什么都不做(已写过 999999 不重复写)。
            if (ReferenceEquals(actionRole, _lastActionRole))
            {
                // 但开关刚被关闭时需要立刻还原。
                if (!enabled) RestoreEnemyOriginalDamage();
                return;
            }

            // actionRole 变了:先把上一帧的临时伤害还原。
            RestoreEnemyOriginalDamage();
            _lastActionRole = actionRole;

            if (!enabled || actionRole == null) return;
            // R15.2:仅对友方 actionRole 写入临时伤害,让我方此次行动一击秒杀敌方。
            // 敌方行动期不需要也不应该改 m_damage(那会反过来让敌人秒杀玩家)。
            if (!IsFriendlyRole(actionRole, friendlyCamps)) return;

            try
            {
                var damageField = ResolveFieldName(actionRole, "damage", RoleDamageFieldCandidates);
                if (damageField == null) return;
                _enemyOriginalDamage = Ctx.Bridge.ReadField<float>(actionRole, damageField);
                _enemyOriginalDamageField = damageField;
                _enemyOriginalDamageCaptured = true;
                Ctx.Bridge.WriteFieldSync(actionRole, damageField, EnemyOneShotDamageValue);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".ApplyEnemyOneShot.capture", ex);
                _enemyOriginalDamageCaptured = false;
                _enemyOriginalDamageField = null;
            }
        }

        /// <summary>
        /// 把 <see cref="_enemyOriginalDamage"/> 回写到 <see cref="_lastActionRole"/>(若已捕获);
        /// 写完后清状态。<see cref="OnRevert"/> 与 ApplyEnemyOneShot 共用同一回滚逻辑。
        /// </summary>
        private void RestoreEnemyOriginalDamage()
        {
            if (!_enemyOriginalDamageCaptured) return;
            var role = _lastActionRole;
            var fieldName = _enemyOriginalDamageField;
            _enemyOriginalDamageCaptured = false;
            _enemyOriginalDamageField = null;
            if (role == null || string.IsNullOrEmpty(fieldName)) return;
            try
            {
                Ctx.Bridge.WriteFieldSync(role, fieldName, _enemyOriginalDamage);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".RestoreEnemyOriginalDamage", ex);
            }
        }

        // ============================================================
        // 11.2 实时数据帧推送(combat-tick)
        // ============================================================

        /// <summary>
        /// 每 <see cref="CombatTickPushIntervalMs"/> ms 推送一帧 <c>combat-tick</c>。
        /// payload 字段:actionRoleId / turn / roles[] / truncated。
        /// 单帧最多 <see cref="CombatTickMaxRoles"/> 个 Role,超过则保留前 N + truncated=true。
        /// </summary>
        private void MaybePushCombatTick(
            long nowMs,
            FightProxy fight,
            object actionRole,
            IList<object> roles,
            HashSet<int> friendlyCamps)
        {
            if (Ctx?.Events == null) return;
            if (_lastCombatTickMs != long.MinValue && nowMs - _lastCombatTickMs < CombatTickPushIntervalMs)
            {
                return;
            }

            // 不论 roles == null 还是 roles 为空都推一帧——UI 据此知道战斗仍在进行。
            int actionRoleId = ReadRoleId(actionRole);
            int turn = 0;
            try { turn = fight?.Turn ?? 0; } catch { turn = 0; }

            var rolesPayload = new List<object>();
            bool truncated = false;
            if (roles != null)
            {
                int total = roles.Count;
                int take = total > CombatTickMaxRoles ? CombatTickMaxRoles : total;
                truncated = total > CombatTickMaxRoles;
                for (int i = 0; i < take; i++)
                {
                    var role = roles[i];
                    if (role == null) continue;
                    rolesPayload.Add(BuildRoleSnapshot(role, friendlyCamps));
                }
            }

            var payload = new Dictionary<string, object>(4)
            {
                { "actionRoleId", (long)actionRoleId },
                { "turn", (long)turn },
                { "roles", rolesPayload },
                { "truncated", truncated },
            };

            // CheatEventStream.Push 自身也带 200ms 节流(默认表),这里再做一道本地闸门
            // 是为了避免每帧都构造 payload 字典 —— 哪怕 Push 后端会丢,序列化成本仍然可见。
            if (Ctx.Events.Push(CheatEventStream.TopicCombatTick, payload, minIntervalMs: CombatTickPushIntervalMs))
            {
                _lastCombatTickMs = nowMs;
            }
            else
            {
                // Push 节流命中 / ring 满 → 也更新 _lastCombatTickMs 防止下一帧再次构造 payload,
                // 等到下一个完整 200ms 间隔再尝试。
                _lastCombatTickMs = nowMs;
            }
        }

        /// <summary>
        /// 构造单个 Role 的 combat-tick 子载荷:id / name / camp / curHp / maxHp / curMp / maxMp /
        /// buffCount / flags(字符串数组,按 Role 上的 m_dead / m_actionRole 等状态拼接)。
        /// </summary>
        private Dictionary<string, object> BuildRoleSnapshot(object role, HashSet<int> friendlyCamps)
        {
            int id = ReadRoleId(role);
            string name = ReadRoleName(role);
            string camp = ReadRoleCampName(role, friendlyCamps);

            float curHp = SafeReadFloat(role, RoleCurHpFieldName);
            float maxHp = SafeReadFloat(role, RoleMaxHpFieldName);
            float curMp = SafeReadFloat(role, RoleCurMpFieldName);
            float maxMp = SafeReadFloat(role, RoleMaxMpFieldName);

            int buffCount = ReadBuffCount(role);
            var flags = BuildRoleFlags(role);

            return new Dictionary<string, object>(9)
            {
                { "id", (long)id },
                { "name", name ?? string.Empty },
                { "camp", camp ?? string.Empty },
                { "curHp", (double)curHp },
                { "maxHp", (double)maxHp },
                { "curMp", (double)curMp },
                { "maxMp", (double)maxMp },
                { "buffCount", (long)buffCount },
                { "flags", flags },
            };
        }

        /// <summary>读 Role.id;候选字段 m_id / Id / m_roleId,任一可用即返回。</summary>
        private int ReadRoleId(object role)
        {
            if (role == null) return 0;
            for (int i = 0; i < RoleIdFieldCandidates.Length; i++)
            {
                var fi = Ctx?.Bridge?.Cache?.ResolveField(role.GetType(), RoleIdFieldCandidates[i]);
                if (fi == null) continue;
                int v = Ctx.Bridge.ReadField<int>(role, RoleIdFieldCandidates[i]);
                if (v != 0) return v;
            }
            return 0;
        }

        private string ReadRoleName(object role)
        {
            if (role == null) return string.Empty;
            var fieldName = ResolveFieldName(role, "roleName", RoleNameFieldCandidates);
            if (fieldName == null) return string.Empty;
            try
            {
                var fi = Ctx?.Bridge?.Cache?.ResolveField(role.GetType(), fieldName);
                if (fi == null) return string.Empty;
                var raw = fi.GetValue(role);
                return raw?.ToString() ?? string.Empty;
            }
            catch { return string.Empty; }
        }

        /// <summary>
        /// 读 Role 阵营。优先按 friendlyCamps 白名单匹配返回 "Friend",否则按 m_camp enum 名返回;
        /// 字段缺失返回空串。
        /// </summary>
        private string ReadRoleCampName(object role, HashSet<int> friendlyCamps)
        {
            if (role == null) return string.Empty;
            var fi = Ctx?.Bridge?.Cache?.ResolveField(role.GetType(), RoleCampFieldName);
            if (fi == null) return string.Empty;
            try
            {
                var raw = fi.GetValue(role);
                if (raw == null) return string.Empty;
                int campInt;
                if (raw is int iv) campInt = iv;
                else if (raw is Enum) campInt = Convert.ToInt32(raw, System.Globalization.CultureInfo.InvariantCulture);
                else campInt = Ctx.Bridge.ReadField<int>(role, RoleCampFieldName);

                if (friendlyCamps != null && friendlyCamps.Contains(campInt)) return "Friend";
                // 直接透传 enum 字面名(如 Enemy / Neutral)给 UI;非 enum 时返回 int 字符串。
                return raw is Enum ? raw.ToString() : campInt.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch { return string.Empty; }
        }

        private float SafeReadFloat(object instance, string fieldName)
        {
            if (instance == null) return 0f;
            var fi = Ctx?.Bridge?.Cache?.ResolveField(instance.GetType(), fieldName);
            if (fi == null) return 0f;
            return Ctx.Bridge.ReadField<float>(instance, fieldName);
        }

        /// <summary>
        /// 读 Role.m_buffs / m_buffList 的 Count;两者都缺失返回 0。
        /// </summary>
        private int ReadBuffCount(object role)
        {
            var buffs = ReadRoleBuffs(role);
            if (buffs == null) return 0;
            int count = 0;
            foreach (var _ in buffs) count++;
            return count;
        }

        /// <summary>
        /// 读取 Role 的 buff 集合,返回 IEnumerable;字段缺失或值为 null 返回 null。
        /// 候选字段名按 <see cref="RoleBuffsFieldCandidates"/> 顺序探测。
        /// </summary>
        private IEnumerable ReadRoleBuffs(object role)
        {
            if (role == null) return null;
            var fieldName = ResolveFieldName(role, "buffs", RoleBuffsFieldCandidates);
            if (fieldName == null) return null;
            try
            {
                var fi = Ctx?.Bridge?.Cache?.ResolveField(role.GetType(), fieldName);
                if (fi == null) return null;
                return fi.GetValue(role) as IEnumerable;
            }
            catch { return null; }
        }

        /// <summary>
        /// 把 Role 上常见的状态布尔字段拼成字符串数组。
        /// 仅返回为 true 的字段名;字段缺失视为 false。
        /// </summary>
        private List<object> BuildRoleFlags(object role)
        {
            var list = new List<object>();
            if (role == null) return list;
            // m_dead / m_actionRole 之外把 6 个控制字段也一并暴露给 UI(R16.5 用同一组字段)。
            string[] candidates =
            {
                "m_dead",
                "m_isDead",
                "m_chaos",
                "m_sleep",
                "m_dizziness",
                "m_silence",
                "m_seal",
                "m_moveBreak",
                "m_isStun",
                "m_isSilence",
                "m_isFear",
                "m_isFreeze",
                "m_isSleep",
                "m_isCharm",
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                var fi = Ctx?.Bridge?.Cache?.ResolveField(role.GetType(), candidates[i]);
                if (fi == null) continue;
                try
                {
                    var raw = fi.GetValue(role);
                    if (raw is bool b && b) list.Add(candidates[i]);
                }
                catch { /* 单字段读失败不影响其它 */ }
            }
            return list;
        }

        // ============================================================
        // 11.3 战斗日志(combat-log)
        // ============================================================

        /// <summary>
        /// ShowCombatLog 开启时,每帧 diff 每个 Role 的 m_buffs,把新增 / 移除的 buff
        /// 累积到 <see cref="_combatLogBuffer"/>;每 <see cref="CombatLogPushIntervalMs"/> ms
        /// 把 buffer 合批推到事件流。
        /// </summary>
        private void MaybePushCombatLog(long nowMs, CombatConfig cfg, IList<object> roles)
        {
            if (Ctx?.Events == null) return;
            if (cfg == null || !cfg.ShowCombatLog)
            {
                // 关闭时清掉残留快照与 buffer,避免下次开启把"几小时前的差集"复苏出来。
                if (_buffSnapshots.Count > 0) _buffSnapshots.Clear();
                if (_combatLogBuffer.Count > 0) _combatLogBuffer.Clear();
                return;
            }

            // ---- 1) diff 每个 Role 的 buff id 集合 ----
            if (roles != null)
            {
                // 用一个临时 set 记录"本帧仍在场的 Role 引用",离场 Role 的快照需要清理。
                var alive = new HashSet<object>();
                for (int i = 0; i < roles.Count; i++)
                {
                    var role = roles[i];
                    if (role == null) continue;
                    alive.Add(role);
                    DiffRoleBuffs(role);
                }
                // 清理离场 Role 的快照(战中调离、Dead 后被移出 m_roles 等)。
                if (_buffSnapshots.Count > alive.Count)
                {
                    var toRemove = new List<object>();
                    foreach (var key in _buffSnapshots.Keys)
                    {
                        if (!alive.Contains(key)) toRemove.Add(key);
                    }
                    for (int i = 0; i < toRemove.Count; i++) _buffSnapshots.Remove(toRemove[i]);
                }
            }

            // ---- 2) 50ms 合批推送 ----
            if (_combatLogBuffer.Count == 0) return;
            if (_lastCombatLogPushMs != long.MinValue &&
                nowMs - _lastCombatLogPushMs < CombatLogPushIntervalMs)
            {
                return;
            }

            var entries = new List<object>(_combatLogBuffer);
            _combatLogBuffer.Clear();
            _lastCombatLogPushMs = nowMs;

            var payload = new Dictionary<string, object>(1)
            {
                { "entries", entries },
            };
            // 用本地节流即可 → 把 minIntervalMs 设为负数强制不再走默认 50ms 节流闸门,
            // 否则两个层级的节流会偶发互相错位让消息延迟到 100ms。
            Ctx.Events.Push(CheatEventStream.TopicCombatLog, payload, minIntervalMs: -1);
        }

        /// <summary>
        /// 比较 <paramref name="role"/> 的 m_buffs 与上一帧快照,差集生成 buff-add / buff-remove 条目
        /// 写入 <see cref="_combatLogBuffer"/>;buffer 满则丢弃最旧的。
        /// </summary>
        private void DiffRoleBuffs(object role)
        {
            var current = new HashSet<int>();
            var buffs = ReadRoleBuffs(role);
            if (buffs != null)
            {
                foreach (var buff in buffs)
                {
                    if (buff == null) continue;
                    int id = ReadBuffId(buff);
                    if (id != 0) current.Add(id);
                }
            }

            HashSet<int> previous;
            if (!_buffSnapshots.TryGetValue(role, out previous))
            {
                // 首次见到该 Role:记录基线但不产生 add 日志(避免战斗刚开场把所有初始 buff 全 spam 进 log)。
                _buffSnapshots[role] = current;
                return;
            }

            int roleId = ReadRoleId(role);
            // 新增 buff
            foreach (var id in current)
            {
                if (previous.Contains(id)) continue;
                AppendCombatLogEntry("buff-add", roleId, id);
            }
            // 移除 buff
            foreach (var id in previous)
            {
                if (current.Contains(id)) continue;
                AppendCombatLogEntry("buff-remove", roleId, id);
            }
            _buffSnapshots[role] = current;
        }

        private void AppendCombatLogEntry(string type, int roleId, int buffId)
        {
            if (_combatLogBuffer.Count >= CombatLogBufferLimit)
            {
                // 满了:丢最旧的一条,保证 buffer 始终容纳最新 200 条。
                _combatLogBuffer.RemoveAt(0);
            }
            _combatLogBuffer.Add(new Dictionary<string, object>(3)
            {
                { "type", type },
                { "roleId", (long)roleId },
                { "buffId", (long)buffId },
            });
        }

        /// <summary>读 BuffInfo.id;候选字段 m_id / Id / m_buffId。任一可用即返回。</summary>
        private int ReadBuffId(object buff)
        {
            if (buff == null) return 0;
            for (int i = 0; i < BuffIdFieldCandidates.Length; i++)
            {
                var fi = Ctx?.Bridge?.Cache?.ResolveField(buff.GetType(), BuffIdFieldCandidates[i]);
                if (fi == null) continue;
                int v = Ctx.Bridge.ReadField<int>(buff, BuffIdFieldCandidates[i]);
                if (v != 0) return v;
            }
            return 0;
        }
    }
}
