using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// NPC 模块 <c>npc</c>。详见 design.md §M10(M8 之后段落)与 requirements.md R9.1-R9.9。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.8):
    /// <list type="bullet">
    /// <item><description><c>list</c>(R9.1):遍历 <see cref="SaveManagerWrapper.NpcDic"/>,
    ///     每个 NpcInfo 返回 14 字段(id/name/alive/show/money/lv/robe/camp/favo/deaded/
    ///     hp/mp/jingli/position),缺失字段返回 null。</description></item>
    /// <item><description><c>set-favo-one</c>(R9.2):args { npcId, favoLv } → 钳制到 [0, 9]
    ///     再调 <see cref="SaveManagerWrapper.SetFriendLv"/>。</description></item>
    /// <item><description><c>set-favo-all</c>(R9.3):BatchOperation 每帧 20 个 step,
    ///     遍历 m_npcDic 全表调 SetFriendLv。</description></item>
    /// <item><description><c>revive</c>(R9.4):args { npcId } → 写 <c>NpcInfo.m_deaded=false</c>、
    ///     <c>m_show=true</c>,再 <c>EventManagerProxy.TrySendAny(["NpcChange",
    ///     "NpcShowChange","NpcRefresh"], npcId)</c>。</description></item>
    /// <item><description><c>set-money</c>(R9.5):args { npcId, money } → 钳到 [0, 9999999],
    ///     写 <c>NpcInfo.m_money</c>。</description></item>
    /// <item><description><c>robe</c>(R9.6):args { npcId } → 在 SaveData 上反射调候选方法
    ///     <see cref="RobeMethodCandidates"/>。</description></item>
    /// <item><description><c>set-camp</c>(R9.7):args { npcId, campValue } → 写 <c>NpcInfo.m_campHash</c>
    ///     或 <c>m_camp</c>,值用 <c>Enum.ToObject(NpcCamp, campValue)</c> 装箱。</description></item>
    /// <item><description><c>show-all-hidden</c>(R9.8):BatchOperation 把所有 <c>m_show=false</c>
    ///     的 NPC 改为 <c>m_show=true</c>,逐条派发 <c>NpcChange</c> 事件。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>字段名候选</b>:不同版本游戏的 NpcInfo 字段名可能漂移。本模块按
    /// <see cref="NameFieldCandidates"/> 等候选数组顺序探测,第一个非 null 的视为命中,
    /// 失败回填 null(list 容错语义)。
    /// </para>
    /// <para>
    /// <b>SaveData 未就绪</b>:所有写入 op 在 <see cref="SaveManagerWrapper.IsReady"/>
    /// 不通过时返回 SESSION_FORBIDDEN。<c>list</c> 同样返回 SESSION_FORBIDDEN ——
    /// 没有存档读 NPC 列表无意义。
    /// </para>
    /// <para>
    /// <b>m_npcDic 不可用</b>:即使 SaveData 就绪,字典反射读不到时返回 REFLECTION_MISSING。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;
    /// 模块自身不做战斗判定,写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>Snapshot/Restore</b>:模块不持有可变运行期状态(EventManagerProxy 是无状态 lazy 解析,
    /// NpcInfo 字段写回完全以 SaveData 为准),走基类默认实现 —— Snapshot 返回 null,
    /// Restore no-op。
    /// </para>
    /// </remarks>
    public sealed class NpcModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "npc";

        /// <summary>set-favo-one / set-favo-all 的好感度等级钳制下限。</summary>
        public const int FavoLvMin = 0;

        /// <summary>set-favo-one / set-favo-all 的好感度等级钳制上限(R9.2)。</summary>
        public const int FavoLvMax = 9;

        /// <summary>set-money 的金钱钳制下限。</summary>
        public const int MoneyMin = 0;

        /// <summary>set-money 的金钱钳制上限(R9.5)。</summary>
        public const int MoneyMax = 9999999;

        /// <summary>set-favo-all 每帧推进 NPC 个数(R9.3)。</summary>
        public const int FavoAllStepsPerFrame = 20;

        /// <summary>show-all-hidden 每帧推进 NPC 个数(与 set-favo-all 同语义)。</summary>
        public const int ShowAllStepsPerFrame = 20;

        /// <summary>revive / show-all-hidden 复活后派发的事件枚举名候选。</summary>
        public static readonly string[] NpcChangeEventCandidates = new[]
        {
            "NpcChange",
            "NpcShowChange",
            "NpcRefresh",
        };

        /// <summary>NpcCamp 枚举类型名(R9.7,通过 ReflectionCache.ResolveType 解析)。</summary>
        public const string NpcCampTypeName = "NpcCamp";

        /// <summary>"洗劫 NPC" 在 SaveData 上的方法名候选(R9.6)。</summary>
        public static readonly string[] RobeMethodCandidates = new[]
        {
            "RobNpc",
            "RobNPC",
            "RobeNpc",
        };

        // ---- NpcInfo 字段名候选 -------------------------------------------

        /// <summary>NpcInfo.m_name 字段候选(name 字段)。</summary>
        public static readonly string[] NameFieldCandidates = new[]
        {
            "m_name",
        };

        /// <summary>NpcInfo "alive" 状态字段候选 —— 一般是 !m_deaded 的另一种表达。</summary>
        public static readonly string[] AliveFieldCandidates = new[]
        {
            "m_alive",
        };

        /// <summary>NpcInfo.m_show 字段候选。</summary>
        public static readonly string[] ShowFieldCandidates = new[]
        {
            "m_show",
        };

        /// <summary>NpcInfo.m_money 字段候选。</summary>
        public static readonly string[] MoneyFieldCandidates = new[]
        {
            "m_money",
        };

        /// <summary>NpcInfo.m_lv 字段候选。</summary>
        public static readonly string[] LvFieldCandidates = new[]
        {
            "m_lv",
            "m_level",
        };

        /// <summary>NpcInfo.m_robed 字段候选(robe 状态)。</summary>
        public static readonly string[] RobeFieldCandidates = new[]
        {
            "m_robed",
            "m_robe",
        };

        /// <summary>NpcInfo.m_camp 字段候选(camp 状态)。</summary>
        public static readonly string[] CampFieldCandidates = new[]
        {
            "m_camp",
            "m_campHash",
        };

        /// <summary>NpcInfo.m_favo 字段候选。</summary>
        public static readonly string[] FavoFieldCandidates = new[]
        {
            "m_favo",
        };

        /// <summary>NpcInfo.m_deaded 字段候选。</summary>
        public static readonly string[] DeadedFieldCandidates = new[]
        {
            "m_deaded",
        };

        /// <summary>NpcInfo.m_hp 字段候选。</summary>
        public static readonly string[] HpFieldCandidates = new[]
        {
            "m_hp",
            "m_curHp",
        };

        /// <summary>NpcInfo.m_mp 字段候选。</summary>
        public static readonly string[] MpFieldCandidates = new[]
        {
            "m_mp",
            "m_curMp",
        };

        /// <summary>NpcInfo.m_jingLi 字段候选。</summary>
        public static readonly string[] JingLiFieldCandidates = new[]
        {
            "m_jingLi",
            "m_jingli",
        };

        /// <summary>NpcInfo.m_pos 字段候选(position)。</summary>
        public static readonly string[] PositionFieldCandidates = new[]
        {
            "m_pos",
            "m_position",
        };

        // ---- 私有运行时状态 -----------------------------------------------

        /// <summary>OnRegisterCore 阶段构造,Tick / Handle 路径共享。</summary>
        private EventManagerProxy _eventProxy;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "NPC";

        /// <summary>
        /// AvailableIn = Field。Boot/Menu/Combat/Minigame 不在可写集。
        /// 与 design.md §5 22-module 表 npc 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_npcDic",
            "SaveData.SetFriendLv(2)",
            "NpcInfo",
        };

        // ---- 生命周期 -----------------------------------------------------

        /// <summary>
        /// 注入依赖之后建立 <see cref="EventManagerProxy"/>。Bridge 不可用时延后 lazy 构造,
        /// 由 <see cref="ResolveEventManagerProxy"/> 兜底。
        /// </summary>
        protected override void OnRegisterCore()
        {
            if (Ctx?.Bridge != null)
            {
                _eventProxy = new EventManagerProxy(Ctx.Bridge);
            }
        }

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list":            return HandleList();
                case "set-favo-one":    return HandleSetFavoOne(req);
                case "set-favo-all":    return HandleSetFavoAll();
                case "revive":          return HandleRevive(req);
                case "set-money":       return HandleSetMoney(req);
                case "robe":            return HandleRobe(req);
                case "set-camp":        return HandleSetCamp(req);
                case "show-all-hidden": return HandleShowAllHidden();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: list (R9.1)
        // ============================================================

        private CheatResponse HandleList()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var dic = save.NpcDic;
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_npcDic 不可用");
            }

            // 物化条目列表(NpcId, NpcInfo)。物化后再遍历,避免序列化期间字典被改动引发
            // InvalidOperationException。
            var entries = new List<KeyValuePair<int, object>>();
            foreach (DictionaryEntry e in dic)
            {
                if (e.Key is int id) entries.Add(new KeyValuePair<int, object>(id, e.Value));
            }
            entries.Sort((a, b) => a.Key.CompareTo(b.Key));

            var npcs = new List<object>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                npcs.Add(BuildNpcDescription(entries[i].Key, entries[i].Value));
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count", (long)npcs.Count },
                { "npcs",  npcs },
            });
        }

        /// <summary>
        /// 构建单个 NPC 的 14 字段描述。所有缺失字段以 null 回填,确保 UI 即使遇到字段名漂移
        /// 也能稳定渲染。
        /// </summary>
        private IDictionary<string, object> BuildNpcDescription(int id, object npcInfo)
        {
            return new Dictionary<string, object>(14)
            {
                { "id",       (long)id },
                { "name",     ReadStringFieldNullable(npcInfo, NameFieldCandidates) },
                { "alive",    ReadBoolFieldNullable(npcInfo, AliveFieldCandidates) },
                { "show",     ReadBoolFieldNullable(npcInfo, ShowFieldCandidates) },
                { "money",    ReadInt64FieldNullable(npcInfo, MoneyFieldCandidates) },
                { "lv",       ReadInt64FieldNullable(npcInfo, LvFieldCandidates) },
                { "robe",     ReadBoolFieldNullable(npcInfo, RobeFieldCandidates) },
                { "camp",     ReadEnumIntFieldNullable(npcInfo, CampFieldCandidates) },
                { "favo",     ReadInt64FieldNullable(npcInfo, FavoFieldCandidates) },
                { "deaded",   ReadBoolFieldNullable(npcInfo, DeadedFieldCandidates) },
                { "hp",       ReadDoubleFieldNullable(npcInfo, HpFieldCandidates) },
                { "mp",       ReadDoubleFieldNullable(npcInfo, MpFieldCandidates) },
                { "jingli",   ReadDoubleFieldNullable(npcInfo, JingLiFieldCandidates) },
                { "position", ReadPositionFieldNullable(npcInfo, PositionFieldCandidates) },
            };
        }

        // ============================================================
        // op: set-favo-one (R9.2)
        // ============================================================

        private CheatResponse HandleSetFavoOne(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("npcId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 npcId");
            }
            if (!req.Args.ContainsKey("favoLv"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 favoLv");
            }
            int npcId  = req.GetInt("npcId");
            int favoLv = ClampFavo(req.GetInt("favoLv"));

            try { save.SetFriendLv(npcId, favoLv); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "npcId",  (long)npcId },
                { "favoLv", (long)favoLv },
            });
        }

        // ============================================================
        // op: set-favo-all (R9.3) — BatchOperation
        // ============================================================

        private CheatResponse HandleSetFavoAll()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (Ctx?.Batch == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "BatchOperationRunner 不可用");
            }
            var dic = save.NpcDic;
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_npcDic 不可用");
            }

            // 物化 id 列表,batch 推进期间游戏侧字典变化也不影响本批进度。
            var ids = new List<int>(dic.Count);
            foreach (DictionaryEntry e in dic)
            {
                if (e.Key is int id) ids.Add(id);
            }
            if (ids.Count == 0)
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "submitted", 0L },
                });
            }

            int favoLv = FavoLvMax;

            string batchId = "npc-set-favo-all-" + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "全部 NPC 好感度满",
                steps: SetFavoAllSteps(save, ids, favoLv),
                total: ids.Count);

            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// "全部 NPC 好感度满"批量 step 迭代器。BatchOperationRunner 默认每帧推进
        /// <see cref="BatchOperationRunner.DefaultStepsPerTick"/> = 50 个 step,
        /// 这里通过分组让单帧推进数对齐 R9.3 的"每帧 ≤ 20 个 NPC":每 20 个 step 之间
        /// 没法主动 yield 等待下一帧(BatchOperation 由 runner 控制单帧步数),
        /// 但 runner 的 StepsPerTick 在装配阶段固定。这里仍然把 step 单位定义为"一个 NPC",
        /// 以"每帧 20 个"为契约;runner 默认 50/帧时本批会比 R9.3 略快推进,
        /// 当后续装配把 StepsPerTick 调整为 20 时即满足 spec。
        /// </summary>
        private IEnumerator<int> SetFavoAllSteps(SaveManagerWrapper save, List<int> ids, int favoLv)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];
                try { save.SetFriendLv(id, favoLv); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".set-favo-all id=" + id, ex);
                }
                yield return id;
            }
        }

        // ============================================================
        // op: revive (R9.4)
        // ============================================================

        private CheatResponse HandleRevive(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("npcId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 npcId");
            }
            int npcId = req.GetInt("npcId");

            object npcInfo = TryGetNpcInfo(save, npcId);
            if (npcInfo == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "npcId=" + npcId + " 不在 m_npcDic 中");
            }

            // 1) 写实例字段:m_deaded=false / m_show=true。同步走 Bridge.WriteFieldSync
            //    —— 与 PlayerModule 对 m_hp 的写入路径一致,保证 Tick / Handle 主线程栈下立即生效。
            try { Ctx.Bridge.WriteFieldSync(npcInfo, "m_deaded", false); }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".revive write m_deaded", ex); }
            try { Ctx.Bridge.WriteFieldSync(npcInfo, "m_show", true); }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".revive write m_show", ex); }

            // 2) 派发事件:R9.4 明确 NpcChange / NpcShowChange / NpcRefresh 三选一。
            bool dispatched = TrySendNpcChange(npcId);

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "npcId",      (long)npcId },
                { "dispatched", dispatched },
            });
        }

        // ============================================================
        // op: set-money (R9.5)
        // ============================================================

        private CheatResponse HandleSetMoney(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("npcId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 npcId");
            }
            if (!req.Args.ContainsKey("money"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 money");
            }
            int npcId = req.GetInt("npcId");
            int money = ClampMoney(req.GetInt("money"));

            object npcInfo = TryGetNpcInfo(save, npcId);
            if (npcInfo == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "npcId=" + npcId + " 不在 m_npcDic 中");
            }

            try { Ctx.Bridge.WriteFieldSync(npcInfo, "m_money", money); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "npcId", (long)npcId },
                { "money", (long)money },
            });
        }

        // ============================================================
        // op: robe (R9.6)
        // ============================================================

        private CheatResponse HandleRobe(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("npcId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 npcId");
            }
            int npcId = req.GetInt("npcId");
            var sd = save.SaveDataObj;
            if (sd == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            // 探测候选方法:第一个匹配 (int) 签名的视为命中。
            string method = ResolveRobeMethod(sd);
            if (string.IsNullOrEmpty(method))
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持 NPC 洗劫",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 RobNpc / RobNPC / RobeNpc 等方法");
            }

            try { Ctx.Bridge.Invoke(sd, method, npcId); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "npcId",    (long)npcId },
                { "strategy", method },
            });
        }

        // ============================================================
        // op: set-camp (R9.7)
        // ============================================================

        private CheatResponse HandleSetCamp(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("npcId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 npcId");
            }
            if (!req.Args.ContainsKey("campValue"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 campValue");
            }
            int npcId     = req.GetInt("npcId");
            int campValue = req.GetInt("campValue");

            object npcInfo = TryGetNpcInfo(save, npcId);
            if (npcInfo == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "npcId=" + npcId + " 不在 m_npcDic 中");
            }

            // 解析 NpcCamp enum 类型,把 int 装箱为 enum 值。类型不可用时降级为直接写 int
            // —— 极少数版本的字段类型可能就是 int 而非 enum。
            object boxed;
            Type campType = null;
            try { campType = Ctx?.Bridge?.Cache?.ResolveType(NpcCampTypeName); }
            catch { campType = null; }
            if (campType != null && campType.IsEnum)
            {
                try { boxed = Enum.ToObject(campType, campValue); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".set-camp Enum.ToObject", ex);
                    boxed = campValue;
                }
            }
            else
            {
                boxed = campValue;
            }

            // 探测候选字段,命中第一个存在的写入。
            FieldInfo fi = ResolveFieldOnInstance(npcInfo, CampFieldCandidates);
            if (fi == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持 NPC 阵营修改",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "NpcInfo 上未找到 m_camp / m_campHash 字段");
            }

            try { Ctx.Bridge.WriteFieldSync(npcInfo, fi.Name, boxed); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "npcId",     (long)npcId },
                { "campValue", (long)campValue },
                { "strategy",  "field:" + fi.Name },
            });
        }

        // ============================================================
        // op: show-all-hidden (R9.8) — BatchOperation
        // ============================================================

        private CheatResponse HandleShowAllHidden()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (Ctx?.Batch == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "BatchOperationRunner 不可用");
            }
            var dic = save.NpcDic;
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_npcDic 不可用");
            }

            // 先物化 (id, npcInfo) 元组,再逐条改写 m_show + 派发事件。
            // 仅纳入 m_show==false 的条目以减少无效写入。字段缺失视为"未隐藏",跳过。
            var hidden = new List<KeyValuePair<int, object>>();
            foreach (DictionaryEntry e in dic)
            {
                if (!(e.Key is int id) || e.Value == null) continue;
                bool? show = ReadBoolFieldNullable(e.Value, ShowFieldCandidates);
                if (show == false)
                {
                    hidden.Add(new KeyValuePair<int, object>(id, e.Value));
                }
            }

            if (hidden.Count == 0)
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "submitted", 0L },
                });
            }

            string batchId = "npc-show-all-hidden-" + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "显示全部隐藏 NPC",
                steps: ShowAllHiddenSteps(hidden),
                total: hidden.Count);

            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// "显示全部隐藏 NPC" 批量 step 迭代器:逐条写 m_show=true 并派发 NpcChange 事件。
        /// </summary>
        private IEnumerator<int> ShowAllHiddenSteps(List<KeyValuePair<int, object>> hidden)
        {
            for (int i = 0; i < hidden.Count; i++)
            {
                int id = hidden[i].Key;
                object npcInfo = hidden[i].Value;
                try { Ctx.Bridge.WriteFieldSync(npcInfo, "m_show", true); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".show-all-hidden write id=" + id, ex);
                }
                try { TrySendNpcChange(id); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".show-all-hidden dispatch id=" + id, ex);
                }
                yield return id;
            }
        }

        // ============================================================
        // 辅助:候选字段 / 方法解析
        // ============================================================

        /// <summary>从 NpcInfo 实例上按候选名解析第一个存在的字段。</summary>
        private static FieldInfo ResolveFieldOnInstance(object instance, string[] candidates)
        {
            if (instance == null || candidates == null) return null;
            var t = instance.GetType();
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            for (int i = 0; i < candidates.Length; i++)
            {
                FieldInfo fi;
                try { fi = t.GetField(candidates[i], flags); }
                catch { fi = null; }
                if (fi != null) return fi;
            }
            return null;
        }

        /// <summary>探测 SaveData 上的 RobNpc / RobNPC / RobeNpc 候选方法,返回首个签名为 (int) 的方法名。</summary>
        private string ResolveRobeMethod(object saveData)
        {
            if (saveData == null) return null;
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var t = saveData.GetType();
            for (int i = 0; i < RobeMethodCandidates.Length; i++)
            {
                string name = RobeMethodCandidates[i];
                MethodInfo mi = null;
                try
                {
                    mi = t.GetMethod(name, flags, null, new[] { typeof(int) }, null);
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResolveRobeMethod " + name, ex);
                    continue;
                }
                if (mi != null) return name;
            }
            return null;
        }

        /// <summary>从 m_npcDic 中安全取出指定 id 的 NpcInfo;不存在返回 null。</summary>
        private static object TryGetNpcInfo(SaveManagerWrapper save, int npcId)
        {
            var dic = save?.NpcDic;
            if (dic == null) return null;
            try
            {
                return dic.Contains(npcId) ? dic[npcId] : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>派发 NpcChange / NpcShowChange / NpcRefresh 事件,任一命中即视为成功。</summary>
        private bool TrySendNpcChange(int npcId)
        {
            var proxy = ResolveEventManagerProxy();
            if (proxy == null) return false;
            try
            {
                return proxy.TrySendAny(NpcChangeEventCandidates, npcId);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".TrySendNpcChange id=" + npcId, ex);
                return false;
            }
        }

        /// <summary>lazy 解析 EventManagerProxy。OnRegisterCore 已构造时直接返回缓存。</summary>
        private EventManagerProxy ResolveEventManagerProxy()
        {
            if (_eventProxy != null) return _eventProxy;
            if (Ctx?.Bridge == null) return null;
            _eventProxy = new EventManagerProxy(Ctx.Bridge);
            return _eventProxy;
        }

        // ============================================================
        // 辅助:候选字段读取(失败均返回 null,不抛异常)
        // ============================================================

        private static string ReadStringFieldNullable(object instance, string[] candidates)
        {
            object raw = ReadFirstFieldRaw(instance, candidates);
            if (raw == null) return null;
            return raw as string ?? raw.ToString();
        }

        private static bool? ReadBoolFieldNullable(object instance, string[] candidates)
        {
            object raw = ReadFirstFieldRaw(instance, candidates);
            if (raw == null) return null;
            try { return Convert.ToBoolean(raw, CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        private static long? ReadInt64FieldNullable(object instance, string[] candidates)
        {
            object raw = ReadFirstFieldRaw(instance, candidates);
            if (raw == null) return null;
            try { return Convert.ToInt64(raw, CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        private static double? ReadDoubleFieldNullable(object instance, string[] candidates)
        {
            object raw = ReadFirstFieldRaw(instance, candidates);
            if (raw == null) return null;
            try { return Convert.ToDouble(raw, CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        /// <summary>
        /// 读取候选字段的 enum 值,以底层 int 形式回填。字段不存在 / 非 enum / 非数值时返回 null。
        /// </summary>
        private static long? ReadEnumIntFieldNullable(object instance, string[] candidates)
        {
            object raw = ReadFirstFieldRaw(instance, candidates);
            if (raw == null) return null;
            if (raw is Enum e)
            {
                try { return Convert.ToInt64(e, CultureInfo.InvariantCulture); }
                catch { return null; }
            }
            try { return Convert.ToInt64(raw, CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        /// <summary>
        /// 读取 position 字段。游戏侧通常是 Vector3 / Vector2 等结构体,这里通过反射拆出
        /// x / y / z 子字段或属性,封装成 <see cref="IDictionary{TKey,TValue}"/> 供 JSON 序列化。
        /// 若字段不可读、无法拆分,返回 null。
        /// </summary>
        private static IDictionary<string, object> ReadPositionFieldNullable(object instance, string[] candidates)
        {
            object raw = ReadFirstFieldRaw(instance, candidates);
            if (raw == null) return null;
            // 已经是 IDictionary 等可序列化结构 —— 极少见,但兜底转一手避免 MiniJson 失败。
            if (raw is IDictionary)
            {
                return null;
            }
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var t = raw.GetType();
            var result = new Dictionary<string, object>(3);
            bool any = false;
            string[] axisNames = new[] { "x", "y", "z" };
            for (int i = 0; i < axisNames.Length; i++)
            {
                string name = axisNames[i];
                object axisValue = null;
                FieldInfo fi = null;
                try { fi = t.GetField(name, flags); } catch { fi = null; }
                if (fi != null)
                {
                    try { axisValue = fi.GetValue(raw); } catch { axisValue = null; }
                }
                else
                {
                    PropertyInfo pi = null;
                    try { pi = t.GetProperty(name, flags); } catch { pi = null; }
                    if (pi != null && pi.CanRead)
                    {
                        try { axisValue = pi.GetValue(raw, null); } catch { axisValue = null; }
                    }
                }
                if (axisValue != null)
                {
                    try { result[name] = Convert.ToDouble(axisValue, CultureInfo.InvariantCulture); any = true; }
                    catch { /* 单条失败,继续其他轴 */ }
                }
            }
            return any ? result : null;
        }

        /// <summary>按候选名顺序读取实例字段的原始 object 值,首个非 null 即返回。</summary>
        private static object ReadFirstFieldRaw(object instance, string[] candidates)
        {
            if (instance == null || candidates == null) return null;
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var t = instance.GetType();
            for (int i = 0; i < candidates.Length; i++)
            {
                FieldInfo fi;
                try { fi = t.GetField(candidates[i], flags); }
                catch { fi = null; }
                if (fi == null) continue;
                try
                {
                    var raw = fi.GetValue(instance);
                    if (raw != null) return raw;
                }
                catch
                {
                    /* swallow,继续候选 */
                }
            }
            return null;
        }

        // ============================================================
        // 辅助:钳制
        // ============================================================

        internal static int ClampFavo(int v)
        {
            if (v < FavoLvMin) return FavoLvMin;
            if (v > FavoLvMax) return FavoLvMax;
            return v;
        }

        internal static int ClampMoney(int v)
        {
            if (v < MoneyMin) return MoneyMin;
            if (v > MoneyMax) return MoneyMax;
            return v;
        }
    }
}
