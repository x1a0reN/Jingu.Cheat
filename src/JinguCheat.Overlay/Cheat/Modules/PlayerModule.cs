using System;
using System.Collections.Generic;
using System.Globalization;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 玩家本体模块 <c>player</c>。详见 design.md §M1 与 requirements.md R2.1–R2.9。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>10 个 op</b>:
    /// <list type="number">
    /// <item><description><c>one-key-recover</c>:把 Hp/Mp/JingLi 三项一次性恢复到满值(R2.5)。
    ///     优先调 <c>SaveData.RecoverPercent("Hp"/"Mp"/"JingLi", 100)</c>;
    ///     若反射缺失对应 enum,降级为直接读 <c>m_maxHp</c> 等并用 setter 写入。</description></item>
    /// <item><description><c>set-hp</c> / <c>set-mp</c> / <c>set-jingli</c>:写入指定 float,
    ///     按 <see cref="ResolveFloatRange"/> 钳制(R2.6)。</description></item>
    /// <item><description><c>set-tili</c>:写入指定 int,按 <see cref="ResolveIntRange"/> 钳制。</description></item>
    /// <item><description><c>lock-hp</c> / <c>lock-mp</c> / <c>lock-jingli</c> / <c>lock-tili</c>:
    ///     args.enabled → <c>ConfigStore.Player.LockXxx</c>。仅改 ConfigStore,不直接写 SaveData,
    ///     真正的写回由 <see cref="OnTick"/> 节流执行。</description></item>
    /// <item><description><c>toggle-effect-override</c>:args.effectId + args.enabled。
    ///     enabled=true 把 effectId 加入 <c>EffectOverrides</c> 表(value=null,等待 set-effect-value);
    ///     enabled=false 从表中移除。effectId 解析失败返回 BAD_REQUEST。</description></item>
    /// <item><description><c>set-effect-value</c>:args.effectId + args.value。
    ///     调 <c>SaveData.AddEffectValue(effectId, value, true)</c> 把面板属性写到目标值,
    ///     同时把 value 缓存到 EffectOverrides 表中持久化。</description></item>
    /// <item><description><c>toggle-remove-upper-bound</c>:args.enabled → <c>RemoveUpperBound</c>。
    ///     影响后续所有 set-* op 的钳制范围。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>Tick 节流</b>:基础间隔 <see cref="LockHpMpTickIntervalMs"/>(200ms,R2.1–R2.3);
    /// LockTiLi 走"内层节流",在 200ms tick 内基于 <see cref="_lastTiLiCheckMs"/> 等≥1000ms 才执行(R2.4)。
    /// </para>
    /// <para>
    /// <b>SaveData == null 静默</b>:R2.9 的硬约束。所有 op handler 与 OnTick 入口都先看
    /// <c>Ctx.Save.IsReady</c>,不可用时直接返回 / SESSION_FORBIDDEN,既不抛异常也不写日志。
    /// </para>
    /// <para>
    /// <b>状态持久化</b>:模块状态全部存放在 <see cref="ProfileConfig.Modules"/>.<see cref="PlayerConfig"/>,
    /// op 改完即调 <see cref="ConfigStore.MarkDirty"/> 触发 500ms debounce 落盘。
    /// <see cref="Snapshot"/> / <see cref="Restore"/> 把 PlayerConfig 序列化为 MiniJson 字符串,
    /// 用于 ProfileManager 切换时的整体复制(design.md §11)。
    /// </para>
    /// </remarks>
    public sealed class PlayerModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "player";

        /// <summary>基础 Tick 间隔(毫秒),与 design.md §5 一致。</summary>
        public const int LockHpMpTickIntervalMs = 200;

        /// <summary>LockTiLi 内层节流阈值(毫秒)。</summary>
        public const int LockTiLiInnerIntervalMs = 1000;

        /// <summary>默认数值钳制上限(R2.6)。</summary>
        public const float DefaultFloatMax = 999_999f;

        /// <summary>默认 int 钳制上限。</summary>
        public const int DefaultIntMax = 999_999;

        /// <summary>解除上限后的 float 钳制上限(沿用 Int32.MaxValue 与设计文档一致)。</summary>
        public const float UnboundedFloatMax = int.MaxValue;

        /// <summary>解除上限后的 int 钳制上限。</summary>
        public const int UnboundedIntMax = int.MaxValue;

        /// <summary>R2.8 列出的 9 项 EffectId 覆盖名(只读)。</summary>
        public static readonly IReadOnlyList<string> SupportedEffectIds = new[]
        {
            "Atk", "Def", "Crt", "Eva", "Move", "Speed", "HitRate", "Damage", "HealPer",
        };

        /// <summary>
        /// EffectId 枚举类型全名。生产路径是 <c>DBLoad.EffectId</c>(与 design.md §M1 / §7 一致),
        /// 单元测试通过 internal setter 注入 fake 类型名(如 <c>FakePlayerEffectId</c>),
        /// 让"effectId 解析失败"路径不依赖 Assembly-CSharp.dll。
        /// </summary>
        internal string EffectIdTypeName { get; set; } = "DBLoad.EffectId";

        // ---- 私有状态 -----------------------------------------------------

        /// <summary>
        /// LockTiLi 的"内层节流"计时器:OnTick 200ms 走一次,但只在距离上次 ≥1000ms 时
        /// 真的写 m_tiLi(R2.4)。<see cref="long.MinValue"/> 表示从未跑过。
        /// </summary>
        private long _lastTiLiCheckMs = long.MinValue;

        /// <summary>NoCost 上一帧缓存的 hp 值（仅在 NoCost 开启时写入）。</summary>
        private float _noCostBaselineHp;

        /// <summary>NoCost 上一帧缓存的 mp 值。</summary>
        private float _noCostBaselineMp;

        /// <summary>NoCost 上一帧缓存的 jingLi 值。</summary>
        private float _noCostBaselineJingLi;

        /// <summary>NoCost 上一帧缓存的 tiLi 值。</summary>
        private int _noCostBaselineTiLi;

        /// <summary>NoCost 缓存是否已写入有效基线（首帧之前为 false）。</summary>
        private bool _noCostHasBaseline;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "玩家属性";

        /// <summary>
        /// AvailableIn = Field ∪ Combat ∪ Minigame。Boot/Menu 不可用 —— SaveData 还没就绪。
        /// </summary>
        /// <remarks>
        /// 战斗中保留可写是因为 OnTick 中的"锁定"动作每帧都需要执行;真正"在战斗中改 SaveData
        /// 容易引起协程冲突"的写入操作(如一键补血)由 <c>combat</c> 模块代为下发,本模块在
        /// <see cref="ReadOnlyIn"/> 中标记 Combat,UI 端会把按钮置灰。
        /// </remarks>
        public override SessionMask AvailableIn =>
            SessionMask.Field | SessionMask.Combat | SessionMask.Minigame;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => LockHpMpTickIntervalMs;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_hp",
            "SaveData.m_mp",
            "SaveData.m_jingLi",
            "SaveData.m_tiLi",
            "SaveData.m_maxHp",
            "SaveData.m_maxMp",
            "SaveData.m_maxJingLi",
            "SaveData.RecoverPercent(2)",
            "SaveData.AddEffectValue(3)",
            "DBLoad.EffectId",
            "RecoverType",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "one-key-recover": return HandleOneKeyRecover();
                case "set-hp": return HandleSetFloat(req, "m_hp");
                case "set-mp": return HandleSetFloat(req, "m_mp");
                case "set-jingli": return HandleSetFloat(req, "m_jingLi");
                case "set-tili": return HandleSetTiLi(req);
                case "set-hp-max": return HandleSetFloat(req, "m_maxHp");
                case "set-mp-max": return HandleSetFloat(req, "m_maxMp");
                case "set-jingli-max": return HandleSetFloat(req, "m_maxJingLi");
                case "lock-hp": return HandleToggleLock(req, p => p.LockHp = req.GetBool("enabled"));
                case "lock-mp": return HandleToggleLock(req, p => p.LockMp = req.GetBool("enabled"));
                case "lock-jingli": return HandleToggleLock(req, p => p.LockJingLi = req.GetBool("enabled"));
                case "lock-tili": return HandleToggleLock(req, p => p.LockTiLi = req.GetBool("enabled"));
                case "toggle-no-cost": return HandleToggleNoCost(req);
                case "toggle-effect-override": return HandleToggleEffectOverride(req);
                case "set-effect-value": return HandleSetEffectValue(req);
                case "toggle-remove-upper-bound": return HandleToggleRemoveUpperBound(req);
                case "get-state": return HandleGetState();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- op: one-key-recover ------------------------------------------

        private CheatResponse HandleOneKeyRecover()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                // R2.9 静默语义只针对 Tick;op 入口回返 SESSION_FORBIDDEN 让 UI 知道当前不可执行。
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            // 优先走 RecoverPercent —— 走的是游戏内 RecoverType 枚举,失败时降级为直接写 maxXxx。
            // 两条路径只挑一种,避免双重写入。
            try
            {
                save.RecoverPercent("Hp", 100);
                save.RecoverPercent("Mp", 100);
                save.RecoverPercent("JingLi", 100);

                // RecoverPercent 在 enum 缺失时是静默 no-op,这里再做一次"直接写满"兜底:
                // 读 m_maxXxx → 用 setter 写到 m_xxx。读不到字段(默认 0)则不写,避免反向归零。
                ApplyMaxToCurrent(save, "m_hp", "m_maxHp");
                ApplyMaxToCurrent(save, "m_mp", "m_maxMp");
                ApplyMaxToCurrent(save, "m_jingLi", "m_maxJingLi");
            }
            catch (Exception ex)
            {
                return CheatResponse.FromException(ex);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "hp", (double)save.Hp },
                { "mp", (double)save.Mp },
                { "jingLi", (double)save.JingLi },
            });
        }

        private void ApplyMaxToCurrent(GameBridge.SaveManagerWrapper save, string curField, string maxField)
        {
            var sd = save.SaveDataObj;
            if (sd == null) return;
            float max = Ctx.Bridge.ReadField<float>(sd, maxField);
            if (max <= 0f) return;
            Ctx.Bridge.WriteFieldSync(sd, curField, max);
        }

        // ---- op: set-hp / set-mp / set-jingli ------------------------------

        private CheatResponse HandleSetFloat(CheatRequest req, string fieldName)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            // 钳制范围按当前 RemoveUpperBound 配置决定(R2.6)。
            // 支持 args.value 为 double / long / int 等多种 JSON 数值类型。
            double raw = req.GetDouble("value", double.NaN);
            if (double.IsNaN(raw))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少数值参数 value");
            }

            var range = ResolveFloatRange();
            float clamped = Clamp((float)raw, range.min, range.max);

            try
            {
                Ctx.Bridge.WriteFieldSync(save.SaveDataObj, fieldName, clamped);
            }
            catch (Exception ex)
            {
                return CheatResponse.FromException(ex);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "field", fieldName },
                { "value", (double)clamped },
                { "clamped", Math.Abs(clamped - raw) > float.Epsilon },
            });
        }

        private CheatResponse HandleSetTiLi(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            if (req.Args == null || !req.Args.ContainsKey("value"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少数值参数 value");
            }
            int raw = req.GetInt("value");
            var range = ResolveIntRange();
            int clamped = Clamp(raw, range.min, range.max);

            try { save.TiLi = clamped; }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "field", "m_tiLi" },
                { "value", (long)clamped },
                { "clamped", clamped != raw },
            });
        }

        // ---- op: lock-* / toggle-remove-upper-bound -----------------------

        private CheatResponse HandleToggleLock(CheatRequest req, Action<PlayerConfig> apply)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetPlayerConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            apply(cfg);
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "lockHp", cfg.LockHp },
                { "lockMp", cfg.LockMp },
                { "lockJingLi", cfg.LockJingLi },
                { "lockTiLi", cfg.LockTiLi },
            });
        }

        private CheatResponse HandleToggleRemoveUpperBound(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetPlayerConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            cfg.RemoveUpperBound = req.GetBool("enabled");
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "removeUpperBound", cfg.RemoveUpperBound },
            });
        }

        // ---- op: toggle-no-cost (R2.x 待补) -------------------------------

        /// <summary>
        /// 写入 <see cref="PlayerConfig.NoCost"/> 开关，由 <see cref="OnTick"/> 边沿检测实现。
        /// </summary>
        /// <remarks>
        /// 实现策略：每 200ms tick 把上一帧的 m_hp/m_mp/m_jingLi/m_tiLi 缓存下来，下一帧
        /// 检测当前值小于缓存值时把当前值写回缓存值（即"消耗被还原"）。这是 best-effort，
        /// 不会撤销已经发生的副作用（如技能冷却 / 道具消耗后的 Inventory 减项），
        /// 仅保证四项资源数值看起来"没扣"。游戏内"被动技能消耗体力"等需要后端 hook
        /// 才能完全无视的场景留作后续优化。
        /// </remarks>
        private CheatResponse HandleToggleNoCost(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetPlayerConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            cfg.NoCost = req.GetBool("enabled");
            // 重新启用时清空缓存避免误把"启用前的旧值"写回。
            if (!cfg.NoCost)
            {
                _noCostHasBaseline = false;
            }
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "noCost", cfg.NoCost },
            });
        }

        // ---- op: get-state (UI read-back) ----------------------------------

        /// <summary>
        /// 返回当前 PlayerConfig 全字段 + SaveData 实时数值。供 Web UI 启动 / Profile
        /// 切换时一次性回填面板控件，避免 UI 与后端状态偏离。
        /// </summary>
        /// <remarks>
        /// 返回结构（与 <see cref="HandleSetFloat"/> 等回包字段名保持一致，便于前端共用渲染逻辑）：
        /// <code>
        /// {
        ///   config: { lockHp, lockMp, lockJingLi, lockTiLi,
        ///             hpTargetPercent, mpTargetPercent, jingLiTargetPercent, tiLiTarget,
        ///             removeUpperBound, noCost,
        ///             effectOverrides: { Atk: 1.5, Def: null, ... } },
        ///   live:   { hp, mp, jingLi, tiLi,
        ///             maxHp, maxMp, maxJingLi },        // SaveData 未就绪时此字段缺省
        /// }
        /// </code>
        /// SaveData 未就绪不当作错误：仍返回 config 部分，<c>live</c> 缺省。这样
        /// Boot/Menu 阶段 UI 也能拉到 config 回填 toggle，不会被 SESSION_FORBIDDEN 卡住。
        /// </remarks>
        private CheatResponse HandleGetState()
        {
            var cfg = GetPlayerConfig() ?? new PlayerConfig();
            var result = new Dictionary<string, object>
            {
                { "config", SerializePlayerConfig(cfg) },
            };

            var save = Ctx?.Save;
            if (save != null && save.IsReady)
            {
                var sd = save.SaveDataObj;
                var live = new Dictionary<string, object>
                {
                    { "hp", (double)save.Hp },
                    { "mp", (double)save.Mp },
                    { "jingLi", (double)save.JingLi },
                    { "tiLi", (long)save.TiLi },
                };
                if (sd != null && Ctx?.Bridge != null)
                {
                    try { live["maxHp"] = (double)Ctx.Bridge.ReadField<float>(sd, "m_maxHp"); } catch { /* swallow */ }
                    try { live["maxMp"] = (double)Ctx.Bridge.ReadField<float>(sd, "m_maxMp"); } catch { /* swallow */ }
                    try { live["maxJingLi"] = (double)Ctx.Bridge.ReadField<float>(sd, "m_maxJingLi"); } catch { /* swallow */ }
                }
                result["live"] = live;
            }

            return CheatResponse.Ok(result);
        }

        // ---- op: toggle-effect-override / set-effect-value ----------------

        private CheatResponse HandleToggleEffectOverride(CheatRequest req)
        {
            string effectId = req.GetString("effectId");
            if (string.IsNullOrEmpty(effectId))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 effectId");
            }
            if (!IsKnownEffectId(effectId))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "未知的 effectId: " + effectId);
            }
            // 校验对应游戏 enum 是否真实存在,缺失则按 task 要求返回 BAD_REQUEST。
            if (!ResolveEffectIdEnum(effectId))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "DBLoad.EffectId." + effectId + " 不可解析");
            }

            var cfg = GetPlayerConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            if (cfg.EffectOverrides == null) cfg.EffectOverrides = new Dictionary<string, float?>();

            bool enabled = req.GetBool("enabled");
            if (enabled)
            {
                // 已存在则保留原值;不存在则置 null(等待 set-effect-value 填充)。
                if (!cfg.EffectOverrides.ContainsKey(effectId))
                {
                    cfg.EffectOverrides[effectId] = null;
                }
            }
            else
            {
                cfg.EffectOverrides.Remove(effectId);
            }
            Ctx?.Config?.MarkDirty();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "effectId", effectId },
                { "enabled", enabled },
            });
        }

        private CheatResponse HandleSetEffectValue(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            string effectId = req.GetString("effectId");
            if (string.IsNullOrEmpty(effectId))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 effectId");
            }
            if (!IsKnownEffectId(effectId))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "未知的 effectId: " + effectId);
            }
            if (!ResolveEffectIdEnum(effectId))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "DBLoad.EffectId." + effectId + " 不可解析");
            }
            if (req.Args == null || !req.Args.ContainsKey("value"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少数值参数 value");
            }
            float value = (float)req.GetDouble("value");

            // 真正写入游戏侧 m_effectDic。relative=true 与 R2.7 描述一致(目标值替换语义)。
            try { save.AddEffectValue(effectId, value, true); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            // 同步缓存到配置,便于 UI 重启后回显。
            var cfg = GetPlayerConfig();
            if (cfg != null)
            {
                if (cfg.EffectOverrides == null) cfg.EffectOverrides = new Dictionary<string, float?>();
                cfg.EffectOverrides[effectId] = value;
                Ctx?.Config?.MarkDirty();
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "effectId", effectId },
                { "value", (double)value },
            });
        }

        // ---- Tick ---------------------------------------------------------

        /// <summary>
        /// LockHp/Mp/JingLi 每 200ms 检查;LockTiLi 在外层 200ms 节奏内做 ≥1000ms 内层节流(R2.1–R2.4)。
        /// </summary>
        protected override void OnTick(long nowMs)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return; // R2.9:静默跳过,不抛异常、不写日志。

            var cfg = GetPlayerConfig();
            if (cfg == null) return;

            var sd = save.SaveDataObj;
            if (sd == null) return;

            // ---- Hp/Mp/JingLi(R2.1–R2.3)------------------------------------
            if (cfg.LockHp)
            {
                float max = Ctx.Bridge.ReadField<float>(sd, "m_maxHp");
                if (max > 0f)
                {
                    float target = ClampPercent(cfg.HpTargetPercent) * max;
                    EnsureFloatGreaterEqual(sd, "m_hp", target);
                }
            }
            if (cfg.LockMp)
            {
                float max = Ctx.Bridge.ReadField<float>(sd, "m_maxMp");
                if (max > 0f)
                {
                    float target = ClampPercent(cfg.MpTargetPercent) * max;
                    EnsureFloatGreaterEqual(sd, "m_mp", target);
                }
            }
            if (cfg.LockJingLi)
            {
                float max = Ctx.Bridge.ReadField<float>(sd, "m_maxJingLi");
                if (max > 0f)
                {
                    float target = ClampPercent(cfg.JingLiTargetPercent) * max;
                    EnsureFloatGreaterEqual(sd, "m_jingLi", target);
                }
            }

            // ---- TiLi(R2.4 内层节流 1Hz)-----------------------------------
            if (cfg.LockTiLi)
            {
                if (_lastTiLiCheckMs == long.MinValue ||
                    nowMs - _lastTiLiCheckMs >= LockTiLiInnerIntervalMs)
                {
                    _lastTiLiCheckMs = nowMs;
                    int target = cfg.TiLiTarget;
                    if (target > 0)
                    {
                        int cur = Ctx.Bridge.ReadField<int>(sd, "m_tiLi");
                        if (cur < target)
                        {
                            Ctx.Bridge.WriteFieldSync(sd, "m_tiLi", target);
                        }
                    }
                }
            }

            // ---- NoCost：边沿检测把消耗"还原"到上一帧基线 -----------------
            // 实现策略：每个 200ms tick 都更新基线，下一帧检测当前值小于基线时
            // 把当前值写回基线（即"消耗被回填"）。这是 best-effort，对"扣资源"
            // 类操作有效；对"立即生效的副作用（如冷却）"无能为力。
            if (cfg.NoCost)
            {
                float curHp = Ctx.Bridge.ReadField<float>(sd, "m_hp");
                float curMp = Ctx.Bridge.ReadField<float>(sd, "m_mp");
                float curJingLi = Ctx.Bridge.ReadField<float>(sd, "m_jingLi");
                int curTiLi = Ctx.Bridge.ReadField<int>(sd, "m_tiLi");

                if (_noCostHasBaseline)
                {
                    if (curHp < _noCostBaselineHp) Ctx.Bridge.WriteFieldSync(sd, "m_hp", _noCostBaselineHp);
                    if (curMp < _noCostBaselineMp) Ctx.Bridge.WriteFieldSync(sd, "m_mp", _noCostBaselineMp);
                    if (curJingLi < _noCostBaselineJingLi) Ctx.Bridge.WriteFieldSync(sd, "m_jingLi", _noCostBaselineJingLi);
                    if (curTiLi < _noCostBaselineTiLi) Ctx.Bridge.WriteFieldSync(sd, "m_tiLi", _noCostBaselineTiLi);
                }

                // 重新读一次（写回后的值才是新基线，避免连续 tick 之间漏接）
                _noCostBaselineHp = Ctx.Bridge.ReadField<float>(sd, "m_hp");
                _noCostBaselineMp = Ctx.Bridge.ReadField<float>(sd, "m_mp");
                _noCostBaselineJingLi = Ctx.Bridge.ReadField<float>(sd, "m_jingLi");
                _noCostBaselineTiLi = Ctx.Bridge.ReadField<int>(sd, "m_tiLi");
                _noCostHasBaseline = true;
            }
            else if (_noCostHasBaseline)
            {
                // 关闭后清缓存，避免下次启用时把旧基线写回
                _noCostHasBaseline = false;
            }
        }

        // ---- Snapshot / Restore -------------------------------------------

        /// <summary>
        /// 序列化当前激活 profile 的 PlayerConfig 为 MiniJson 字符串。
        /// <see cref="ProfileConfig.Modules"/> 不存在 / Player 字段为空时返回空串(交回基类语义"无需持久化")。
        /// </summary>
        public override string Snapshot()
        {
            var cfg = GetPlayerConfig();
            if (cfg == null) return null;
            return MiniJson.Serialize(SerializePlayerConfig(cfg));
        }

        /// <summary>
        /// 反序列化 MiniJson 字符串覆盖到当前 profile 的 PlayerConfig。
        /// null / 空串 / 解析失败一律视为"用默认配置",不抛异常。
        /// </summary>
        public override void Restore(string state)
        {
            if (string.IsNullOrEmpty(state)) return;

            object root;
            try { root = MiniJson.Deserialize(state); }
            catch { return; }

            if (!(root is IDictionary<string, object> dict)) return;

            var cfg = GetPlayerConfig();
            if (cfg == null) return;
            DeserializePlayerConfig(cfg, dict);
            Ctx?.Config?.MarkDirty();
        }

        // ---- 辅助 ---------------------------------------------------------

        /// <summary>
        /// 取当前激活 profile 的 PlayerConfig;ConfigStore / Profiles 不可用时返回 null。
        /// 必要时初始化 <see cref="ProfileConfig.Modules"/> 与 <see cref="ModuleConfigs.Player"/>,
        /// 让调用方可直接写字段。
        /// </summary>
        private PlayerConfig GetPlayerConfig()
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
            if (profile.Modules.Player == null) profile.Modules.Player = new PlayerConfig();
            return profile.Modules.Player;
        }

        private static bool IsKnownEffectId(string effectId)
        {
            for (int i = 0; i < SupportedEffectIds.Count; i++)
            {
                if (string.Equals(SupportedEffectIds[i], effectId, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>校验 <c>DBLoad.EffectId.&lt;name&gt;</c> 是否能被反射解析。</summary>
        private bool ResolveEffectIdEnum(string effectId)
        {
            if (Ctx?.Bridge == null) return false;
            // EnumValue 失败时返回 null(且记入 _knownMissing,后续短路)。
            return Ctx.Bridge.EnumValue(EffectIdTypeName, effectId) != null;
        }

        private (float min, float max) ResolveFloatRange()
        {
            var cfg = GetPlayerConfig();
            bool unbounded = cfg != null && cfg.RemoveUpperBound;
            return (0f, unbounded ? UnboundedFloatMax : DefaultFloatMax);
        }

        private (int min, int max) ResolveIntRange()
        {
            var cfg = GetPlayerConfig();
            bool unbounded = cfg != null && cfg.RemoveUpperBound;
            return (0, unbounded ? UnboundedIntMax : DefaultIntMax);
        }

        private static float ClampPercent(float percent)
        {
            // 配置允许 0~1+,不限严格上限(用户想 1.5 倍满血也合理),但下限钳到 0 防止意外负值。
            if (percent < 0f) return 0f;
            return percent;
        }

        internal static float Clamp(float value, float min, float max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        internal static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        /// <summary>
        /// 当前值小于 <paramref name="target"/> 时把 <paramref name="fieldName"/> 写回 <paramref name="target"/>。
        /// 已 ≥ target 的不写,避免触发游戏内"血量变化"事件造成 UI 闪烁。
        /// </summary>
        private void EnsureFloatGreaterEqual(object saveData, string fieldName, float target)
        {
            float current = Ctx.Bridge.ReadField<float>(saveData, fieldName);
            if (current < target)
            {
                Ctx.Bridge.WriteFieldSync(saveData, fieldName, target);
            }
        }

        // ---- Snapshot 序列化辅助 ------------------------------------------

        private static IDictionary<string, object> SerializePlayerConfig(PlayerConfig cfg)
        {
            var effects = new Dictionary<string, object>();
            if (cfg.EffectOverrides != null)
            {
                foreach (var kv in cfg.EffectOverrides)
                {
                    effects[kv.Key] = kv.Value.HasValue ? (object)(double)kv.Value.Value : null;
                }
            }
            return new Dictionary<string, object>
            {
                { "lockHp", cfg.LockHp },
                { "lockMp", cfg.LockMp },
                { "lockJingLi", cfg.LockJingLi },
                { "lockTiLi", cfg.LockTiLi },
                { "hpTargetPercent", (double)cfg.HpTargetPercent },
                { "mpTargetPercent", (double)cfg.MpTargetPercent },
                { "jingLiTargetPercent", (double)cfg.JingLiTargetPercent },
                { "tiLiTarget", (long)cfg.TiLiTarget },
                { "removeUpperBound", cfg.RemoveUpperBound },
                { "noCost", cfg.NoCost },
                { "effectOverrides", effects },
            };
        }

        private static void DeserializePlayerConfig(PlayerConfig dst, IDictionary<string, object> src)
        {
            dst.LockHp = ReadBool(src, "lockHp", dst.LockHp);
            dst.LockMp = ReadBool(src, "lockMp", dst.LockMp);
            dst.LockJingLi = ReadBool(src, "lockJingLi", dst.LockJingLi);
            dst.LockTiLi = ReadBool(src, "lockTiLi", dst.LockTiLi);
            dst.HpTargetPercent = (float)ReadDouble(src, "hpTargetPercent", dst.HpTargetPercent);
            dst.MpTargetPercent = (float)ReadDouble(src, "mpTargetPercent", dst.MpTargetPercent);
            dst.JingLiTargetPercent = (float)ReadDouble(src, "jingLiTargetPercent", dst.JingLiTargetPercent);
            dst.TiLiTarget = (int)ReadLong(src, "tiLiTarget", dst.TiLiTarget);
            dst.RemoveUpperBound = ReadBool(src, "removeUpperBound", dst.RemoveUpperBound);
            dst.NoCost = ReadBool(src, "noCost", dst.NoCost);

            if (src.TryGetValue("effectOverrides", out var rawEffects) &&
                rawEffects is IDictionary<string, object> effects)
            {
                if (dst.EffectOverrides == null) dst.EffectOverrides = new Dictionary<string, float?>();
                dst.EffectOverrides.Clear();
                foreach (var kv in effects)
                {
                    if (kv.Value == null)
                    {
                        dst.EffectOverrides[kv.Key] = null;
                    }
                    else
                    {
                        dst.EffectOverrides[kv.Key] = (float)CoerceDouble(kv.Value);
                    }
                }
            }
        }

        private static bool ReadBool(IDictionary<string, object> dict, string key, bool fallback)
        {
            if (!dict.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is bool b) return b;
            if (v is long l) return l != 0;
            if (v is double d) return Math.Abs(d) > double.Epsilon;
            if (v is string s && bool.TryParse(s, out var parsed)) return parsed;
            return fallback;
        }

        private static double ReadDouble(IDictionary<string, object> dict, string key, double fallback)
        {
            if (!dict.TryGetValue(key, out var v) || v == null) return fallback;
            return CoerceDouble(v, fallback);
        }

        private static long ReadLong(IDictionary<string, object> dict, string key, long fallback)
        {
            if (!dict.TryGetValue(key, out var v) || v == null) return fallback;
            switch (v)
            {
                case long l: return l;
                case int i: return i;
                case double d: return (long)d;
                case string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x): return x;
                default: return fallback;
            }
        }

        private static double CoerceDouble(object v, double fallback = 0d)
        {
            switch (v)
            {
                case double d: return d;
                case long l: return l;
                case int i: return i;
                case bool b: return b ? 1d : 0d;
                case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var x): return x;
                default: return fallback;
            }
        }
    }
}
