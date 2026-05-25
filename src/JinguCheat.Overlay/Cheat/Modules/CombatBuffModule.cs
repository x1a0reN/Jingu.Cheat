using System;
using System.Collections;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 战斗 Buff / 状态控制模块 <c>combat-buff</c>。详见 design.md §M16 与 requirements.md R16。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>:
    /// <list type="bullet">
    /// <item><description><c>list-buffs</c>(R16.1):args { roleId } → 返回该 Role 的全部 BuffInfo
    ///     <c>{ id, name, type, layer, duration }</c>。Role 不存在 / m_buffs 字段缺失 → 空数组。</description></item>
    /// <item><description><c>add-buff</c>(R16.2):args { roleId, buffId, layer? = 1, duration? = 999 } →
    ///     <c>Role.AddBuff(buffId, layer, duration)</c>(异步派发)。</description></item>
    /// <item><description><c>clear-debuffs</c>(R16.3):args { roleId } → 移除该 Role 上 <c>BuffInfo.m_type</c>
    ///     枚举名以 "De" 开头的所有 BuffInfo。</description></item>
    /// <item><description><c>clear-buffs</c>(R16.4):args { roleId } → 移除该 Role 所有 buff(不区分增益/减益)。</description></item>
    /// <item><description><c>clear-control</c>(R16.5):args { roleId } → 把 6 个控制字段清掉:
    ///     <c>m_isStun</c> / <c>m_isSilence</c> / <c>m_isFear</c> / <c>m_isFreeze</c> /
    ///     <c>m_isSleep</c> / <c>m_isCharm</c> 全部 = false。</description></item>
    /// <item><description><c>add-all-control</c>(R16.6):args { roleId } → 设置 5 个控制 bool(不含 m_isCharm)
    ///     为 true,并尝试 AddBuff 添加 Stun/Silence/Freeze/Sleep/Fear 视觉 buff;buff 缺失则跳过。</description></item>
    /// <item><description><c>add-buffs-batch</c>(R16.8):args { roleId, buffIds: [int] } → 逐个 AddBuff。</description></item>
    /// <item><description><c>toggle-immune-all-debuff</c>(R16.7):args { enabled } → 写入
    ///     <see cref="CombatConfig.ImmuneAllDebuff"/>;真正的"扫描+移除"在 OnTick 内执行。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>16ms 高频 Tick</b>:仅在 <see cref="CombatConfig.ImmuneAllDebuff"/> 开启 + Combat 状态下执行。
    /// 扫描友方 Role 的 m_buffs,移除 BuffInfo.m_type.ToString().StartsWith("De") 的条目,
    /// 通过 <c>Role.RemoveBuff(buffId)</c> 异步派发实施(避免在游戏主循环之外修改集合)。
    /// </para>
    /// <para>
    /// <b>反射约定</b>:
    /// <list type="bullet">
    /// <item><description>读字段:<see cref="GameBridge.GameBridge.ReadField{T}"/> /
    ///     <see cref="ReflectionCache.ResolveField"/>。</description></item>
    /// <item><description>写字段:<see cref="GameBridge.GameBridge.WriteFieldSync"/>(立即生效,适合 6 个 bool 控制字段)。</description></item>
    /// <item><description>调方法:<see cref="GameBridge.GameBridge.Invoke"/>(异步派发,适合 AddBuff / RemoveBuff)。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>友方阵营判定</b>:复用 <see cref="CombatModule.RoleCampFieldName"/> + 当前 profile 的
    /// <see cref="CombatConfig.FriendlyCamps"/> 白名单,与 CombatModule 保持一致语义。
    /// </para>
    /// </remarks>
    public sealed class CombatBuffModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        public const string ModuleId = "combat-buff";

        public const int TickIntervalEachFrameMs = 16;

        /// <summary>R16.2 默认 layer(层数)。</summary>
        public const int DefaultBuffLayer = 1;

        /// <summary>R16.2 默认 duration(回合数)。999 表示"长效",由游戏本身的 buff 表实际生效时长决定。</summary>
        public const int DefaultBuffDuration = 999;

        /// <summary>add-all-control 写入的 5 个控制 bool 字段(不含 m_isCharm,对友方使用通常很危险)。</summary>
        public static readonly string[] AddAllControlFieldNames = new[]
        {
            "m_isStun",
            "m_isSilence",
            "m_isFear",
            "m_isFreeze",
            "m_isSleep",
        };

        /// <summary>clear-control 清除的 6 个控制 bool(包含 m_isCharm)。</summary>
        public static readonly string[] ClearControlFieldNames = new[]
        {
            "m_isStun",
            "m_isSilence",
            "m_isFear",
            "m_isFreeze",
            "m_isSleep",
            "m_isCharm",
        };

        /// <summary>add-all-control 视觉反馈用的 buff 名候选 → DBLoad.Buff 表中 buffId 解析。</summary>
        public static readonly string[] AddAllControlBuffNames = new[]
        {
            "Stun",
            "Silence",
            "Freeze",
            "Sleep",
            "Fear",
        };

        /// <summary>BuffInfo.m_type 字段名(读 enum 名时用 ToString 判断)。</summary>
        public const string BuffTypeFieldName = "m_type";

        /// <summary>BuffInfo.m_layer 字段名。</summary>
        public const string BuffLayerFieldName = "m_layer";

        /// <summary>BuffInfo.m_duration 字段名候选。</summary>
        public static readonly string[] BuffDurationFieldCandidates = new[]
        {
            "m_duration",
            "m_remainTurn",
            "m_leftTurn",
        };

        /// <summary>BuffInfo.m_name 字段名(供 list-buffs 返回 name)。</summary>
        public const string BuffNameFieldName = "m_name";

        /// <summary>Role.AddBuff 候选方法名。</summary>
        public static readonly string[] AddBuffMethodCandidates = new[]
        {
            "AddBuff",
        };

        /// <summary>Role.RemoveBuff 候选方法名。</summary>
        public static readonly string[] RemoveBuffMethodCandidates = new[]
        {
            "RemoveBuff",
        };

        /// <summary>BuffInfo.m_type 起始 "De" 字符串(R16.3 / R16.7 判定 debuff)。</summary>
        public const string DebuffPrefix = "De";

        // ---- 私有运行期状态 -----------------------------------------------

        /// <summary>避免每帧重复探测 buffId 的"已确认缺失"集合。</summary>
        private readonly HashSet<string> _missingBuffIds = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>buffName → buffId 解析缓存(命中后零开销)。</summary>
        private readonly Dictionary<string, int> _buffIdByName =
            new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>已记过"字段缺失"日志的语义键,防止每帧风暴。</summary>
        private readonly HashSet<string> _fieldMissingLogged =
            new HashSet<string>(StringComparer.Ordinal);

        /// <summary>反射代理。生命周期与 CombatModule 同款。</summary>
        internal FightProxy Fight { get; set; }

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "战斗 Buff";

        /// <inheritdoc />
        public override SessionMask AvailableIn => SessionMask.Combat;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.None;

        /// <inheritdoc />
        public override int TickIntervalMs => TickIntervalEachFrameMs;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "Fight.GamePlay",
            "Role.m_buffs",
            "Role.AddBuff(3)",
            "Role.RemoveBuff(1)",
            "BuffInfo.m_type",
            "DBLoad.Buff",
        };

        // ---- 生命周期 -----------------------------------------------------

        protected override void OnRegisterCore()
        {
            if (Fight != null) return;
            if (Ctx?.Bridge == null) return;
            try { Fight = new FightProxy(Ctx.Bridge); }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".OnRegisterCore FightProxy", ex); }
        }

        /// <summary>
        /// ImmuneAllDebuff 启用时每帧扫友方 Role.m_buffs,移除 m_type.ToString().StartsWith("De") 的条目。
        /// </summary>
        protected override void OnTick(long nowMs)
        {
            var fight = Fight;
            if (fight == null || !fight.IsActive) return;

            var cfg = GetCombatConfig();
            if (cfg == null || !cfg.ImmuneAllDebuff) return;

            if (!fight.TryReadAllRoles(out var roles) || roles == null) return;

            var friendlyCamps = ResolveFriendlyCamps();
            for (int i = 0; i < roles.Count; i++)
            {
                var role = roles[i];
                if (role == null) continue;
                if (!IsFriendlyRole(role, friendlyCamps)) continue;
                try { RemoveBuffsByPredicate(role, IsDebuff); }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".OnTick.ImmuneAllDebuff", ex); }
            }
        }

        // ---- IPC 入口 -----------------------------------------------------

        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list-buffs": return HandleListBuffs(req);
                case "add-buff": return HandleAddBuff(req);
                case "clear-debuffs": return HandleClearDebuffs(req);
                case "clear-buffs": return HandleClearBuffs(req);
                case "clear-control": return HandleClearControl(req);
                case "add-all-control": return HandleAddAllControl(req);
                case "add-buffs-batch": return HandleAddBuffsBatch(req);
                case "toggle-immune-all-debuff": return HandleToggleImmuneAllDebuff(req);
                case "get-state": return BuildCombatBuffGetState();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: list-buffs (R16.1)
        // ============================================================

        private CheatResponse HandleListBuffs(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            if (!TryGetTargetRole(req, out var role, out var err)) return err;

            var result = new List<object>();
            var buffs = ReadRoleBuffs(role);
            if (buffs != null)
            {
                foreach (var buff in buffs)
                {
                    if (buff == null) continue;
                    result.Add(BuildBuffSnapshot(buff));
                }
            }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "buffs", result },
            });
        }

        // ============================================================
        // op: add-buff (R16.2)
        // ============================================================

        private CheatResponse HandleAddBuff(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            if (!TryGetTargetRole(req, out var role, out var err)) return err;
            if (req.Args == null || !req.Args.ContainsKey("buffId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 buffId");
            }
            int buffId = req.GetInt("buffId");
            int layer = req.Args.ContainsKey("layer") ? req.GetInt("layer") : DefaultBuffLayer;
            int duration = req.Args.ContainsKey("duration") ? req.GetInt("duration") : DefaultBuffDuration;

            InvokeAddBuff(role, buffId, layer, duration);
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "buffId", (long)buffId },
                { "layer", (long)layer },
                { "duration", (long)duration },
            });
        }

        // ============================================================
        // op: clear-debuffs (R16.3)
        // ============================================================

        private CheatResponse HandleClearDebuffs(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            if (!TryGetTargetRole(req, out var role, out var err)) return err;

            int removed = RemoveBuffsByPredicate(role, IsDebuff);
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "removed", (long)removed },
            });
        }

        // ============================================================
        // op: clear-buffs (R16.4)
        // ============================================================

        private CheatResponse HandleClearBuffs(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            if (!TryGetTargetRole(req, out var role, out var err)) return err;

            int removed = RemoveBuffsByPredicate(role, _ => true);
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "removed", (long)removed },
            });
        }

        // ============================================================
        // op: clear-control (R16.5)
        // ============================================================

        private CheatResponse HandleClearControl(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            if (!TryGetTargetRole(req, out var role, out var err)) return err;

            int cleared = WriteBoolFields(role, ClearControlFieldNames, false);
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "cleared", (long)cleared },
            });
        }

        // ============================================================
        // op: add-all-control (R16.6)
        // ============================================================

        private CheatResponse HandleAddAllControl(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            if (!TryGetTargetRole(req, out var role, out var err)) return err;

            int set = WriteBoolFields(role, AddAllControlFieldNames, true);
            int buffsAdded = 0;
            for (int i = 0; i < AddAllControlBuffNames.Length; i++)
            {
                int buffId = ResolveBuffIdByName(AddAllControlBuffNames[i]);
                if (buffId <= 0) continue;
                InvokeAddBuff(role, buffId, DefaultBuffLayer, DefaultBuffDuration);
                buffsAdded++;
            }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "controlFields", (long)set },
                { "buffsAdded", (long)buffsAdded },
            });
        }

        // ============================================================
        // op: add-buffs-batch (R16.8)
        // ============================================================

        private CheatResponse HandleAddBuffsBatch(CheatRequest req)
        {
            var fight = EnsureProxy();
            if (fight == null) return CombatNotActive();
            if (!TryGetTargetRole(req, out var role, out var err)) return err;

            var list = req.GetList("buffIds");
            if (list == null || list.Count == 0)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 buffIds 数组");
            }
            int added = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var raw = list[i];
                int buffId = 0;
                if (raw is long lv) buffId = (int)lv;
                else if (raw is int iv) buffId = iv;
                else if (raw is double dv) buffId = (int)dv;
                if (buffId <= 0) continue;
                InvokeAddBuff(role, buffId, DefaultBuffLayer, DefaultBuffDuration);
                added++;
            }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "added", (long)added },
            });
        }

        // ============================================================
        // op: toggle-immune-all-debuff (R16.7)
        // ============================================================

        private CheatResponse HandleToggleImmuneAllDebuff(CheatRequest req)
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
            cfg.ImmuneAllDebuff = enabled;
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "immuneAllDebuff", enabled },
            });
        }

        // ============================================================
        // 私有辅助
        // ============================================================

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
                "当前不在战斗中,combat-buff 模块不可写");
        }

        /// <summary>
        /// 解析 args.roleId,在战斗 Role 列表中找到目标 Role。
        /// 缺失参数 / 找不到 Role 时返回 false 并赋值 <paramref name="error"/>。
        /// </summary>
        private bool TryGetTargetRole(CheatRequest req, out object role, out CheatResponse error)
        {
            role = null; error = null;
            if (req.Args == null || !req.Args.ContainsKey("roleId"))
            {
                error = CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 roleId");
                return false;
            }
            int roleId = req.GetInt("roleId");
            var fight = Fight;
            if (fight == null || !fight.TryReadAllRoles(out var roles) || roles == null)
            {
                error = CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "无法读取战斗 Role 列表");
                return false;
            }
            for (int i = 0; i < roles.Count; i++)
            {
                var r = roles[i];
                if (r == null) continue;
                for (int k = 0; k < CombatModule.RoleIdFieldCandidates.Length; k++)
                {
                    var fi = Ctx?.Bridge?.Cache?.ResolveField(r.GetType(), CombatModule.RoleIdFieldCandidates[k]);
                    if (fi == null) continue;
                    int id = Ctx.Bridge.ReadField<int>(r, CombatModule.RoleIdFieldCandidates[k]);
                    if (id == roleId)
                    {
                        role = r;
                        return true;
                    }
                }
            }
            error = CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "未找到 roleId=" + roleId);
            return false;
        }

        /// <summary>
        /// 读取 Role.m_buffs(候选 m_buffs / m_buffList);字段缺失返回 null。
        /// </summary>
        private IEnumerable ReadRoleBuffs(object role)
        {
            if (role == null) return null;
            var fieldName = ResolveFieldName(role, "buffs", CombatModule.RoleBuffsFieldCandidates);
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
        /// 物化 Role.m_buffs 为 List 后,对每条 BuffInfo 用 <paramref name="predicate"/> 判断是否需要移除。
        /// 命中条目调 <c>Role.RemoveBuff(buffId)</c> 异步派发。返回实际移除的条目数。
        /// </summary>
        /// <remarks>
        /// 之所以先拷贝列表再调 RemoveBuff:RemoveBuff 内部会修改 m_buffs 集合,直接迭代会抛
        /// InvalidOperationException。Invoke 是异步派发到主线程,本帧的"读"不会被并发写干扰。
        /// </remarks>
        private int RemoveBuffsByPredicate(object role, Func<object, bool> predicate)
        {
            if (role == null || predicate == null) return 0;
            var buffs = ReadRoleBuffs(role);
            if (buffs == null) return 0;

            var snapshot = new List<object>();
            foreach (var b in buffs)
            {
                if (b == null) continue;
                if (predicate(b)) snapshot.Add(b);
            }

            int removed = 0;
            for (int i = 0; i < snapshot.Count; i++)
            {
                int id = ReadBuffId(snapshot[i]);
                if (id <= 0) continue;
                InvokeRemoveBuff(role, id);
                removed++;
            }
            return removed;
        }

        /// <summary>BuffInfo 是否为 debuff(m_type.ToString().StartsWith("De"))。</summary>
        private bool IsDebuff(object buff)
        {
            if (buff == null) return false;
            var fi = Ctx?.Bridge?.Cache?.ResolveField(buff.GetType(), BuffTypeFieldName);
            if (fi == null) return false;
            object raw;
            try { raw = fi.GetValue(buff); }
            catch { return false; }
            if (raw == null) return false;
            string typeName = raw.ToString();
            return !string.IsNullOrEmpty(typeName) &&
                   typeName.StartsWith(DebuffPrefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// 在 <paramref name="instance"/> 上把 <paramref name="fields"/> 列出的 bool 字段
        /// 全部写为 <paramref name="value"/>,使用 WriteFieldSync(立即生效)。
        /// 字段缺失静默跳过,返回成功写入条数。
        /// </summary>
        private int WriteBoolFields(object instance, string[] fields, bool value)
        {
            if (instance == null) return 0;
            int written = 0;
            for (int i = 0; i < fields.Length; i++)
            {
                var fi = Ctx?.Bridge?.Cache?.ResolveField(instance.GetType(), fields[i]);
                if (fi == null) continue;
                try
                {
                    Ctx.Bridge.WriteFieldSync(instance, fields[i], value);
                    written++;
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".WriteBoolFields " + fields[i], ex);
                }
            }
            return written;
        }

        private void InvokeAddBuff(object role, int buffId, int layer, int duration)
        {
            if (role == null || buffId <= 0) return;
            for (int i = 0; i < AddBuffMethodCandidates.Length; i++)
            {
                try { Ctx?.Bridge?.Invoke(role, AddBuffMethodCandidates[i], buffId, layer, duration); return; }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".InvokeAddBuff " + AddBuffMethodCandidates[i], ex); }
            }
        }

        private void InvokeRemoveBuff(object role, int buffId)
        {
            if (role == null || buffId <= 0) return;
            for (int i = 0; i < RemoveBuffMethodCandidates.Length; i++)
            {
                try { Ctx?.Bridge?.Invoke(role, RemoveBuffMethodCandidates[i], buffId); return; }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".InvokeRemoveBuff " + RemoveBuffMethodCandidates[i], ex); }
            }
        }

        /// <summary>
        /// 从 DBLoad.Buff 表中按"buff name 等于 <paramref name="buffName"/>"反查 buffId。
        /// 命中后缓存,失败也写入"已确认缺失"集合避免每帧反复扫表。返回 0 表示未找到。
        /// </summary>
        private int ResolveBuffIdByName(string buffName)
        {
            if (string.IsNullOrEmpty(buffName)) return 0;
            if (_buffIdByName.TryGetValue(buffName, out var cached)) return cached;
            if (_missingBuffIds.Contains(buffName)) return 0;

            var dic = Ctx?.Catalog?.Get("DBLoad.Buff");
            if (dic == null) { _missingBuffIds.Add(buffName); return 0; }

            int found = 0;
            foreach (DictionaryEntry e in dic)
            {
                if (e.Value == null) continue;
                var fi = Ctx?.Bridge?.Cache?.ResolveField(e.Value.GetType(), BuffNameFieldName);
                if (fi == null) continue;
                object raw;
                try { raw = fi.GetValue(e.Value); }
                catch { continue; }
                string name = raw?.ToString() ?? string.Empty;
                if (string.Equals(name, buffName, StringComparison.OrdinalIgnoreCase))
                {
                    if (e.Key is int ik) found = ik;
                    else if (e.Key is long lk) found = (int)lk;
                    break;
                }
            }
            if (found == 0) _missingBuffIds.Add(buffName);
            else _buffIdByName[buffName] = found;
            return found;
        }

        /// <summary>读 BuffInfo.id;候选字段 m_id / Id / m_buffId。</summary>
        private int ReadBuffId(object buff)
        {
            if (buff == null) return 0;
            for (int i = 0; i < CombatModule.BuffIdFieldCandidates.Length; i++)
            {
                var fi = Ctx?.Bridge?.Cache?.ResolveField(buff.GetType(), CombatModule.BuffIdFieldCandidates[i]);
                if (fi == null) continue;
                int v = Ctx.Bridge.ReadField<int>(buff, CombatModule.BuffIdFieldCandidates[i]);
                if (v != 0) return v;
            }
            return 0;
        }

        private Dictionary<string, object> BuildBuffSnapshot(object buff)
        {
            int id = ReadBuffId(buff);
            string name = string.Empty;
            string typeName = string.Empty;
            int layer = 0;
            int duration = 0;
            try
            {
                var nameFi = Ctx?.Bridge?.Cache?.ResolveField(buff.GetType(), BuffNameFieldName);
                if (nameFi != null) name = nameFi.GetValue(buff)?.ToString() ?? string.Empty;

                var typeFi = Ctx?.Bridge?.Cache?.ResolveField(buff.GetType(), BuffTypeFieldName);
                if (typeFi != null) typeName = typeFi.GetValue(buff)?.ToString() ?? string.Empty;

                var layerFi = Ctx?.Bridge?.Cache?.ResolveField(buff.GetType(), BuffLayerFieldName);
                if (layerFi != null) layer = Ctx.Bridge.ReadField<int>(buff, BuffLayerFieldName);

                var durFieldName = ResolveFieldName(buff, "buffDuration", BuffDurationFieldCandidates);
                if (durFieldName != null) duration = Ctx.Bridge.ReadField<int>(buff, durFieldName);
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".BuildBuffSnapshot", ex); }

            return new Dictionary<string, object>(5)
            {
                { "id", (long)id },
                { "name", name },
                { "type", typeName },
                { "layer", (long)layer },
                { "duration", (long)duration },
            };
        }

        private HashSet<int> ResolveFriendlyCamps()
        {
            var cfg = GetCombatConfig();
            if (cfg == null || cfg.FriendlyCamps == null || cfg.FriendlyCamps.Count == 0)
            {
                return cfg == null ? new HashSet<int>() : new HashSet<int>(cfg.FriendlyCamps ?? new List<int>());
            }
            return new HashSet<int>(cfg.FriendlyCamps);
        }

        private bool IsFriendlyRole(object role, HashSet<int> friendlyCamps)
        {
            if (role == null) return false;
            if (friendlyCamps == null || friendlyCamps.Count == 0) return false;
            var fi = Ctx?.Bridge?.Cache?.ResolveField(role.GetType(), CombatModule.RoleCampFieldName);
            if (fi == null) return false;
            int camp = Ctx.Bridge.ReadField<int>(role, CombatModule.RoleCampFieldName);
            return friendlyCamps.Contains(camp);
        }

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

        /// <summary>
        /// 返回 combat-buff 模块对外暴露的 config 字段。当前仅 ImmuneAllDebuff（与 CombatConfig 共住）。
        /// </summary>
        private CheatResponse BuildCombatBuffGetState()
        {
            var cfg = GetCombatConfig() ?? new CombatConfig();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "config", new Dictionary<string, object>
                    {
                        { "immuneAllDebuff", cfg.ImmuneAllDebuff },
                    }
                },
            });
        }

        /// <summary>
        /// 在 <paramref name="instance"/> 类型上按 <paramref name="candidates"/> 顺序探测可用字段名。
        /// 全部缺失返回 null,首次失败时记一行日志。
        /// </summary>
        private string ResolveFieldName(object instance, string cacheKey, string[] candidates)
        {
            if (instance == null) return null;
            var type = instance.GetType();
            var cache = Ctx?.Bridge?.Cache;
            if (cache == null) return null;
            for (int i = 0; i < candidates.Length; i++)
            {
                var fi = cache.ResolveField(type, candidates[i]);
                if (fi != null) return candidates[i];
            }
            if (_fieldMissingLogged.Add(cacheKey))
            {
                Ctx?.Log?.Warning(ModuleId + " 字段缺失:" + cacheKey + " 候选 [" +
                                  string.Join(",", candidates) + "] 全部不存在");
            }
            return null;
        }
    }
}
