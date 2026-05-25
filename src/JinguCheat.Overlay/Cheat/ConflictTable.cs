using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Config;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// 冲突功能提示表（R24.9 / design.md §冲突功能提示）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 当用户同时启用了"作用语义重叠"的两个功能时（如 <c>player.lockHp</c> 与
    /// <c>combat.playerInvincible</c>），<see cref="CheatManager"/> 会通过 IPC 推送一条
    /// <see cref="Ipc.ToastLevel.Info"/> 级别的 toast 提醒用户，<b>不强制关闭</b>任意一方 ——
    /// R24.9 明确规定该路径仅做信息样式提示，最终决策保留给用户。
    /// </para>
    /// <para>
    /// 本类只承担"<b>schema</b>"职责：
    /// </para>
    /// <list type="bullet">
    /// <item><description>把 design.md 列举的 3 对冲突固化为常量 <see cref="Pairs"/>，
    ///     便于 UI / 文档 / 测试共享同一份事实来源。</description></item>
    /// <item><description>提供 <see cref="EvaluateConflicts(ProfileConfig)"/> 把运行时
    ///     <see cref="ProfileConfig"/> 翻译成"当前命中的冲突列表"，调用方再据此推送 toast。</description></item>
    /// </list>
    /// <para>
    /// 真正的"边沿触发推 toast"逻辑放在 <see cref="CheatManager.NotifyConfigChanged"/>
    /// （见 <c>CheatManager.Conflicts.cs</c>）—— 之所以拆开，是因为：
    /// </para>
    /// <list type="bullet">
    /// <item><description>本类是静态、纯函数，可在不构造 CheatManager 的前提下被单元测试直接覆盖；</description></item>
    /// <item><description>边沿状态跟踪需要持有上一帧的 <c>HashSet&lt;ConflictPair&gt;</c>，这与
    ///     CheatManager 的生命周期一致，放在主控里是自然的归属。</description></item>
    /// </list>
    /// </remarks>
    public static class ConflictTable
    {
        /// <summary>
        /// 单条冲突描述：两个功能键 + 两个面向用户的中文显示名。
        /// </summary>
        /// <remarks>
        /// <see cref="KeyA"/> / <see cref="KeyB"/> 使用与 design.md §冲突功能提示一致的
        /// 点分功能 ID（<c>"player.lockHp"</c> 等）—— 这套 ID 同时作为 UI 端开关的稳定标识符，
        /// 即使后续 schema 字段重命名，<see cref="ConflictTable"/> 也保持稳定。
        /// </remarks>
        public sealed class ConflictPair : IEquatable<ConflictPair>
        {
            /// <summary>第一个冲突功能的稳定键，例如 <c>"player.lockHp"</c>。</summary>
            public string KeyA { get; }

            /// <summary>第二个冲突功能的稳定键，例如 <c>"combat.playerInvincible"</c>。</summary>
            public string KeyB { get; }

            /// <summary>第一个功能在 UI / toast 文案中的中文显示名，例如 <c>"锁血"</c>。</summary>
            public string DisplayA { get; }

            /// <summary>第二个功能在 UI / toast 文案中的中文显示名，例如 <c>"玩家无敌"</c>。</summary>
            public string DisplayB { get; }

            /// <summary>构造一对冲突描述。</summary>
            public ConflictPair(string keyA, string keyB, string displayA, string displayB)
            {
                if (string.IsNullOrEmpty(keyA)) throw new ArgumentNullException(nameof(keyA));
                if (string.IsNullOrEmpty(keyB)) throw new ArgumentNullException(nameof(keyB));
                if (string.IsNullOrEmpty(displayA)) throw new ArgumentNullException(nameof(displayA));
                if (string.IsNullOrEmpty(displayB)) throw new ArgumentNullException(nameof(displayB));

                KeyA = keyA;
                KeyB = keyB;
                DisplayA = displayA;
                DisplayB = displayB;
            }

            /// <summary>
            /// 渲染 R24.9 规定的提示文案：
            /// <c>"功能 {DisplayA} 与 {DisplayB} 重复，建议关闭其中一个"</c>。
            /// </summary>
            /// <remarks>
            /// 文案与 requirements.md R24.9 完全对齐。封装在本类是为了让 UI / 测试 / CheatManager
            /// 引用同一份字符串构造逻辑，避免出现"测试断言文案"与"运行期实际文案"漂移。
            /// </remarks>
            public string FormatToastText()
            {
                return "功能 " + DisplayA + " 与 " + DisplayB + " 重复，建议关闭其中一个";
            }

            /// <summary>
            /// 相等性以 (KeyA, KeyB) 为唯一身份，<see cref="DisplayA"/> / <see cref="DisplayB"/>
            /// 视为附加文案，不参与比较。这样 <see cref="HashSet{T}"/> 在
            /// <see cref="CheatManager.NotifyConfigChanged"/> 内做差集判定时不会因偶发文案修改
            /// 误判"冲突已变化"。
            /// </summary>
            public bool Equals(ConflictPair other)
            {
                if (other == null) return false;
                return string.Equals(KeyA, other.KeyA, StringComparison.Ordinal)
                       && string.Equals(KeyB, other.KeyB, StringComparison.Ordinal);
            }

            /// <inheritdoc />
            public override bool Equals(object obj) => Equals(obj as ConflictPair);

            /// <inheritdoc />
            public override int GetHashCode()
            {
                unchecked
                {
                    int h = 17;
                    h = h * 31 + (KeyA?.GetHashCode() ?? 0);
                    h = h * 31 + (KeyB?.GetHashCode() ?? 0);
                    return h;
                }
            }

            /// <summary>调试便利：<c>"player.lockHp + combat.playerInvincible"</c>。</summary>
            public override string ToString() => KeyA + " + " + KeyB;
        }

        /// <summary>
        /// design.md §冲突功能提示固化的 3 对冲突。顺序与 design.md 列举一致。
        /// </summary>
        /// <remarks>
        /// 任何新增 / 修改这张表的动作都属于"对外语义变更"，必须同步更新：
        /// <list type="number">
        /// <item><description>design.md §冲突功能提示</description></item>
        /// <item><description>requirements.md R24.9（如约束语义有变）</description></item>
        /// <item><description>UI 端冲突提示渲染逻辑</description></item>
        /// </list>
        /// 因此本类<b>不</b>提供运行期注册 / 注销 API，避免业务模块自行扩张冲突表造成事实分裂。
        /// </remarks>
        public static readonly IReadOnlyList<ConflictPair> Pairs = new[]
        {
            new ConflictPair("player.lockHp",         "combat.playerInvincible", "锁血",          "玩家无敌"),
            new ConflictPair("player.lockMp",         "combat.infiniteMp",       "锁蓝",          "无限蓝"),
            new ConflictPair("time.skipBehaviorCost", "time.infiniteTiLi",       "跳过行为耗时",  "无限体力"),
        };

        /// <summary>
        /// 判定 <paramref name="profile"/> 中某个功能键当前是否启用。
        /// </summary>
        /// <param name="profile">profile 配置。null 视为未启用。</param>
        /// <param name="key">功能键，必须是 <see cref="Pairs"/> 中出现过的 KeyA / KeyB。</param>
        /// <returns>已启用返回 true；profile 为 null / Modules 子节点缺失 / 键未识别均返回 false。</returns>
        /// <remarks>
        /// 用 switch 显式枚举所有支持的键 —— 这是经过权衡的折衷：
        /// <list type="bullet">
        /// <item><description>3 对冲突共 6 个键，硬编码可读性比反射好得多。</description></item>
        /// <item><description>新增冲突时必须同步在 <see cref="Pairs"/> 与本方法添加 case，
        ///     编译器（switch 缺省路径）自然把"漏改"摊到测试覆盖。</description></item>
        /// <item><description>避免反射依赖把 ConflictTable 与 ProfileConfig 字段命名死锁定，
        ///     一旦未来 ProfileConfig 迁字段也只需改这一处。</description></item>
        /// </list>
        /// 未识别的 <paramref name="key"/> 返回 false 且不抛异常 —— 单元测试可用此路径覆盖
        /// "schema 漂移导致键不在表里"的退化场景。
        /// </remarks>
        public static bool IsEnabled(ProfileConfig profile, string key)
        {
            if (profile == null || string.IsNullOrEmpty(key)) return false;
            var modules = profile.Modules;
            if (modules == null) return false;

            switch (key)
            {
                case "player.lockHp":
                    return modules.Player != null && modules.Player.LockHp;
                case "player.lockMp":
                    return modules.Player != null && modules.Player.LockMp;
                case "combat.playerInvincible":
                    return modules.Combat != null && modules.Combat.PlayerInvincible;
                case "combat.infiniteMp":
                    return modules.Combat != null && modules.Combat.InfiniteMp;
                case "time.skipBehaviorCost":
                    return modules.Time != null && modules.Time.SkipBehaviorCost;
                case "time.infiniteTiLi":
                    return modules.Time != null && modules.Time.InfiniteTiLi;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 评估 <paramref name="profile"/> 当前命中了哪些冲突。
        /// </summary>
        /// <param name="profile">profile 配置。null 返回空集合。</param>
        /// <returns>
        /// 当前同时开启 KeyA 与 KeyB 的所有 <see cref="ConflictPair"/>，
        /// 顺序与 <see cref="Pairs"/> 一致；未命中任何一对时返回空数组（非 null）。
        /// </returns>
        /// <remarks>
        /// 调用方典型实现（见 <see cref="CheatManager.NotifyConfigChanged"/>）：
        /// <code>
        /// var current = ConflictTable.EvaluateConflicts(profile);
        /// foreach (var pair in current.Except(_lastConflicts))
        ///     events.PushToast(pair.FormatToastText(), ToastLevel.Info);
        /// _lastConflicts = current.ToHashSet();
        /// </code>
        /// 这样仅在"冲突边沿"（从未命中→命中）推送，避免每次配置变更都弹一遍 toast。
        /// </remarks>
        public static IReadOnlyList<ConflictPair> EvaluateConflicts(ProfileConfig profile)
        {
            if (profile == null) return Array.Empty<ConflictPair>();

            List<ConflictPair> hits = null;
            for (int i = 0; i < Pairs.Count; i++)
            {
                var pair = Pairs[i];
                if (IsEnabled(profile, pair.KeyA) && IsEnabled(profile, pair.KeyB))
                {
                    if (hits == null) hits = new List<ConflictPair>(Pairs.Count);
                    hits.Add(pair);
                }
            }
            return (IReadOnlyList<ConflictPair>)hits ?? Array.Empty<ConflictPair>();
        }
    }
}
