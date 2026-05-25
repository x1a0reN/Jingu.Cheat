using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Config
{
    /// <summary>
    /// Profile 切换器。详见 design.md §第 12 章 / 任务 5.3 / R23.6。
    /// <para>
    /// 调度顺序：<c>Snapshot all → 写 ActiveProfile → Restore all → MarkDirty → 推送 profile-changed</c>。
    /// 每一步对应于 design.md 的"配置 Profile 切换 | Snapshot all → SwitchProfile → Restore all"流水线。
    /// </para>
    /// <para>
    /// 模块的状态以 UTF-8 JSON 文本形式存放在 <see cref="ModuleConfigs.Other"/>（键为 <see cref="ICheatModule.Id"/>），
    /// 这样 ProfileManager 不感知模块内部 schema，<see cref="ICheatModule.Snapshot"/> /
    /// <see cref="ICheatModule.Restore(string)"/> 接口完全自洽——和强类型字段（Player/Inventory/...）
    /// 的存在不冲突，模块自行决定把状态放到哪里。
    /// </para>
    /// </summary>
    /// <remarks>
    /// 性能预算：100ms 内完成（R23.6）。22 个模块的 Snapshot+Restore 各 1 次共 ~44 次串行调用，
    /// 在主线程完成毫无压力。事件 Push 与 MarkDirty 都是非阻塞操作。
    /// </remarks>
    public sealed class ProfileManager
    {
        /// <summary>每位用户最多保存的 profile 数量上限（R23.6：Profile1..Profile5 + default）。</summary>
        /// <remarks>
        /// 之所以是 5 而非 6：R23.6 的"Profile1..Profile5"是面向用户的 5 个槽位；<c>default</c>
        /// 在 schema 层固化为不可删除的兜底（见 <see cref="CheatConfig.DefaultProfileName"/>），
        /// 在用户视角等同于"槽位 0"。这里取上限为 5 以匹配 R23.6 的 5 个用户 profile 上限。
        /// </remarks>
        public const int MaxUserProfiles = 5;

        private readonly ConfigStore _store;
        private readonly CheatEventStream _events;
        private readonly Func<IEnumerable<ICheatModule>> _modulesProvider;
        private readonly Bootstrap.TaggedLogger _log;

        /// <summary>
        /// 构造 profile 切换器。
        /// </summary>
        /// <param name="store">已加载完成的 <see cref="ConfigStore"/>。</param>
        /// <param name="events">事件流推送器，用于 <c>profile-changed</c> 通知 UI。</param>
        /// <param name="modulesProvider">
        /// 当前已注册模块迭代器的延迟提供者。之所以用 <see cref="Func{T}"/> 而非直接传 <see cref="IEnumerable{T}"/>，
        /// 是为了让 CheatManager 可以在装配 / 卸载阶段动态变化模块清单，ProfileManager 始终读到最新值。
        /// </param>
        /// <param name="log">可选日志器，模块抛出 Snapshot/Restore 异常时记录原因；为 null 时静默吞噬。</param>
        public ProfileManager(
            ConfigStore store,
            CheatEventStream events,
            Func<IEnumerable<ICheatModule>> modulesProvider,
            Bootstrap.TaggedLogger log = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _modulesProvider = modulesProvider ?? throw new ArgumentNullException(nameof(modulesProvider));
            _log = log;
        }

        /// <summary>当前激活的 profile 名（始终非空）。</summary>
        public string ActiveProfile
        {
            get
            {
                var cfg = _store.Current;
                if (cfg == null || string.IsNullOrEmpty(cfg.ActiveProfile))
                    return CheatConfig.DefaultProfileName;
                return cfg.ActiveProfile;
            }
        }

        /// <summary>列出全部 profile 名称（按序数序），始终包含 <see cref="CheatConfig.DefaultProfileName"/>。</summary>
        public IReadOnlyList<string> ListProfiles()
        {
            var cfg = _store.Current;
            if (cfg?.Profiles == null || cfg.Profiles.Count == 0)
                return new List<string> { CheatConfig.DefaultProfileName };

            var names = new List<string>(cfg.Profiles.Keys);
            names.Sort(StringComparer.Ordinal);
            return names;
        }

        /// <summary>
        /// 切换到目标 profile：先把当前模块状态快照写入旧 profile，再从目标 profile 恢复。
        /// </summary>
        /// <param name="name">目标 profile 名。</param>
        /// <returns>
        /// <c>true</c> 表示切换完成（含 no-op：name 等于当前 ActiveProfile）。
        /// <c>false</c> 表示参数非法、上限超限、配置未加载。
        /// </returns>
        /// <remarks>
        /// 失败路径不会推送 <c>profile-changed</c> 事件、不会标脏，调用方可放心重试。
        /// </remarks>
        public bool SwitchProfile(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                _log?.Warning("ProfileManager.SwitchProfile 名称为空，已拒绝。");
                return false;
            }

            var cfg = _store.Current;
            if (cfg == null)
            {
                _log?.Warning("ProfileManager.SwitchProfile 配置未加载，已拒绝。");
                return false;
            }
            if (cfg.Profiles == null)
            {
                cfg.Profiles = new Dictionary<string, ProfileConfig>
                {
                    { CheatConfig.DefaultProfileName, new ProfileConfig() }
                };
            }

            string from = string.IsNullOrEmpty(cfg.ActiveProfile)
                ? CheatConfig.DefaultProfileName
                : cfg.ActiveProfile;

            // no-op：目标即当前。仍然返回 true，调用方不必区分。
            if (string.Equals(from, name, StringComparison.Ordinal))
                return true;

            // 上限检查：仅当目标 profile 还不存在时才会触发"创建一个新槽"。
            // 已存在的 profile 之间互相切换不受 MaxUserProfiles 限制。
            if (!cfg.Profiles.ContainsKey(name) && CountUserProfiles(cfg) >= MaxUserProfiles)
            {
                _log?.Warning("ProfileManager.SwitchProfile 已达 user profile 上限 " + MaxUserProfiles
                              + "，无法新建 '" + name + "'。");
                return false;
            }

            // 1) Snapshot：把当前模块状态写入 from profile。
            if (!cfg.Profiles.TryGetValue(from, out var fromProfile) || fromProfile == null)
            {
                fromProfile = new ProfileConfig();
                cfg.Profiles[from] = fromProfile;
            }
            CaptureSnapshotInto(fromProfile);

            // 2) 切换 ActiveProfile（必要时新建目标 profile）。
            if (!cfg.Profiles.TryGetValue(name, out var toProfile) || toProfile == null)
            {
                toProfile = new ProfileConfig();
                cfg.Profiles[name] = toProfile;
            }
            cfg.ActiveProfile = name;

            // 3) Restore：把模块状态从目标 profile 加载。
            ApplyRestoreFrom(toProfile);

            // 4) 持久化（debounce 500ms 后写盘，符合 R23.2）。
            _store.MarkDirty();

            // 5) 通知 UI。事件驱动语义、强制不节流，避免连续切换时被默认节流表吞掉。
            _events.Push(CheatEventStream.TopicProfileChanged,
                new Dictionary<string, object>
                {
                    { "from", from },
                    { "to", name },
                },
                minIntervalMs: -1);

            return true;
        }

        /// <summary>
        /// 创建一个空 profile（不切换）。同名已存在时返回 false。
        /// 受 <see cref="MaxUserProfiles"/> 上限约束。
        /// </summary>
        public bool CreateProfile(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                _log?.Warning("ProfileManager.CreateProfile 名称为空。");
                return false;
            }

            var cfg = _store.Current;
            if (cfg == null) return false;
            if (cfg.Profiles == null)
            {
                cfg.Profiles = new Dictionary<string, ProfileConfig>();
            }
            if (cfg.Profiles.ContainsKey(name))
            {
                _log?.Warning("ProfileManager.CreateProfile '" + name + "' 已存在。");
                return false;
            }
            if (CountUserProfiles(cfg) >= MaxUserProfiles)
            {
                _log?.Warning("ProfileManager.CreateProfile 已达上限 " + MaxUserProfiles + "。");
                return false;
            }

            cfg.Profiles[name] = new ProfileConfig();
            _store.MarkDirty();
            return true;
        }

        /// <summary>
        /// 删除指定 profile。
        /// <list type="bullet">
        /// <item><description>禁止删除 <see cref="CheatConfig.DefaultProfileName"/>（兜底永远存在）。</description></item>
        /// <item><description>若删除的是当前激活 profile，则会先切回 <see cref="CheatConfig.DefaultProfileName"/>。</description></item>
        /// </list>
        /// </summary>
        public bool DeleteProfile(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                _log?.Warning("ProfileManager.DeleteProfile 名称为空。");
                return false;
            }
            if (string.Equals(name, CheatConfig.DefaultProfileName, StringComparison.Ordinal))
            {
                _log?.Warning("ProfileManager.DeleteProfile 不允许删除 'default'。");
                return false;
            }

            var cfg = _store.Current;
            if (cfg?.Profiles == null || !cfg.Profiles.ContainsKey(name))
            {
                return false;
            }

            // 如果删的是当前激活 profile，先切回 default 以保持 ActiveProfile 永远命中 Profiles。
            if (string.Equals(cfg.ActiveProfile, name, StringComparison.Ordinal))
            {
                SwitchProfile(CheatConfig.DefaultProfileName);
                cfg = _store.Current; // SwitchProfile 内部不会替换 cfg 引用，这里复读保险
            }

            cfg.Profiles.Remove(name);
            _store.MarkDirty();
            return true;
        }

        // ---- 内部辅助 -----------------------------------------------------

        /// <summary>
        /// 把所有模块当前的 <see cref="ICheatModule.Snapshot"/> 结果写入目标 profile 的
        /// <see cref="ModuleConfigs.Other"/> 字典（键为 module Id）。
        /// </summary>
        /// <remarks>
        /// 单个模块抛异常被吞掉并写日志，不影响其他模块的 snapshot——避免一个坏模块导致整次切换失败。
        /// </remarks>
        private void CaptureSnapshotInto(ProfileConfig target)
        {
            if (target.Modules == null) target.Modules = new ModuleConfigs();
            if (target.Modules.Other == null) target.Modules.Other = new Dictionary<string, string>();

            foreach (var module in EnumerateModules())
            {
                string state;
                try
                {
                    state = module.Snapshot();
                }
                catch (Exception ex)
                {
                    _log?.Exception("ProfileManager.Snapshot 模块 '" + module.Id + "' 抛异常", ex);
                    continue;
                }
                // 接口约定：null / 空串视为"无需持久化"，但仍记录键以便 Restore 时知道模块存在。
                target.Modules.Other[module.Id] = state ?? string.Empty;
            }
        }

        /// <summary>
        /// 对所有模块调用 <see cref="ICheatModule.Restore(string)"/>，状态从 source profile 取。
        /// 缺失键传 <c>null</c>，约定为"使用默认配置"。
        /// </summary>
        private void ApplyRestoreFrom(ProfileConfig source)
        {
            var stored = source?.Modules?.Other;
            foreach (var module in EnumerateModules())
            {
                string state = null;
                if (stored != null) stored.TryGetValue(module.Id, out state);
                try
                {
                    module.Restore(state);
                }
                catch (Exception ex)
                {
                    _log?.Exception("ProfileManager.Restore 模块 '" + module.Id + "' 抛异常", ex);
                }
            }
        }

        /// <summary>把模块迭代器收敛为非空 module 流，避免每个调用方都写一次 null check。</summary>
        private IEnumerable<ICheatModule> EnumerateModules()
        {
            var iter = _modulesProvider();
            if (iter == null) yield break;
            foreach (var m in iter)
            {
                if (m == null) continue;
                yield return m;
            }
        }

        /// <summary>计算 user profile 数量（不含兜底 default）。</summary>
        private static int CountUserProfiles(CheatConfig cfg)
        {
            if (cfg?.Profiles == null) return 0;
            int n = 0;
            foreach (var key in cfg.Profiles.Keys)
            {
                if (!string.Equals(key, CheatConfig.DefaultProfileName, StringComparison.Ordinal))
                    n++;
            }
            return n;
        }
    }
}
