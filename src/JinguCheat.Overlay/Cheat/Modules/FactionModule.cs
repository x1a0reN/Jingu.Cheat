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
    /// 阵营 / 门派模块 <c>faction</c>。详见 design.md §M11(Faction_Module 段)与
    /// requirements.md R10.1-R10.6。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.9):
    /// <list type="bullet">
    /// <item><description><c>list</c>(R10.1 / R10.6):返回 <see cref="NpcCampTypeName"/> 枚举的全部值,
    ///     每个条目 5 字段 <c>{ campId, name, joined, memberCount, groupFavo }</c>。
    ///     <c>joined</c> 由 <see cref="SaveManagerWrapper.CampHash"/> 计算;<c>memberCount</c>
    ///     通过遍历 <see cref="SaveManagerWrapper.NpcDic"/> 按 <see cref="NpcModule.CampFieldCandidates"/>
    ///     分组计数;<c>groupFavo</c> 从 SaveData 上 <see cref="GroupFavoDicFieldCandidates"/>
    ///     第一个命中的字典中按 campId 取值。</description></item>
    /// <item><description><c>join-one</c>(R10.2):args { campId } → 把 <c>Enum.ToObject(NpcCamp, campId)</c>
    ///     装箱后调 m_campHash 集合的 <c>Add(NpcCamp)</c> 方法。</description></item>
    /// <item><description><c>leave-one</c>(R10.3):args { campId, confirm } —— <c>confirm</c> 必须为 true 才执行,
    ///     否则返回 BAD_REQUEST 并 toast 提示;调 m_campHash 的 <c>Remove(NpcCamp)</c> 方法,
    ///     同时 toast Warning "剧情可能卡死"以便用户知晓副作用。</description></item>
    /// <item><description><c>join-all</c>(R10.4):BatchOperation 包装。把 <see cref="NpcCampTypeName"/>
    ///     枚举所有值依次 <c>Add</c> 到 m_campHash,每帧推进一项。</description></item>
    /// <item><description><c>change-group-favo</c>(R10.5):args { campId, groupFavo } → 写 SaveData 上
    ///     <see cref="GroupFavoDicFieldCandidates"/> 的字典:<c>dic[campId] = groupFavo</c>。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>NpcCamp 装箱</b>:<see cref="GameBridge.GameBridge.Cache"/>.ResolveType 解析 enum 类型,
    /// 通过 <c>Enum.ToObject(NpcCamp, campId)</c> 把 IPC 收到的 int 装箱后再喂给 HashSet 反射方法,
    /// 避免 .NET 4.7.2 上 <c>HashSet&lt;NpcCamp&gt;.Add(int)</c> 因签名不匹配而 InvalidOperationException。
    /// </para>
    /// <para>
    /// <b>SaveData / CampHash 未就绪</b>:所有写入 op 在 <see cref="SaveManagerWrapper.IsReady"/>
    /// 不通过时返回 SESSION_FORBIDDEN;<c>list</c> 同样返回 SESSION_FORBIDDEN —— 没有存档读阵营列表无意义。
    /// </para>
    /// <para>
    /// <b>NpcCamp 类型缺失</b>:把 <see cref="NpcCampTypeName"/> 解析失败的情况按 R18.8 处理:
    /// 写日志 + toast Warning,所有 op 返回 REFLECTION_MISSING。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;
    /// 模块自身不做战斗判定,写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>Snapshot/Restore</b>:模块不持有可变运行期状态,走基类默认实现 —— Snapshot 返回 null,
    /// Restore no-op。memberCount 在每次 list 时即时重算,不缓存(NPC 数量级一般 &lt; 1000,单次遍历可接受)。
    /// </para>
    /// </remarks>
    public sealed class FactionModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "faction";

        /// <summary>NpcCamp 枚举类型名候选。先 <c>NpcCamp</c>,再 <c>DBLoad.NpcCamp</c>。</summary>
        public static readonly string[] NpcCampTypeNameCandidates = new[]
        {
            "NpcCamp",
            "DBLoad.NpcCamp",
        };

        /// <summary>主 NpcCamp 类型名(用于日志展示)。</summary>
        public const string NpcCampTypeName = "NpcCamp";

        /// <summary>SaveData 上"集团好感度"字典字段名候选(R10.5)。</summary>
        public static readonly string[] GroupFavoDicFieldCandidates = new[]
        {
            "m_groupFavoDic",
            "m_factionFavoDic",
            "m_campFavoDic",
        };

        // ---- 私有运行时状态 -----------------------------------------------

        /// <summary>NpcCamp 类型缓存:null + resolved=true 表示"已确认缺失"。</summary>
        private Type _campType;
        private bool _campTypeResolved;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "阵营 / 门派";

        /// <summary>
        /// AvailableIn = Field。Boot/Menu/Combat/Minigame 不在可写集。
        /// 与 design.md §5 22-module 表 faction 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_campHash",
            "NpcCamp",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list":              return HandleList();
                case "join-one":          return HandleJoinOne(req);
                case "leave-one":         return HandleLeaveOne(req);
                case "join-all":          return HandleJoinAll();
                case "change-group-favo": return HandleChangeGroupFavo(req);
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: list (R10.1 / R10.6)
        // ============================================================

        private CheatResponse HandleList()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var campType = ResolveCampType();
            if (campType == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    NpcCampTypeName + " 枚举类型不可用");
            }

            // 1) 已加入集合 → HashSet<int>(campId 序列)。
            //    HashSet<NpcCamp> 实现 IEnumerable,枚举元素为装箱 enum,IConvertible.ToInt32 即得 int。
            var joinedSet = CollectJoinedCampIds(save);

            // 2) memberCount → 遍历 m_npcDic,按 NpcInfo.m_camp / m_campHash 分组计数。
            var memberCount = CountNpcByCamp(save);

            // 3) groupFavo 字典(可能缺失)。
            var groupFavoDic = ResolveGroupFavoDic(save);

            // 4) 列出 enum 全部值。
            Array values;
            try { values = Enum.GetValues(campType); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".list Enum.GetValues", ex);
                return CheatResponse.FromException(ex);
            }

            var camps = new List<object>(values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                object boxed = values.GetValue(i);
                int campId;
                try { campId = Convert.ToInt32(boxed, CultureInfo.InvariantCulture); }
                catch { continue; }

                string name = boxed != null ? boxed.ToString() : null;
                bool joined = joinedSet.Contains(campId);
                memberCount.TryGetValue(campId, out int count);
                long? favo = TryReadGroupFavo(groupFavoDic, campId, boxed);

                camps.Add(new Dictionary<string, object>(5)
                {
                    { "campId",      (long)campId },
                    { "name",        name },
                    { "joined",      joined },
                    { "memberCount", (long)count },
                    { "groupFavo",   favo.HasValue ? (object)favo.Value : null },
                });
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count", (long)camps.Count },
                { "camps", camps },
            });
        }

        // ============================================================
        // op: join-one (R10.2)
        // ============================================================

        private CheatResponse HandleJoinOne(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("campId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 campId");
            }
            int campId = req.GetInt("campId");

            var campType = ResolveCampType();
            if (campType == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    NpcCampTypeName + " 枚举类型不可用");
            }

            object hash = save.CampHash;
            if (hash == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_campHash 不可用");
            }

            object boxed;
            try { boxed = Enum.ToObject(campType, campId); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            string strategy = TryInvokeHashSetMethod(hash, "Add", campType, boxed, out Exception err);
            if (strategy == null)
            {
                Ctx?.Log?.Exception(ModuleId + ".join-one Add", err);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "m_campHash 上未找到 Add(" + campType.Name + ") 方法");
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "campId",   (long)campId },
                { "strategy", strategy },
            });
        }

        // ============================================================
        // op: leave-one (R10.3)
        // ============================================================

        private CheatResponse HandleLeaveOne(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("campId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 campId");
            }
            // confirm 必须显式为 true,否则拒绝执行 —— 防止 UI 误触。
            if (!req.GetBool("confirm"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "confirm 必须为 true 才能退出阵营");
            }
            int campId = req.GetInt("campId");

            var campType = ResolveCampType();
            if (campType == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    NpcCampTypeName + " 枚举类型不可用");
            }

            object hash = save.CampHash;
            if (hash == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_campHash 不可用");
            }

            object boxed;
            try { boxed = Enum.ToObject(campType, campId); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            string strategy = TryInvokeHashSetMethod(hash, "Remove", campType, boxed, out Exception err);
            if (strategy == null)
            {
                Ctx?.Log?.Exception(ModuleId + ".leave-one Remove", err);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "m_campHash 上未找到 Remove(" + campType.Name + ") 方法");
            }

            // 警告用户:退出阵营可能让相关剧情触发器卡死。
            Ctx?.Events?.PushToast(
                "已退出阵营,剧情可能卡死",
                ToastLevel.Warning);

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "campId",   (long)campId },
                { "strategy", strategy },
            });
        }

        // ============================================================
        // op: join-all (R10.4) — BatchOperation
        // ============================================================

        private CheatResponse HandleJoinAll()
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
            var campType = ResolveCampType();
            if (campType == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    NpcCampTypeName + " 枚举类型不可用");
            }
            object hash = save.CampHash;
            if (hash == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_campHash 不可用");
            }

            // 解析 Add(NpcCamp):HashSet<NpcCamp> 暴露的 Add 是 ICollection<T> 显式实现的版本,
            // 反射拿到的应是公开 Add(NpcCamp) bool。这里一次性查一份,batch 内部循环调用即可。
            MethodInfo addMethod = ResolveHashSetMethod(hash, "Add", campType);
            if (addMethod == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持加入全部阵营",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "m_campHash 上未找到 Add(" + campType.Name + ") 方法");
            }

            // 物化全部 enum 值。HashSet<NpcCamp> 一般 ≤ 20 个,BatchOperation 单帧推进即可。
            Array values;
            try { values = Enum.GetValues(campType); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            var boxedList = new List<object>(values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                var v = values.GetValue(i);
                if (v != null) boxedList.Add(v);
            }
            if (boxedList.Count == 0)
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "submitted", 0L },
                });
            }

            string batchId = "faction-join-all-" + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "加入全部阵营",
                steps: JoinAllSteps(hash, addMethod, boxedList),
                total: boxedList.Count);

            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// "加入全部阵营" 批量 step 迭代器:每次 yield 推进一个 enum 值的 Add 调用,
        /// 单次失败不中止整批(写日志后继续)。
        /// </summary>
        private IEnumerator<int> JoinAllSteps(object hash, MethodInfo addMethod, List<object> boxedList)
        {
            var oneArg = new object[1];
            for (int i = 0; i < boxedList.Count; i++)
            {
                object boxed = boxedList[i];
                try
                {
                    oneArg[0] = boxed;
                    addMethod.Invoke(hash, oneArg);
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".join-all Add " + boxed, ex);
                }
                yield return i;
            }
        }

        // ============================================================
        // op: change-group-favo (R10.5)
        // ============================================================

        private CheatResponse HandleChangeGroupFavo(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("campId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 campId");
            }
            if (!req.Args.ContainsKey("groupFavo"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 groupFavo");
            }
            int campId    = req.GetInt("campId");
            int groupFavo = req.GetInt("groupFavo");

            var sd = save.SaveDataObj;
            if (sd == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            // 探测候选字典字段。命中第一个非 null 的视为有效。
            IDictionary dic = null;
            string strategy = null;
            for (int i = 0; i < GroupFavoDicFieldCandidates.Length; i++)
            {
                string name = GroupFavoDicFieldCandidates[i];
                IDictionary raw;
                try { raw = Ctx.Bridge.ReadField<IDictionary>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".change-group-favo read " + name, ex);
                    continue;
                }
                if (raw != null)
                {
                    dic = raw;
                    strategy = name;
                    break;
                }
            }
            if (dic == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持集团好感度",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 " + string.Join("/", GroupFavoDicFieldCandidates) + " 字典");
            }

            // 字典 key 类型可能是 NpcCamp(enum) 或 int,先按 enum 装箱试,失败再退回 int。
            object key = (object)campId;
            var campType = ResolveCampType();
            if (campType != null && campType.IsEnum)
            {
                try { key = Enum.ToObject(campType, campId); }
                catch { key = campId; }
            }

            try { dic[key] = groupFavo; }
            catch (Exception)
            {
                // key 类型推断失败时换 int 再试一次。
                try { dic[campId] = groupFavo; }
                catch (Exception ex) { return CheatResponse.FromException(ex); }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "campId",    (long)campId },
                { "groupFavo", (long)groupFavo },
                { "strategy",  "field:" + strategy },
            });
        }

        // ============================================================
        // 辅助:NpcCamp 类型解析
        // ============================================================

        /// <summary>
        /// 按 <see cref="NpcCampTypeNameCandidates"/> 探测 NpcCamp 枚举类型。
        /// 命中后缓存,后续 op 直接复用;失败也缓存(_resolved=true / _campType=null),
        /// 避免每次 list 都重复反射。
        /// </summary>
        private Type ResolveCampType()
        {
            if (_campTypeResolved) return _campType;
            Type t = null;
            for (int i = 0; i < NpcCampTypeNameCandidates.Length; i++)
            {
                string name = NpcCampTypeNameCandidates[i];
                try { t = Ctx?.Bridge?.Cache?.ResolveType(name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResolveCampType " + name, ex);
                    t = null;
                }
                if (t != null && t.IsEnum) break;
                t = null;
            }
            _campType = t;
            _campTypeResolved = true;
            return _campType;
        }

        // ============================================================
        // 辅助:HashSet<NpcCamp> 反射调用
        // ============================================================

        /// <summary>
        /// 探测 HashSet&lt;NpcCamp&gt; 上的 <c>Add</c> / <c>Remove</c> 方法,
        /// 形参类型为 <paramref name="campType"/>。失败返回 null。
        /// </summary>
        private static MethodInfo ResolveHashSetMethod(object hash, string methodName, Type campType)
        {
            if (hash == null || campType == null) return null;
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            try
            {
                return hash.GetType().GetMethod(
                    methodName, flags, null, new[] { campType }, null);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 用反射调 HashSet&lt;NpcCamp&gt; 上的指定方法。命中且未抛异常时返回 <c>"method:Add"</c>
        /// 这种 strategy 描述,失败返回 null 并把异常通过 <paramref name="error"/> 输出。
        /// </summary>
        private string TryInvokeHashSetMethod(
            object hash, string methodName, Type campType, object boxed, out Exception error)
        {
            error = null;
            MethodInfo mi = ResolveHashSetMethod(hash, methodName, campType);
            if (mi == null)
            {
                error = new MissingMethodException(
                    hash?.GetType().FullName ?? "<null>",
                    methodName + "(" + campType.Name + ")");
                return null;
            }
            try
            {
                mi.Invoke(hash, new[] { boxed });
                return "method:" + methodName;
            }
            catch (Exception ex)
            {
                error = ex;
                return null;
            }
        }

        // ============================================================
        // 辅助:list 数据收集
        // ============================================================

        /// <summary>
        /// 把 <see cref="SaveManagerWrapper.CampHash"/> 中的装箱 enum 元素转成 int 集合。
        /// 集合不可用 / 元素非 IConvertible 时静默跳过。
        /// </summary>
        private static HashSet<int> CollectJoinedCampIds(SaveManagerWrapper save)
        {
            var set = new HashSet<int>();
            var hash = save?.CampHash;
            if (hash == null) return set;
            foreach (var item in hash)
            {
                if (item == null) continue;
                try
                {
                    int v = Convert.ToInt32(item, CultureInfo.InvariantCulture);
                    set.Add(v);
                }
                catch
                {
                    // enum 不可转 int 的极少数情况:放弃此项即可。
                }
            }
            return set;
        }

        /// <summary>
        /// 遍历 <see cref="SaveManagerWrapper.NpcDic"/>,按
        /// <see cref="NpcModule.CampFieldCandidates"/> 探测每个 NpcInfo 的阵营字段并分组计数。
        /// NpcDic 不可用时返回空字典。
        /// </summary>
        private Dictionary<int, int> CountNpcByCamp(SaveManagerWrapper save)
        {
            var counts = new Dictionary<int, int>();
            var dic = save?.NpcDic;
            if (dic == null) return counts;

            FieldInfo cachedFi = null;
            Type cachedType = null;

            foreach (DictionaryEntry e in dic)
            {
                object info = e.Value;
                if (info == null) continue;

                // 命中第一条目时确定字段;后续 NpcInfo 类型相同,直接复用。
                if (cachedFi == null || info.GetType() != cachedType)
                {
                    cachedType = info.GetType();
                    cachedFi = ResolveFieldOnInstance(info, NpcModule.CampFieldCandidates);
                    if (cachedFi == null) return counts; // 字段全缺失:退场
                }

                object raw;
                try { raw = cachedFi.GetValue(info); }
                catch { continue; }
                if (raw == null) continue;

                int campId;
                try { campId = Convert.ToInt32(raw, CultureInfo.InvariantCulture); }
                catch { continue; }

                counts.TryGetValue(campId, out int c);
                counts[campId] = c + 1;
            }
            return counts;
        }

        /// <summary>
        /// 从 SaveData 上探测 <see cref="GroupFavoDicFieldCandidates"/> 的字典,返回首个命中的。
        /// 全缺失时返回 null。
        /// </summary>
        private IDictionary ResolveGroupFavoDic(SaveManagerWrapper save)
        {
            var sd = save?.SaveDataObj;
            if (sd == null) return null;
            for (int i = 0; i < GroupFavoDicFieldCandidates.Length; i++)
            {
                string name = GroupFavoDicFieldCandidates[i];
                IDictionary raw;
                try { raw = Ctx.Bridge.ReadField<IDictionary>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResolveGroupFavoDic " + name, ex);
                    continue;
                }
                if (raw != null) return raw;
            }
            return null;
        }

        /// <summary>
        /// 从 group favo 字典中按 campId 取值。先按 enum 装箱试,再退回 int。
        /// 字典 / key 缺失时返回 null。
        /// </summary>
        private static long? TryReadGroupFavo(IDictionary dic, int campId, object boxedEnum)
        {
            if (dic == null) return null;
            try
            {
                if (boxedEnum != null && dic.Contains(boxedEnum))
                {
                    var v = dic[boxedEnum];
                    if (v == null) return null;
                    return Convert.ToInt64(v, CultureInfo.InvariantCulture);
                }
            }
            catch
            {
                // key 类型不匹配:走 int 兜底。
            }
            try
            {
                if (dic.Contains(campId))
                {
                    var v = dic[campId];
                    if (v == null) return null;
                    return Convert.ToInt64(v, CultureInfo.InvariantCulture);
                }
            }
            catch
            {
                // 忽略:返回 null。
            }
            return null;
        }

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
    }
}
