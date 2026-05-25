using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// <see cref="CheatManager"/> 的冲突功能提示分支。详见 tasks.md 7.3、design.md §冲突功能提示、R24.9。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 调用契约：UI / IPC / 模块在<b>修改完配置</b>之后，调用 <see cref="NotifyConfigChanged"/>
    /// 触发本路径。本类内部维护"上一帧已提示过的冲突集合" <see cref="_lastConflicts"/>，
    /// 只对从"未命中 → 命中"的边沿推送 toast，避免：
    /// </para>
    /// <list type="bullet">
    /// <item><description>用户每改一个无关字段都被弹一遍冲突提示；</description></item>
    /// <item><description>持续开启冲突的会话期间被节流以外的方式重复弹窗。</description></item>
    /// </list>
    /// <para>
    /// 一旦冲突解除（任意一方关闭），下次再开启会再次推送 —— 即"开 → 关 → 开"会触发两次提示，
    /// 这与 R24.9 "建议关闭其中一个"的语义一致：每次重新进入冲突态都值得提醒一次。
    /// </para>
    /// <para>
    /// 该路径<b>不强制关闭</b>任何功能（R24.9 显式约束），也<b>不</b>对推送做节流：
    /// 冲突态变化是低频事件，<see cref="ToastLevel.Info"/> 自身在 UI 端用低优先级渲染。
    /// </para>
    /// </remarks>
    partial class CheatManager
    {
        /// <summary>
        /// 上一次 <see cref="NotifyConfigChanged"/> 评估出的命中冲突集合。
        /// 用 <see cref="HashSet{T}"/> + <see cref="ConflictTable.ConflictPair.Equals"/> 做差集，
        /// 性能与正确性都比 List.IndexOf 更稳。
        /// </summary>
        private readonly HashSet<ConflictTable.ConflictPair> _lastConflicts =
            new HashSet<ConflictTable.ConflictPair>();

        /// <summary>
        /// 配置变更后的冲突功能检查入口（R24.9）。
        /// </summary>
        /// <remarks>
        /// 行为：
        /// <list type="number">
        /// <item><description>若管理器尚未 <see cref="Initialize"/> 或已 <see cref="Dispose"/>，直接返回（no-op）。</description></item>
        /// <item><description>从 <see cref="CheatContext.Config"/> 读出当前激活 profile，
        ///     调 <see cref="ConflictTable.EvaluateConflicts(ProfileConfig)"/> 得到当前冲突集合。</description></item>
        /// <item><description>对"当前命中 \ 上次命中"的差集，逐对推送一条
        ///     <see cref="ToastLevel.Info"/> 级别 toast，文案来自
        ///     <see cref="ConflictTable.ConflictPair.FormatToastText"/>。</description></item>
        /// <item><description>把"当前命中"写回 <see cref="_lastConflicts"/>，作为下次比较基准。</description></item>
        /// </list>
        /// </remarks>
        /// <returns>本次推送的 toast 数量；测试通过返回值断言"是否真的推了"。</returns>
        public int NotifyConfigChanged()
        {
            if (_disposed || !_initialized || _ctx == null) return 0;

            var cfg = _ctx.Config?.Current;
            if (cfg == null) return 0;

            // 取当前激活 profile；若激活键悬空（在 ConfigSerializer 的兜底之前能读到），
            // 退化为 default profile。读不到任何 profile 时直接清空 _lastConflicts。
            ProfileConfig active = null;
            if (cfg.Profiles != null)
            {
                if (!string.IsNullOrEmpty(cfg.ActiveProfile))
                {
                    cfg.Profiles.TryGetValue(cfg.ActiveProfile, out active);
                }
                if (active == null)
                {
                    cfg.Profiles.TryGetValue(CheatConfig.DefaultProfileName, out active);
                }
            }

            var current = ConflictTable.EvaluateConflicts(active);

            int pushed = 0;
            // 边沿推送：仅对"上次未命中、本次命中"的对推。
            for (int i = 0; i < current.Count; i++)
            {
                var pair = current[i];
                if (_lastConflicts.Contains(pair)) continue;

                // 推 toast。事件流自身的失败路径（ring 满 / 节流命中）由 PushToast 内部
                // 转 Warning 日志后软丢失，这里不需要再额外 try/catch。
                _ctx.Events?.PushToast(pair.FormatToastText(), ToastLevel.Info);
                pushed++;
            }

            // 重置缓存：把"当前命中"作为下次的对照基准；解除的冲突会自动从集合中消失，
            // 等待下次重新进入冲突态再触发。
            _lastConflicts.Clear();
            for (int i = 0; i < current.Count; i++)
            {
                _lastConflicts.Add(current[i]);
            }

            return pushed;
        }

        /// <summary>
        /// 测试 / 诊断专用：当前已"提示过且仍处于冲突态"的 pair 集合。
        /// 不修改返回值，避免单元测试通过它绕过边沿语义。
        /// </summary>
        internal IReadOnlyCollection<ConflictTable.ConflictPair> ActiveConflicts => _lastConflicts;
    }
}
