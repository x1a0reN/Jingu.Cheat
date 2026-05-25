using System;
using System.Collections;
using System.Collections.Generic;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// 游戏 <c>Fight.GamePlay</c> 单例的反射代理。详见 design.md §M15 Combat_Module。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>作用</b>:为 <c>CombatModule</c> 与 <c>SessionDetector</c> 提供"战斗状态机"
    /// 的统一访问入口,把"取单例 / 读 actionRole / 调用 InstantWin / Restart 等"集中到
    /// 一个反射代理里,各调用方不再需要重复写 ResolveType + Singletons.GetInstance。
    /// </para>
    /// <para>
    /// <b>候选名顺序探测</b>:游戏在不同版本之间会让方法名漂移
    /// (<c>InstantWin</c> vs <c>Win</c>;<c>Cancle</c> vs <c>Cancel</c>;
    /// <c>m_actionRole</c> vs <c>ActionRole</c>),本类对每个语义封装一个候选名数组,
    /// 反射调用前按顺序探测并使用第一个解析成功的候选,避免上层为每种漂移写 try/catch。
    /// </para>
    /// <para>
    /// <b>类型按名延迟解析 + 永久短路</b>:与 <see cref="UIManagerProxy"/> /
    /// <see cref="SaveManagerWrapper"/> 同款套路 —— 首次访问时通过
    /// <see cref="ReflectionCache.ResolveType"/> 解析 <c>Fight.GamePlay</c> 类型,
    /// 失败结果缓存,后续直接 O(1) 短路返回 null,避免 Boot 阶段反射风暴。
    /// 类型名按 <see cref="DefaultGamePlayTypeNameCandidates"/> 顺序探测,首个命中即定型。
    /// </para>
    /// <para>
    /// <b>失败全静默</b>:类型缺失 / 单例未就绪 / 方法缺失 / 反射调用抛异常,
    /// 全部降级为 <see langword="false"/> 或 <see langword="null"/>,保持与
    /// <see cref="SaveManagerWrapper"/> 在 SaveData=null 时一致的"非战斗状态静默"语义。
    /// </para>
    /// <para>
    /// <b>异步派发</b>:所有写操作(InvokeWin / InvokeLose / Restart / Cancel /
    /// MoveActionRole / SkipCurrentAction)都通过 <see cref="GameBridge.Invoke"/> 异步派发到
    /// 主线程,自动经过 <c>BusyThreshold</c> 队列保护(R24.8)。读操作(IsActive / Turn /
    /// ActionRole / Roles / TryReadActionRole / TryReadAllRoles)走同步反射读,可在任意线程调用。
    /// </para>
    /// </remarks>
    public class FightProxy
    {
        // ---- 候选类型名 ---------------------------------------------------

        /// <summary>
        /// <c>Fight.GamePlay</c> 单例类型全名候选,按顺序探测。
        /// 第一项是 design.md 内的标准命名,第二项兜底无命名空间版本。
        /// </summary>
        public static readonly string[] DefaultGamePlayTypeNameCandidates = new[]
        {
            "Fight.GamePlay",
            "GamePlay",
        };

        // ---- 候选成员名 ---------------------------------------------------

        /// <summary><c>Fight.GamePlay.m_actionRole</c> 的候选字段 / 属性名。</summary>
        public static readonly string[] ActionRoleFieldCandidates = new[]
        {
            "m_actionRole",
            "ActionRole",
        };

        /// <summary>战斗中所有 Role 集合的候选字段名。</summary>
        public static readonly string[] AllRolesFieldCandidates = new[]
        {
            "m_roles",
            "m_allRoles",
            "m_allRoleList",
            "Roles",
        };

        /// <summary>当前回合数候选字段名。</summary>
        public static readonly string[] TurnFieldCandidates = new[]
        {
            "m_turn",
            "m_curTurn",
            "Turn",
        };

        /// <summary>"一键胜利"候选方法名(R17.1)。</summary>
        public static readonly string[] InvokeWinMethodCandidates = new[]
        {
            "InstantWin",
            "Win",
            "FightWin",
        };

        /// <summary>"一键失败"候选方法名(R17.2)。</summary>
        public static readonly string[] InvokeLoseMethodCandidates = new[]
        {
            "InstantLose",
            "Lose",
            "FightFail",
        };

        /// <summary>"重新开始"候选方法名(R17.4)。</summary>
        public static readonly string[] InvokeRestartMethodCandidates = new[]
        {
            "Restart",
            "Reset",
        };

        /// <summary>"取消当前操作"候选方法名(R17.5)。</summary>
        /// <remarks>注意 <c>Cancle</c> 是游戏内 typo,优先探测原拼写以兼容当前版本,再退到 <c>Cancel</c>。</remarks>
        public static readonly string[] InvokeCancelMethodCandidates = new[]
        {
            "Cancle",
            "Cancel",
            "Quit",
        };

        /// <summary>actionRole 上的"移动到指定坐标"候选方法名(R15.x)。</summary>
        public static readonly string[] MoveRoleMethodCandidates = new[]
        {
            "MoveTo",
            "Move",
        };

        /// <summary>actionRole 上的"跳过当前行动"候选方法名(R17.3)。</summary>
        public static readonly string[] SkipActionMethodCandidates = new[]
        {
            "SkipAction",
            "Skip",
            "SkipTurn",
            "EndAction",
        };

        // ---- 依赖 ---------------------------------------------------------

        private readonly GameBridge _bridge;
        private readonly Bootstrap.TaggedLogger _log;
        private readonly string[] _typeNameCandidates;

        // 类型缓存:null + resolved=true 表示"已确认缺失"
        private Type _gamePlayType;
        private bool _gamePlayTypeResolved;
        private readonly object _typeSync = new object();

        // ---- 构造 ---------------------------------------------------------

        /// <summary>
        /// 测试 stub 构造:不持有 <see cref="GameBridge"/>,所有反射 API 均返回 false / null。
        /// </summary>
        public FightProxy() { }

        /// <summary>生产构造:使用游戏内默认类型名候选(<c>Fight.GamePlay</c> / <c>GamePlay</c>)。</summary>
        public FightProxy(GameBridge bridge, Bootstrap.TaggedLogger log = null)
            : this(bridge, DefaultGamePlayTypeNameCandidates, log)
        {
        }

        /// <summary>
        /// 测试 / 主控装配用构造:注入自定义类型名候选。允许在没有 <c>Assembly-CSharp.dll</c>
        /// 的 xUnit 环境中把 fake 单例类型挂进来跑通整套链路。
        /// </summary>
        internal FightProxy(GameBridge bridge, string[] typeNameCandidates, Bootstrap.TaggedLogger log = null)
        {
            _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _typeNameCandidates =
                typeNameCandidates != null && typeNameCandidates.Length > 0
                    ? typeNameCandidates
                    : DefaultGamePlayTypeNameCandidates;
            _log = log;
        }

        // ============================================================
        // 高层属性(全部 virtual,容忍 null,失败静默返回默认值)
        // ============================================================

        /// <summary>
        /// 战斗是否处于"行动中"状态。等价于"单例存在 &amp;&amp; <c>m_actionRole != null</c>"。
        /// 用于 <c>SessionDetector</c> 判定 Combat 状态(design.md §1)。
        /// </summary>
        public virtual bool IsActive
        {
            get
            {
                if (_bridge == null) return false;
                var gp = ResolveGamePlayInstance();
                if (gp == null) return false;
                return TryReadFirstField(gp, ActionRoleFieldCandidates, out object _);
            }
        }

        /// <summary>
        /// 当前行动 Role(<c>m_actionRole</c>)。单例未就绪 / 字段缺失返回 null。
        /// </summary>
        public virtual object ActionRole
        {
            get
            {
                TryReadActionRole(out object role);
                return role;
            }
        }

        /// <summary>
        /// 战斗中全部 Role 列表(候选字段 <c>m_roles</c> / <c>m_allRoles</c>)。
        /// 字段缺失或单例未就绪返回 null。
        /// </summary>
        /// <remarks>
        /// 返回 <see cref="IEnumerable"/> 而非具体 List 类型:游戏内可能用
        /// <c>List&lt;Role&gt;</c> / <c>Role[]</c> / <c>HashSet&lt;Role&gt;</c> 中任意一种,
        /// 调用方按 <see cref="IEnumerable"/> 遍历即可。<see cref="TryReadAllRoles"/> 提供物化为
        /// <see cref="IList{T}"/> 的便利方法。
        /// </remarks>
        public virtual IEnumerable Roles
        {
            get
            {
                if (_bridge == null) return null;
                var gp = ResolveGamePlayInstance();
                if (gp == null) return null;
                if (!TryReadFirstField(gp, AllRolesFieldCandidates, out object raw)) return null;
                return raw as IEnumerable;
            }
        }

        /// <summary>
        /// 当前回合数(候选字段 <c>m_turn</c> / <c>m_curTurn</c>)。
        /// 字段缺失 / 单例未就绪 / 类型不匹配时返回 0。
        /// </summary>
        public virtual int Turn
        {
            get
            {
                if (_bridge == null) return 0;
                var gp = ResolveGamePlayInstance();
                if (gp == null) return 0;
                for (int i = 0; i < TurnFieldCandidates.Length; i++)
                {
                    var fi = _bridge.Cache.ResolveField(gp.GetType(), TurnFieldCandidates[i]);
                    if (fi == null) continue;
                    try
                    {
                        var raw = fi.GetValue(gp);
                        if (raw is int iv) return iv;
                        if (raw is long lv) return (int)lv;
                        if (raw is short sv) return sv;
                    }
                    catch (Exception ex)
                    {
                        _log?.Exception("FightProxy.Turn read " + TurnFieldCandidates[i], ex);
                    }
                }
                return 0;
            }
        }

        // ============================================================
        // 读 API
        // ============================================================

        /// <summary>
        /// 读取当前 actionRole。返回 <see langword="false"/> 表示单例未就绪 / 字段全缺失 /
        /// 字段值为 null,此时 <paramref name="actionRole"/> = null。
        /// </summary>
        public virtual bool TryReadActionRole(out object actionRole)
        {
            actionRole = null;
            if (_bridge == null) return false;
            var gp = ResolveGamePlayInstance();
            if (gp == null) return false;
            return TryReadFirstField(gp, ActionRoleFieldCandidates, out actionRole);
        }

        /// <summary>
        /// 读取战斗中全部 Role,物化为 <see cref="IList{T}"/>(<c>object</c>) 便于上层批处理。
        /// 返回 <see langword="false"/> 表示单例未就绪 / 字段全缺失,此时 <paramref name="roles"/> = null。
        /// </summary>
        /// <remarks>
        /// 即使原字段是 <c>List&lt;Role&gt;</c>(实现了 <see cref="IList{T}"/>&lt;Role&gt;),
        /// 也无法直接强转为 <see cref="IList{T}"/>&lt;<see cref="object"/>&gt; ——
        /// 这里物化为 <see cref="List{T}"/>&lt;<see cref="object"/>&gt; 拷贝,避免协变问题。
        /// 拷贝代价对一场 ≤ 64 个 Role 的战斗可忽略。
        /// </remarks>
        public virtual bool TryReadAllRoles(out IList<object> roles)
        {
            roles = null;
            var enumerable = Roles;
            if (enumerable == null) return false;
            var list = new List<object>();
            try
            {
                foreach (var item in enumerable)
                {
                    list.Add(item);
                }
            }
            catch (Exception ex)
            {
                _log?.Exception("FightProxy.TryReadAllRoles enumerate", ex);
                return false;
            }
            roles = list;
            return true;
        }

        // ============================================================
        // 写 API(全部异步派发到主线程)
        // ============================================================

        /// <summary>
        /// 调 <c>Fight.GamePlay.InstantWin / Win / FightWin</c> 中第一个可用的方法。
        /// 单例未就绪 / 候选全缺失时静默跳过。
        /// </summary>
        public virtual void InvokeWin() => InvokeFirstAvailable(InvokeWinMethodCandidates);

        /// <summary>
        /// 调 <c>Fight.GamePlay.InstantLose / Lose / FightFail</c> 中第一个可用的方法。
        /// 单例未就绪 / 候选全缺失时静默跳过。
        /// </summary>
        public virtual void InvokeLose() => InvokeFirstAvailable(InvokeLoseMethodCandidates);

        /// <summary>
        /// 调 <c>Fight.GamePlay.Restart / Reset</c> 中第一个可用的方法。
        /// 单例未就绪 / 候选全缺失时静默跳过。
        /// </summary>
        public virtual void InvokeRestart() => InvokeFirstAvailable(InvokeRestartMethodCandidates);

        /// <summary>
        /// 调 <c>Fight.GamePlay.Cancle / Cancel / Quit</c> 中第一个可用的方法。
        /// 单例未就绪 / 候选全缺失时静默跳过。
        /// </summary>
        public virtual void InvokeCancel() => InvokeFirstAvailable(InvokeCancelMethodCandidates);

        /// <summary>
        /// 让当前 actionRole 移动到指定坐标。优先探测 <c>MoveTo(int, int)</c>,
        /// 失败回退到 <c>Move(int, int)</c>。actionRole / 候选全缺失时静默跳过。
        /// </summary>
        /// <remarks>
        /// 部分版本 <c>Move</c> 接收 <c>Vector2Int</c> 而非两个 int,反射层
        /// (<see cref="GameBridge.Invoke"/>)按 arity 回退会优先匹配 (int, int) 重载;
        /// 若整型重载缺失而仅有 <c>Vector2Int</c> 重载,则当前实现会静默 no-op。后续
        /// 段次若需要支持向量重载,可在此处用 <see cref="GameBridge.ConvertIfNeeded"/> 装箱。
        /// </remarks>
        public virtual void MoveActionRole(int x, int y)
        {
            if (_bridge == null) return;
            if (!TryReadActionRole(out object actionRole) || actionRole == null) return;
            InvokeFirstAvailable(actionRole, MoveRoleMethodCandidates, x, y);
        }

        /// <summary>
        /// 让当前 actionRole 跳过本次行动(R17.3)。优先 <c>SkipAction</c>,
        /// 回退 <c>Skip</c> / <c>SkipTurn</c> / <c>EndAction</c>。
        /// actionRole / 候选全缺失时静默跳过。
        /// </summary>
        public virtual void SkipCurrentAction()
        {
            if (_bridge == null) return;
            if (!TryReadActionRole(out object actionRole) || actionRole == null) return;
            InvokeFirstAvailable(actionRole, SkipActionMethodCandidates);
        }

        // ============================================================
        // 私有辅助
        // ============================================================

        /// <summary>解析 <c>Fight.GamePlay</c> 单例实例。类型缺失或单例未就绪时返回 null。</summary>
        private object ResolveGamePlayInstance()
        {
            var t = ResolveGamePlayType();
            if (t == null) return null;
            try { return _bridge.Singletons.GetInstance(t); }
            catch (Exception ex)
            {
                _log?.Exception("FightProxy.ResolveInstance", ex);
                return null;
            }
        }

        private Type ResolveGamePlayType()
        {
            if (_gamePlayTypeResolved) return _gamePlayType;
            lock (_typeSync)
            {
                if (_gamePlayTypeResolved) return _gamePlayType;
                for (int i = 0; i < _typeNameCandidates.Length; i++)
                {
                    var t = _bridge.Cache.ResolveType(_typeNameCandidates[i]);
                    if (t != null)
                    {
                        _gamePlayType = t;
                        break;
                    }
                }
                _gamePlayTypeResolved = true;
            }
            return _gamePlayType;
        }

        /// <summary>
        /// 在 <paramref name="instance"/> 上按 <paramref name="fieldCandidates"/> 顺序读取
        /// 第一个解析成功的字段值。返回 <see langword="false"/> 表示候选全部缺失或全为 null。
        /// </summary>
        private bool TryReadFirstField(object instance, string[] fieldCandidates, out object value)
        {
            value = null;
            if (instance == null) return false;
            var t = instance.GetType();
            for (int i = 0; i < fieldCandidates.Length; i++)
            {
                var fi = _bridge.Cache.ResolveField(t, fieldCandidates[i]);
                if (fi == null) continue;
                try
                {
                    var raw = fi.GetValue(instance);
                    if (raw != null)
                    {
                        value = raw;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    _log?.Exception("FightProxy.ReadField " + fieldCandidates[i], ex);
                }
            }
            return false;
        }

        /// <summary>
        /// 按候选顺序在 <c>Fight.GamePlay</c> 单例上调用第一个可用的无参方法。
        /// 单例未就绪 / 候选全缺失时静默 no-op。
        /// </summary>
        private void InvokeFirstAvailable(string[] methodCandidates)
        {
            if (_bridge == null) return;
            var gp = ResolveGamePlayInstance();
            if (gp == null) return;
            InvokeFirstAvailable(gp, methodCandidates);
        }

        /// <summary>
        /// 在 <paramref name="instance"/> 上按候选顺序探测并调用第一个可用方法,异步派发到主线程。
        /// </summary>
        private void InvokeFirstAvailable(object instance, string[] methodCandidates, params object[] args)
        {
            if (_bridge == null || instance == null) return;
            var t = instance.GetType();
            int arity = args?.Length ?? 0;

            // 候选名探测:先按"名+arity"在反射缓存里找能用的;命中第一个就异步派发。
            // 这里有意不复用 GameBridge.Invoke 内置的"按 args 实参类型精确匹配"路径,
            // 因为我们想要的是"任意实参类型 + 指定 arity 的方法存在即可"语义,允许
            // ConvertIfNeeded 在派发后再做参数装箱(int → enum 等)。
            for (int i = 0; i < methodCandidates.Length; i++)
            {
                string name = methodCandidates[i];
                // ResolveMethod(name) 会按"名 + 0 参"匹配,不传 paramTypes 时默认 arity=0;
                // 这里要传一个长度等于 arity 的 Type[] 占位,避免无参重载误命中带参方法。
                // 使用 typeof(object) 占位:Type.GetMethod 精确签名匹配会失败,
                // 但 GameBridge.Invoke 内部回退到"按 arity"匹配能命中,因此这里只判断"名+arity"是否存在。
                if (HasMethodWithArity(t, name, arity))
                {
                    if (arity == 0)
                    {
                        _bridge.Invoke(instance, name);
                    }
                    else
                    {
                        _bridge.Invoke(instance, name, args);
                    }
                    return;
                }
            }
        }

        /// <summary>
        /// 探测 <paramref name="owner"/> 上是否存在名为 <paramref name="name"/>、
        /// 参数个数等于 <paramref name="arity"/> 的方法。
        /// </summary>
        /// <remarks>
        /// 不写 <c>_knownMissing</c> 永久标记 —— 用 ProbeMethodByArity 走 health-check
        /// 探查路径,允许同名方法在不同 arity 上独立判定可用性。
        /// </remarks>
        private bool HasMethodWithArity(Type owner, string name, int arity)
        {
            if (_bridge == null || owner == null) return false;
            try { return _bridge.Cache.ProbeMethodByArity(owner, name, arity); }
            catch (Exception ex)
            {
                _log?.Exception("FightProxy.HasMethod " + name + "(" + arity + ")", ex);
                return false;
            }
        }
    }
}
