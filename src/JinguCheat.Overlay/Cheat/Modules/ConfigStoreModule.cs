using System;
using System.Collections.Generic;
using System.IO;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 配置存储模块 <c>config</c>。详见 design.md §M22 与 requirements.md R23.4 / R23.5 / R23.6 / R23.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 设计要点:
    /// <list type="bullet">
    /// <item><description><b>AvailableIn = All ∪ Menu ∪ Boot</b>:配置面板必须在任何会话状态下都可访问,
    ///     包括 Boot(SaveManager 单例尚未就绪)。这与 design.md §5 的"全局可用模块"分组一致。</description></item>
    /// <item><description><b>不直接持有 ConfigStore / ProfileManager 实例</b>:store 引用从 <see cref="CheatContext.Config"/>
    ///     注入,profile 切换委派给 <see cref="ProfileManager"/> ——后者在首次 <c>switch-profile</c> /
    ///     <c>list-profiles</c> 调用时按需懒构造,这样模块本身不强依赖于"主控构造时已经准备好 ProfileManager"
    ///     这种顺序耦合,也方便单元测试通过 <see cref="ProfileManagerOverride"/> 注入桩。</description></item>
    /// <item><description><b>op 路由</b>:5 个固定 op 与 design.md §M22 一一对应:
    ///     <list type="number">
    ///       <item><c>list-profiles</c>:返回 profile 列表 + active(R23.6)。</item>
    ///       <item><c>switch-profile</c>:委派给 <see cref="ProfileManager.SwitchProfile"/>(R23.6)。</item>
    ///       <item><c>export</c>:文件路径导出(R23.4 / R23.5)。</item>
    ///       <item><c>import</c>:文件路径导入(R23.4 / R23.5)。</item>
    ///       <item><c>reset-all</c>:清空全部模块状态恢复默认值,需 <c>args.confirm == true</c> 二次确认(R23.8)。</item>
    ///     </list></description></item>
    /// <item><description><b>reset-all 二次确认</b>:UI 端先弹"确认清空全部配置吗?"对话框,用户点"是"时
    ///     再发起 IPC 调用并带 <c>confirm: true</c>。后端缺失 confirm 直接 BAD_REQUEST,防止误触。</description></item>
    /// <item><description><b>reset-all 不仅 ResetAll(),还要让所有模块 Restore(null)</b>——
    ///     这样模块内部缓存 / 锁定状态 / 订阅事件等也回到出厂态,与"恢复默认值"语义一致。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// 模块自身不持有任何可变状态,因此 <see cref="CheatModuleBase.Snapshot"/> /
    /// <see cref="CheatModuleBase.Restore"/> 走基类默认实现(返回 null / no-op)即可。
    /// </para>
    /// </remarks>
    public sealed class ConfigStoreModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "config";

        // ---- 注入钩子(internal,供单元测试与主控注入) -----------------------

        /// <summary>
        /// 已注册模块迭代器提供者。<see cref="ProfileManager"/> 通过它把"全部 22 个模块"的
        /// <see cref="ICheatModule.Snapshot"/> / <see cref="ICheatModule.Restore"/> 串联起来。
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item><description>生产路径由 <c>JinguCheatComponent</c> 在注册本模块后赋值为
        ///   <c>() =&gt; manager.Modules</c>,从而拿到完整模块列表。</description></item>
        /// <item><description>未赋值时退化为空集合:<c>switch-profile</c> 仍可切换并标脏,
        ///   但模块状态不会被 Snapshot/Restore 回灌。这是测试场景的默认行为。</description></item>
        /// </list>
        /// </remarks>
        public Func<IEnumerable<ICheatModule>> ModulesProvider { get; set; }

        /// <summary>
        /// 直接注入 <see cref="ProfileManager"/> 实例(覆盖默认懒构造)。仅供单元测试使用,
        /// 让测试可以传入 mock 对象观察 SwitchProfile 调用。
        /// </summary>
        internal ProfileManager ProfileManagerOverride { get; set; }

        // ---- 私有状态 -----------------------------------------------------

        /// <summary>懒构造的 <see cref="ProfileManager"/>;首次 list-profiles / switch-profile 时建。</summary>
        private ProfileManager _profileManager;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "配置存储";

        /// <summary>
        /// AvailableIn = <see cref="SessionMask.All"/> ∪ <see cref="SessionMask.Menu"/> ∪ <see cref="SessionMask.Boot"/>。
        /// </summary>
        /// <remarks>
        /// 因为 <see cref="SessionMask.All"/> 已包含 <see cref="SessionMask.Menu"/>,这里写 <c>All | Menu | Boot</c>
        /// 在位运算上等价于 <c>All | Boot</c>。仍按设计文档 §M22 字面表达写出来,便于阅读对照。
        /// </remarks>
        public override SessionMask AvailableIn =>
            SessionMask.All | SessionMask.Menu | SessionMask.Boot;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.None;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols => Array.Empty<string>();

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list-profiles": return HandleListProfiles();
                case "switch-profile": return HandleSwitchProfile(req);
                case "export": return HandleExport(req);
                case "import": return HandleImport(req);
                case "reset-all": return HandleResetAll(req);
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- op: list-profiles --------------------------------------------

        private CheatResponse HandleListProfiles()
        {
            // R23.6: 列出全部 profile + 当前激活。store 未就绪也返回 default 单项,
            // 让 UI 仍能渲染面板,与 ProfileManager.ListProfiles 的兜底行为一致。
            var pm = GetProfileManager();
            if (pm == null)
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "profiles", new List<object> { CheatConfig.DefaultProfileName } },
                    { "active", CheatConfig.DefaultProfileName },
                });
            }

            var names = pm.ListProfiles();
            var arr = new List<object>(names.Count);
            for (int i = 0; i < names.Count; i++) arr.Add(names[i]);

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "profiles", arr },
                { "active", pm.ActiveProfile },
            });
        }

        // ---- op: switch-profile -------------------------------------------

        private CheatResponse HandleSwitchProfile(CheatRequest req)
        {
            // R23.6: 委派给 ProfileManager。失败原因(空名 / 上限 / 配置未加载)在 ProfileManager
            // 内部记录日志,这里向 UI 返回 BAD_REQUEST 即可——具体诊断走日志通道。
            string name = req.GetString("name");
            if (string.IsNullOrEmpty(name))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "name 不能为空");
            }

            var pm = GetProfileManager();
            if (pm == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }

            bool ok;
            try { ok = pm.SwitchProfile(name); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            if (!ok)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "switch-profile 失败: name=" + name);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "active", pm.ActiveProfile },
            });
        }

        // ---- op: export ---------------------------------------------------

        private CheatResponse HandleExport(CheatRequest req)
        {
            // R23.4 / R23.5: 把当前配置写到任意路径,UTF-8 无 BOM、原子 rename。
            // 复用 ConfigStore.Export,内部已处理目录创建与异常包装。
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 不能为空");
            }

            var store = Ctx?.Config;
            if (store == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }

            bool ok;
            try { ok = store.Export(path); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            if (!ok)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "export 失败: " + path);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "path", path },
            });
        }

        // ---- op: import ---------------------------------------------------

        private CheatResponse HandleImport(CheatRequest req)
        {
            // R23.4 / R23.5: 从外部路径读 JSON、校验 schema、覆盖当前配置并标脏(500ms 内 flush)。
            // ConfigStore.Import 内部已包含:文件存在性 / JSON 解析 / schema validate /
            // 失败回退默认配置等完整处理路径。
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 不能为空");
            }
            if (!File.Exists(path))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "源文件不存在: " + path);
            }

            var store = Ctx?.Config;
            if (store == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }

            bool ok;
            try { ok = store.Import(path); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            if (!ok)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "import 失败(文件解析 / schema 校验未通过): " + path);
            }

            // 导入完成后,重新让所有模块从新配置中 Restore。这样无论导入的是同 profile
            // 还是包含多 profile 的整文件,模块都能立即跟上 active profile 的状态。
            ApplyActiveProfileToModules();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "path", path },
                { "active", store.Current?.ActiveProfile ?? CheatConfig.DefaultProfileName },
            });
        }

        // ---- op: reset-all ------------------------------------------------

        private CheatResponse HandleResetAll(CheatRequest req)
        {
            // R23.8: 二次确认。前端先弹"确认清空全部配置吗?"对话框,用户点"是"时
            // 才会带 confirm = true 重发请求。缺失 confirm 直接 BAD_REQUEST,防止误触。
            if (!req.GetBool("confirm"))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "confirm 必须为 true");
            }

            var store = Ctx?.Config;
            if (store == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }

            try { store.ResetAll(); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            // 把模块状态全部回到默认。Restore(null) 是 ICheatModule 的契约语义,
            // 子类在收到 null/空 时应做"使用默认配置"的最小化初始化。
            ResetAllModulesToDefault();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "active", store.Current?.ActiveProfile ?? CheatConfig.DefaultProfileName },
            });
        }

        // ---- 内部辅助 -----------------------------------------------------

        /// <summary>
        /// 懒构造 <see cref="ProfileManager"/>;<see cref="Ctx"/> 或 <see cref="ConfigStore"/> 缺失则返回 null。
        /// </summary>
        private ProfileManager GetProfileManager()
        {
            if (ProfileManagerOverride != null) return ProfileManagerOverride;
            if (_profileManager != null) return _profileManager;

            var store = Ctx?.Config;
            var events = Ctx?.Events;
            if (store == null || events == null) return null;

            // modulesProvider 为 null 时给一个空集合,保证 ProfileManager 内部不抛 NullReferenceException。
            // 真正的模块清单由 JinguCheatComponent 注册后通过 ModulesProvider 注入。
            var provider = ModulesProvider ?? (() => Array.Empty<ICheatModule>());

            // ProfileManager 的 log 字段类型为 Bootstrap.TaggedLogger,Ctx.Log 是 Cheat.TaggedLogger,
            // 两者不互通——这里传 null 让内部静默吞噬异常,具体诊断走 Ctx.Log 路径(由调用方记录)。
            _profileManager = new ProfileManager(store, events, provider, log: null);
            return _profileManager;
        }

        /// <summary>
        /// 让所有已注册模块用当前 active profile 的状态做一次 Restore。仅 import 路径调用。
        /// </summary>
        private void ApplyActiveProfileToModules()
        {
            var modules = ModulesProvider?.Invoke();
            if (modules == null) return;

            var store = Ctx?.Config;
            var cfg = store?.Current;
            if (cfg?.Profiles == null) return;

            string activeName = string.IsNullOrEmpty(cfg.ActiveProfile)
                ? CheatConfig.DefaultProfileName
                : cfg.ActiveProfile;

            if (!cfg.Profiles.TryGetValue(activeName, out var profile) || profile == null) return;

            var stored = profile.Modules?.Other;
            foreach (var m in modules)
            {
                if (m == null) continue;
                string state = null;
                if (stored != null) stored.TryGetValue(m.Id, out state);
                try { m.Restore(state); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ApplyActiveProfileToModules " + m.Id, ex);
                }
            }
        }

        /// <summary>
        /// reset-all 路径:对所有模块调 <c>Restore(null)</c>,把内部状态恢复默认。
        /// 单模块 Restore 抛异常被吞,不阻塞其他模块。
        /// </summary>
        private void ResetAllModulesToDefault()
        {
            var modules = ModulesProvider?.Invoke();
            if (modules == null) return;

            foreach (var m in modules)
            {
                if (m == null) continue;
                try { m.Restore(null); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResetAllModulesToDefault " + m.Id, ex);
                }
            }
        }
    }
}
