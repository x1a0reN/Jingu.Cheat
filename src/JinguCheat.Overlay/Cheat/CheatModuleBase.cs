using System;
using System.Collections;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// Cheat_Module 抽象基类。详见 design.md §3 CheatModuleBase（默认实现）与
    /// requirements.md R1.7 / R24.4。
    /// </summary>
    /// <remarks>
    /// 提供四块共用样板：
    /// <list type="number">
    /// <item><description><b>生命周期路由</b>：把 <see cref="ICheatModule"/> 的
    /// <c>OnRegister</c> / <c>OnSessionEnter</c> / <c>OnSessionExit</c> / <c>Tick</c> /
    /// <c>Revert</c> 拆成 <c>OnRegisterCore</c> / <c>OnEnter</c> / <c>OnExit</c> / <c>OnTick</c> /
    /// <c>OnRevert</c>，子类只重写感兴趣的那几个。</description></item>
    /// <item><description><b>异常熔断计数</b>：<c>OnTick</c> 连续 <see cref="FailureThreshold"/> 次抛异常，
    /// 调 <see cref="OnRevert"/> 回滚后永久禁用模块（直到进程重启）。<c>OnEnter</c> /
    /// <c>TakeSnapshot</c> 抛异常立即熔断（这两步一旦失败再继续会更难收场）。</description></item>
    /// <item><description><b>快照协议</b>：<see cref="Originals"/> 由子类在 <see cref="TakeSnapshot"/>
    /// 中填充，<see cref="OnRevert"/> 时按键回写。基类负责"首进必拍快照、退场清快照"的状态机；
    /// 字段细节见 design.md §11。</description></item>
    /// <item><description><b>受保护辅助</b>：<see cref="EnsureGreaterEqual(SaveManagerWrapper,string,float)"/> /
    /// <see cref="SnapshotCollection"/> / <see cref="RestoreCollection"/> 把"读 → 比 → 写"
    /// 这种模块共用的小循环抽到一起，避免每个 Cheat_Module 自己手写。</description></item>
    /// </list>
    /// 其余约定：
    /// <list type="bullet">
    /// <item><description>熔断只通过 <see cref="Trip"/> 一处入口设置，保证 <see cref="PushToast"/> /
    /// <see cref="OnRevert"/> 顺序与 design.md §3 一致；多次进入 <see cref="Trip"/> 走幂等短路。</description></item>
    /// <item><description><see cref="OnRegister"/> 抛异常会立即熔断；<see cref="OnExit"/> 抛异常仅记日志，
    /// 不熔断 —— 离场路径上熔断会把"已经在 OnSessionExit 内做的清理"半途打断，得不偿失。</description></item>
    /// <item><description>所有 <see cref="Ctx"/> 引用都用 <c>?.</c> 防御 —— 测试场景下 <c>OnRegister</c> 之前
    /// 业务方法不会被调用，但单测可能直接构造子类做白盒断言。</description></item>
    /// </list>
    /// </remarks>
    public abstract class CheatModuleBase : ICheatModule
    {
        // ---- 公共常量 -----------------------------------------------------

        /// <summary>
        /// <see cref="OnTick"/> 连续抛异常多少次后触发熔断。design.md §3 定为 3。
        /// </summary>
        public const int FailureThreshold = 3;

        // ---- 私有状态 -----------------------------------------------------

        private int _consecutiveFailures;
        private bool _trippedOpen;
        private bool _snapshotTaken;

        /// <summary>
        /// 由 <see cref="OnRegister"/> 注入的依赖容器；<c>OnRegister</c> 之前为 null，
        /// 子类应避免在构造函数里使用 <see cref="Ctx"/>。
        /// </summary>
        protected CheatContext Ctx { get; private set; }

        /// <summary>
        /// Revert 快照表。键是字段路径或语义键，值是首次启用前的原值。
        /// 详见 design.md §11 Revert 快照协议。
        /// </summary>
        protected readonly Dictionary<string, object> Originals =
            new Dictionary<string, object>(StringComparer.Ordinal);

        // ---- 诊断属性（供测试 / 健康面板观察） -----------------------------

        /// <summary>当前是否已被异常熔断；为 true 时所有写入路径短路。</summary>
        public bool IsTrippedOpen => _trippedOpen;

        /// <summary><see cref="OnTick"/> 连续抛异常计数；任何一次成功 Tick 都会清零。</summary>
        public int ConsecutiveFailures => _consecutiveFailures;

        /// <summary>当前是否已通过 <see cref="TakeSnapshot"/> 拍过快照。</summary>
        protected bool SnapshotTaken => _snapshotTaken;

        // ---- ICheatModule 抽象成员 ----------------------------------------

        /// <inheritdoc />
        public abstract string Id { get; }

        /// <inheritdoc />
        public abstract string DisplayName { get; }

        /// <inheritdoc />
        public virtual SessionMask AvailableIn => SessionMask.Field;

        /// <inheritdoc />
        public virtual SessionMask ReadOnlyIn => SessionMask.None;

        /// <inheritdoc />
        public virtual int TickIntervalMs => 0;

        /// <inheritdoc />
        public virtual IReadOnlyList<string> RequiredSymbols => Array.Empty<string>();

        /// <inheritdoc />
        public abstract CheatResponse Handle(CheatRequest req);

        // ---- 生命周期：基类负责异常隔离 + 熔断计数 ---------------------------

        /// <summary>
        /// 注入依赖并执行模块自定义注册逻辑。
        /// 子类通过重写 <see cref="OnRegisterCore"/> 添加事件订阅 / 热键注册等。
        /// 注册期抛异常视为致命错误：立即熔断且后续 <see cref="OnSessionEnter"/> /
        /// <see cref="Tick"/> 全部短路，避免在依赖未就绪的情况下继续推进。
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="ctx"/> 为 null。</exception>
        public void OnRegister(CheatContext ctx)
        {
            Ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
            try
            {
                OnRegisterCore();
            }
            catch (Exception ex)
            {
                Trip(ex, "OnRegister");
            }
        }

        /// <inheritdoc />
        public void OnSessionEnter(SessionState state)
        {
            if (_trippedOpen) return;

            // 首次进入可用集合时拍快照；后续会话切换不重拍，保证 Revert 始终回到"首启前"。
            if (!_snapshotTaken)
            {
                try
                {
                    TakeSnapshot();
                    _snapshotTaken = true;
                }
                catch (Exception ex)
                {
                    Trip(ex, "TakeSnapshot");
                    return;
                }
            }

            try
            {
                OnEnter(state);
            }
            catch (Exception ex)
            {
                Trip(ex, "OnSessionEnter");
            }
        }

        /// <inheritdoc />
        public void OnSessionExit(SessionState state)
        {
            // 熔断后退场路径仍允许跑（让子类 OnExit 做最后清理），但异常只记录不计数。
            // 这里和 OnEnter 不同：退场抛异常常见于"游戏对象已被销毁"，不应升级为熔断。
            if (_trippedOpen) return;
            try
            {
                OnExit(state);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(Id + ".OnSessionExit", ex);
            }
        }

        /// <inheritdoc />
        public void Tick(long nowMs)
        {
            if (_trippedOpen) return;
            try
            {
                OnTick(nowMs);
                _consecutiveFailures = 0;
            }
            catch (Exception ex)
            {
                _consecutiveFailures++;
                if (_consecutiveFailures >= FailureThreshold)
                {
                    Trip(ex, "Tick");
                }
                else
                {
                    Ctx?.Log?.Exception(Id + ".Tick (#" + _consecutiveFailures + ")", ex);
                }
            }
        }

        /// <inheritdoc />
        public void Revert()
        {
            // 没拍快照就没必要走 OnRevert：Originals 一定为空，子类逻辑也无依据。
            if (!_snapshotTaken) return;
            try
            {
                OnRevert();
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(Id + ".Revert", ex);
            }
            finally
            {
                // 即使子类 OnRevert 抛异常也要把快照标志清理掉，避免下次 OnEnter 跳过 TakeSnapshot。
                _snapshotTaken = false;
                Originals.Clear();
            }
        }

        /// <inheritdoc />
        public virtual HealthReport GetHealth()
        {
            // Bridge 未注入（OnRegister 未跑）时返回"零依赖即满分"的空报告，避免 NRE。
            if (Ctx?.Bridge == null)
            {
                return new HealthReport(Id, 0, 0, Array.Empty<string>());
            }
            return Ctx.Bridge.CheckSymbols(Id, RequiredSymbols);
        }

        /// <inheritdoc />
        public virtual string Snapshot() => null;

        /// <inheritdoc />
        public virtual void Restore(string state) { }

        // ---- get-state 通用实现 -------------------------------------------

        /// <summary>
        /// 通用的 <c>get-state</c> 实现：把当前模块的 <see cref="Snapshot"/> 字符串解析回
        /// JSON 节点作为 <c>config</c> 字段返回，便于 UI 启动 / Profile 切换时一次性回填面板。
        /// </summary>
        /// <remarks>
        /// 支持 read-back 的模块在 <c>Handle</c> 的 op 路由里命中 <c>"get-state"</c> 时调用：
        /// <code>
        /// case "get-state": return BuildGetStateResponseFromSnapshot();
        /// </code>
        /// 不需要"实时数据"（如 SaveData.m_hp 当前值）的模块用这一行就够；
        /// 需要"额外 live 字段"（如 PlayerModule 要回传 hp/mp/maxHp）的模块自己实现 HandleGetState。
        /// </remarks>
        protected CheatResponse BuildGetStateResponseFromSnapshot()
        {
            string snap = null;
            try { snap = Snapshot(); }
            catch (Exception ex) { Ctx?.Log?.Exception(Id + ".BuildGetStateResponseFromSnapshot.Snapshot", ex); }

            object config = null;
            if (!string.IsNullOrEmpty(snap))
            {
                try { config = MiniJson.Deserialize(snap); }
                catch (Exception ex) { Ctx?.Log?.Exception(Id + ".BuildGetStateResponseFromSnapshot.Deserialize", ex); }
            }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "config", config ?? new Dictionary<string, object>() },
            });
        }

        // ---- 子类钩子（按需重写） -----------------------------------------

        /// <summary>注入 <see cref="Ctx"/> 之后的额外初始化（订阅事件 / 注册热键）。</summary>
        protected virtual void OnRegisterCore() { }

        /// <summary>首次进入可用集合时拍快照，把字段原值写入 <see cref="Originals"/>。</summary>
        protected virtual void TakeSnapshot() { }

        /// <summary>会话状态切入模块的可用集合时调用。</summary>
        protected virtual void OnEnter(SessionState state) { }

        /// <summary>会话状态切出模块的可用集合时调用。</summary>
        protected virtual void OnExit(SessionState state) { }

        /// <summary>周期 Tick 主体，<see cref="TickIntervalMs"/> &gt; 0 时由 Cheat_Manager 驱动。</summary>
        protected virtual void OnTick(long nowMs) { }

        /// <summary>把 <see cref="Originals"/> 中的快照值写回游戏对象。</summary>
        protected virtual void OnRevert() { }

        // ---- 受保护辅助 ---------------------------------------------------

        /// <summary>
        /// 把 <paramref name="save"/>.<paramref name="fieldName"/>（float 字段，例如 m_hp / m_mp / m_jingLi）
        /// 钳制到不小于 <paramref name="target"/> 的值。当前值已 ≥ <paramref name="target"/> 时不写入。
        /// </summary>
        /// <remarks>
        /// 之所以加"≥ 时不写"的短路：高频锁血等模块每 200ms 刷一次，没必要无脑写主线程派发队列；
        /// 同时也避免触发游戏内"血量变化"事件造成 UI 闪烁。
        /// </remarks>
        /// <param name="save">SaveManagerWrapper 引用，<c>SaveDataObj</c> 为 null 时静默跳过（R2.9）。</param>
        /// <param name="fieldName">SaveData 上的字段名（带 m_ 前缀）。</param>
        /// <param name="target">期望的最小值。</param>
        protected void EnsureGreaterEqual(SaveManagerWrapper save, string fieldName, float target)
        {
            if (save == null || Ctx?.Bridge == null) return;
            var sd = save.SaveDataObj;
            if (sd == null) return;
            var current = Ctx.Bridge.ReadField<float>(sd, fieldName);
            if (current < target)
            {
                Ctx.Bridge.WriteFieldSync(sd, fieldName, target);
            }
        }

        /// <summary>
        /// int 字段版本（m_tiLi / m_money 等）。
        /// </summary>
        protected void EnsureGreaterEqual(SaveManagerWrapper save, string fieldName, int target)
        {
            if (save == null || Ctx?.Bridge == null) return;
            var sd = save.SaveDataObj;
            if (sd == null) return;
            var current = Ctx.Bridge.ReadField<int>(sd, fieldName);
            if (current < target)
            {
                Ctx.Bridge.WriteFieldSync(sd, fieldName, target);
            }
        }

        /// <summary>
        /// 把游戏侧的非泛型 <see cref="IDictionary"/>（如 <c>SaveData.m_completeHash</c> 等）
        /// 浅拷贝到一个 <see cref="Dictionary{TKey,TValue}"/>。
        /// 用于 Revert 快照协议中的"集合类字段"（design.md §11）。
        /// </summary>
        /// <typeparam name="TKey">键类型（通常为 <see cref="int"/>）。</typeparam>
        /// <typeparam name="TValue">值类型。</typeparam>
        /// <param name="source">游戏侧字典；为 null 时返回空字典而非 null，便于直接存入 <see cref="Originals"/>。</param>
        /// <returns>独立的拷贝；与 <paramref name="source"/> 互不影响。</returns>
        /// <remarks>
        /// 类型不匹配的条目会被静默跳过（不抛异常）：游戏更新可能让某条目类型漂移，
        /// 这里宁可拍一个不完整的快照，也好过让 OnEnter 整个失败导致模块熔断。
        /// </remarks>
        protected static Dictionary<TKey, TValue> SnapshotCollection<TKey, TValue>(IDictionary source)
        {
            var copy = new Dictionary<TKey, TValue>();
            if (source == null) return copy;
            foreach (DictionaryEntry e in source)
            {
                if (e.Key is TKey k)
                {
                    if (e.Value is TValue v) copy[k] = v;
                    else if (e.Value == null) copy[k] = default;
                }
            }
            return copy;
        }

        /// <summary>
        /// 把 <see cref="SnapshotCollection{TKey,TValue}"/> 的快照写回游戏侧非泛型字典：
        /// 先 <see cref="IDictionary.Clear"/>，再按快照逐项 <see cref="IDictionary.set_Item"/>。
        /// </summary>
        /// <typeparam name="TKey">键类型。</typeparam>
        /// <typeparam name="TValue">值类型。</typeparam>
        /// <param name="target">游戏侧字典；为 null 时静默跳过。</param>
        /// <param name="snapshot">先前由 <see cref="SnapshotCollection{TKey,TValue}"/> 产生的快照；为 null 时静默跳过。</param>
        /// <remarks>
        /// 故意先 Clear 再写：批量"全部解锁/全部完成"功能往字典里塞了大量条目，
        /// 仅写回原值无法移除新增 key。Clear + 写回原状态是最直接的"做减法"做法。
        /// </remarks>
        protected static void RestoreCollection<TKey, TValue>(IDictionary target, Dictionary<TKey, TValue> snapshot)
        {
            if (target == null || snapshot == null) return;
            target.Clear();
            foreach (var kv in snapshot)
            {
                target[kv.Key] = kv.Value;
            }
        }

        // ---- 熔断核心 -----------------------------------------------------

        /// <summary>
        /// 把模块切到熔断状态：标记 <see cref="IsTrippedOpen"/>、回滚快照、推送 toast。
        /// 多次进入幂等短路（避免 OnRevert 自身抛异常导致再次 Trip 形成回环）。
        /// </summary>
        private void Trip(Exception ex, string where)
        {
            if (_trippedOpen) return;
            _trippedOpen = true;

            // 1) 异常先入日志，确保哪怕后续步骤再炸也留下排障线索。
            Ctx?.Log?.Exception(Id + " 已熔断（" + where + "）", ex);

            // 2) 尽力回滚到首启前状态。这里手动 try/catch 而非走 Revert()，
            //    因为 Revert() 会清空 _snapshotTaken / Originals，但熔断后我们希望
            //    保留 OnRevert 实际执行过的事实，只是不让二次抛异常溢出。
            try { OnRevert(); }
            catch (Exception revertEx)
            {
                Ctx?.Log?.Exception(Id + " 熔断回滚失败", revertEx);
            }

            // 3) UI 反馈：toast 推送本身用 try/catch 包住，事件流满 / 段未注入都不应再次抛。
            try
            {
                Ctx?.Events?.PushToast(Id + " 已自动禁用，请查看日志", ToastLevel.Error);
            }
            catch (Exception toastEx)
            {
                Ctx?.Log?.Exception(Id + " 熔断 toast 推送失败", toastEx);
            }
        }
    }
}
