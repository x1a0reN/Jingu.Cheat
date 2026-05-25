using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 武学模块 <c>wuxue</c>。详见 design.md §M7 与 requirements.md R4.1–R4.9。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.5):
    /// <list type="bullet">
    /// <item><description><c>list</c>(R4.1):列出所有武学(按 <c>DBLoad.WuXue</c> 表 + <c>SaveData.m_wuXueExpDic</c>
    ///     已学进度),返回 <c>{ items: [{ id, name, type, exp, learned, equipped }] }</c>。</description></item>
    /// <item><description><c>unlock-all</c>(R4.2):BatchOperation,遍历 <c>DBLoad.WuXue</c> 全表,
    ///     逐个调 <c>SaveData.LearnWuXue(wuxueId)</c>(候选名 <c>LearnWuXue</c> / <c>UnlockWuXue</c>)。</description></item>
    /// <item><description><c>set-exp</c>(R4.3):args { wuxueId, exp } 直接写 <c>m_wuXueExpDic[wuxueId] = exp</c>,
    ///     钳制到 <c>[0, 999999]</c>。</description></item>
    /// <item><description><c>max-learned</c>(R4.4):把 <c>m_wuXueExpDic</c> 中已存在的 key 全部设为最大值。</description></item>
    /// <item><description><c>unlock-actives</c>(R4.5):BatchOperation,遍历"主动技"类型武学(type != Passive)调
    ///     <c>LearnWuXue</c>。</description></item>
    /// <item><description><c>unlock-passives</c>(R4.6):BatchOperation,遍历"被动技"类型武学调
    ///     <c>LearnWuXue</c>。</description></item>
    /// <item><description><c>equip-active</c>(R4.7):args { wuxueId },先读
    ///     <c>DBLoad.WuXue.Get(wuxueId).m_type(WuXueType)</c>,根据类型路由 ——
    ///     主动技 → <c>SaveData.EquipActive(wuxueId)</c>,被动技 → <c>SaveData.EquipPassive(wuxueId)</c>;
    ///     满栏由游戏方法自身报错,捕获后 toast 反馈"主动技/被动技栏位已满"。</description></item>
    /// <item><description><c>equip-passive</c>(R4.8):args { wuxueId } 调 <c>SaveData.EquipPassive(wuxueId)</c>。</description></item>
    /// <item><description><c>read-all-secrets</c>(R4.9):把所有 WuXue/DanFang/DaZao 的"已读秘籍"集合填满,
    ///     候选字段按顺序探测(<see cref="ReadWuXueFieldCandidates"/> 等)。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>WuXueType 路由约定</b>:游戏内 <c>WuXueType</c> 枚举包括 拳/刀/剑/枪/暗器/琴 等主动兵器型 +
    /// <c>Passive</c> 被动型。本模块的判定方式为:把 <c>WuXueData.m_type</c> 字段读出来后调
    /// <see cref="object.ToString"/>,若结果(忽略大小写)等于 <see cref="PassiveTypeName"/> 视为被动技,
    /// 其余一律视为主动技。
    /// </para>
    /// <para>
    /// <b>方法名候选</b>:不同版本游戏在"学习一招武学"上的方法名可能漂移,优先 <c>LearnWuXue</c>,
    /// 缺失则尝试 <c>UnlockWuXue</c>;两者都不可用 → 返回 REFLECTION_MISSING + toast,模块降级。
    /// </para>
    /// <para>
    /// <b>SaveData == null 静默</b>:写入 op 在 <see cref="SaveManagerWrapper.IsReady"/> = false 时返回
    /// SESSION_FORBIDDEN;<c>list</c> 路径仍允许返回 catalog 全表(exp / learned / equipped 全 0),
    /// 与 EquipmentModule.list 一致的"无存档时仍可看图鉴"语义。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;
    /// 模块自身不做战斗判定,写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>持久化</b>:本模块自身没有需要长期保存的运行期可变状态(<see cref="WuXueConfig.DefaultExpValue"/>
    /// 已在 ConfigStore 里管),<see cref="Snapshot"/> 走基类默认 null。
    /// </para>
    /// </remarks>
    public sealed class WuXueModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "wuxue";

        /// <summary>武学静态表名(R4.1 list 与 R4.2 unlock-all)。</summary>
        public const string WuXueTableName = "DBLoad.WuXue";

        /// <summary>丹方静态表名(R4.9 read-all-secrets)。</summary>
        public const string DanFangTableName = "DBLoad.DanFang";

        /// <summary>锻造静态表名(R4.9 read-all-secrets)。</summary>
        public const string DaZaoTableName = "DBLoad.DaZao";

        /// <summary>SaveData 上承载已学武学经验的字典字段名(R4.3 / R4.4)。</summary>
        public const string WuXueExpDicFieldName = "m_wuXueExpDic";

        /// <summary>武学经验钳制下限(R4.3)。</summary>
        public const int ExpMin = 0;

        /// <summary>武学经验钳制上限,与 <c>WuXueConfig.DefaultExpValue</c> 默认值同步(R4.3 / R4.4)。</summary>
        public const int ExpMax = 999999;

        /// <summary>装备主动技方法名(R4.7)。</summary>
        public const string EquipActiveMethodName = "EquipActive";

        /// <summary>装备被动技方法名(R4.7 / R4.8)。</summary>
        public const string EquipPassiveMethodName = "EquipPassive";

        /// <summary>
        /// 被动型武学的 <c>WuXueType</c> 枚举名。<see cref="object.ToString"/> 结果等于该串(忽略大小写)
        /// 时视为被动,其它 (拳/刀/剑/枪/暗器/琴 等) 一律视为主动。
        /// </summary>
        public const string PassiveTypeName = "Passive";

        /// <summary><c>WuXueData.m_type</c> 字段名(用于读 WuXueType 枚举)。</summary>
        public const string WuXueTypeFieldName = "m_type";

        /// <summary><c>WuXueData.m_name</c> 字段名(用于 list 返回 name)。</summary>
        public const string WuXueNameFieldName = "m_name";

        /// <summary>
        /// "学习武学"方法名候选(R4.2 / R4.5 / R4.6)。按顺序探测,第一个命中的视为生效;
        /// 全部缺失时返回 REFLECTION_MISSING。
        /// </summary>
        public static readonly string[] LearnMethodCandidates = new[]
        {
            "LearnWuXue",
            "UnlockWuXue",
        };

        /// <summary>
        /// SaveData 上"已读武学秘籍"集合的字段名候选(R4.9)。
        /// </summary>
        public static readonly string[] ReadWuXueFieldCandidates = new[]
        {
            "m_readWuXueHash",
            "m_readSecrets",
            "m_readWuXueBooks",
            "m_secretsRead",
            "m_wuXueReadHash",
        };

        /// <summary>SaveData 上"已读丹方"集合的字段名候选(R4.9)。</summary>
        public static readonly string[] ReadDanFangFieldCandidates = new[]
        {
            "m_readDanFangHash",
            "m_danFangReadHash",
            "m_readDanFang",
        };

        /// <summary>SaveData 上"已读锻造图"集合的字段名候选(R4.9)。</summary>
        public static readonly string[] ReadDaZaoFieldCandidates = new[]
        {
            "m_readDaZaoHash",
            "m_daZaoReadHash",
            "m_readDaZao",
        };

        /// <summary>
        /// SaveData 上承载"已装备武学"的集合字段名候选,合集 = 拳/刀/剑/枪/暗器/琴 主动数组 + 被动数组。
        /// list 路径据此判定 equipped 标志(R4.1)。
        /// </summary>
        public static readonly string[] EquippedCollectionCandidates = new[]
        {
            "m_quanActives",
            "m_daoActives",
            "m_jianActives",
            "m_qiangActives",
            "m_anqiActives",
            "m_qinActives",
            "m_passives",
        };

        // ---- 私有运行时状态 ------------------------------------------------

        /// <summary>
        /// 缓存解析后的"学习武学"方法名;<see cref="LearnMethodCandidates"/> 中第一个命中的成员。
        /// 解析失败时为 null + <see cref="_learnMethodResolved"/> = true,后续直接短路返回 REFLECTION_MISSING。
        /// </summary>
        private string _learnMethodName;
        private bool _learnMethodResolved;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "武学";

        /// <summary>
        /// AvailableIn = Field ∪ Minigame。Boot/Menu/Combat 不在可写集。
        /// 与 design.md §5 22-module 表 wuxue 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field | SessionMask.Minigame;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "DBLoad.WuXue",
            "SaveData.m_wuXueExpDic",
            "SaveData.EquipActive(1)",
            "SaveData.EquipPassive(1)",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list": return HandleList();
                case "unlock-all": return HandleUnlockAll();
                case "set-exp": return HandleSetExp(req);
                case "max-learned": return HandleMaxLearned();
                case "unlock-actives": return HandleUnlockByType(activesOnly: true);
                case "unlock-passives": return HandleUnlockByType(activesOnly: false);
                case "equip-active": return HandleEquipActive(req);
                case "equip-passive": return HandleEquipPassive(req);
                case "read-all-secrets": return HandleReadAllSecrets();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: list (R4.1)
        // ============================================================

        private CheatResponse HandleList()
        {
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }
            var dic = catalog.Get(WuXueTableName);
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    WuXueTableName + " 表不可用");
            }

            // SaveData 未就绪也允许 list:exp / learned / equipped 走默认值,UI 仍能渲染图鉴。
            IDictionary expDic = null;
            HashSet<int> equippedSet = null;
            try { expDic = ReadWuXueExpDic(); } catch { expDic = null; }
            try { equippedSet = BuildEquippedIdSet(); } catch { equippedSet = new HashSet<int>(); }
            if (equippedSet == null) equippedSet = new HashSet<int>();

            var items = new List<object>(dic.Count);
            foreach (DictionaryEntry kv in dic)
            {
                if (!(kv.Key is int id)) continue;
                object data = kv.Value;
                if (data == null) continue;

                string name = TryReadStringField(data, WuXueNameFieldName) ?? string.Empty;
                string typeName = TryReadEnumName(data, WuXueTypeFieldName) ?? string.Empty;

                int exp = ReadExp(expDic, id);
                bool learned = exp > 0;
                bool equipped = equippedSet.Contains(id);

                items.Add(new Dictionary<string, object>
                {
                    { "id", (long)id },
                    { "name", name },
                    { "type", typeName },
                    { "exp", (long)exp },
                    { "learned", learned },
                    { "equipped", equipped },
                });
            }

            // 稳定排序:type → id 升序。type 字符串相同的归在一起,UI 默认按"门派"分组渲染。
            items.Sort((a, b) =>
            {
                var da = (IDictionary<string, object>)a;
                var db = (IDictionary<string, object>)b;
                int t = string.Compare(
                    (string)da["type"], (string)db["type"], StringComparison.Ordinal);
                if (t != 0) return t;
                return ((long)da["id"]).CompareTo((long)db["id"]);
            });

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "items", items },
                { "total", (long)items.Count },
            });
        }

        // ============================================================
        // op: unlock-all (R4.2) — BatchOperation
        // ============================================================

        private CheatResponse HandleUnlockAll()
        {
            return SubmitLearnBatch(
                idFilter: null,
                batchPrefix: "wuxue-unlock-all-",
                displayName: "解锁全部武学");
        }

        // ============================================================
        // op: unlock-actives / unlock-passives (R4.5 / R4.6) — BatchOperation
        // ============================================================

        private CheatResponse HandleUnlockByType(bool activesOnly)
        {
            // activesOnly=true → 主动技;activesOnly=false → 被动技。
            string label = activesOnly ? "主动技" : "被动技";
            return SubmitLearnBatch(
                idFilter: id => IsActiveType(id) == activesOnly,
                batchPrefix: activesOnly ? "wuxue-unlock-actives-" : "wuxue-unlock-passives-",
                displayName: "解锁全部" + label);
        }

        /// <summary>
        /// 共享的"批量学习"提交逻辑:三种 op (unlock-all / unlock-actives / unlock-passives)
        /// 区别仅在 <paramref name="idFilter"/>。
        /// </summary>
        private CheatResponse SubmitLearnBatch(
            Predicate<int> idFilter, string batchPrefix, string displayName)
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
            var catalog = Ctx?.Catalog;
            var dic = catalog?.Get(WuXueTableName);
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    WuXueTableName + " 表不可用");
            }
            // 先解析方法名,失败立即拒绝,避免提交一个空跑的 batch。
            string method = ResolveLearnMethodName();
            if (string.IsNullOrEmpty(method))
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持武学解锁",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 LearnWuXue / UnlockWuXue 方法");
            }

            // 锚定一份 id 列表,batch 推进时使用稳定快照。
            var ids = new List<int>(dic.Count);
            foreach (DictionaryEntry kv in dic)
            {
                if (!(kv.Key is int id)) continue;
                if (idFilter != null && !idFilter(id)) continue;
                ids.Add(id);
            }
            if (ids.Count == 0)
            {
                // 表里没有匹配项(很常见 —— 没有被动型武学);返回 REFLECTION_MISSING 让 UI toast。
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "DBLoad.WuXue 中没有匹配项");
            }

            string batchId = batchPrefix + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: displayName,
                steps: LearnSteps(ids, method),
                total: ids.Count);
            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// "学习武学"批量 step 迭代器:每次 yield 推进一个 id。
        /// 单条失败不中止整批,与 EquipmentModule.give-all-equips 语义一致。
        /// </summary>
        private IEnumerator<int> LearnSteps(List<int> ids, string method)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];

                var save = Ctx?.Save;
                if (save != null && save.IsReady)
                {
                    var sd = save.SaveDataObj;
                    if (sd != null)
                    {
                        try { Ctx.Bridge.Invoke(sd, method, id); }
                        catch (Exception ex)
                        {
                            Ctx?.Log?.Exception(ModuleId + "." + method + " id=" + id, ex);
                        }
                    }
                }
                yield return id;
            }
        }

        // ============================================================
        // op: set-exp (R4.3)
        // ============================================================

        private CheatResponse HandleSetExp(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("wuxueId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 wuxueId");
            }
            int id = req.GetInt("wuxueId");

            // exp 缺省取 ConfigStore.WuXue.DefaultExpValue(默认 999999),
            // 与"max-learned"无差别 —— UI 上"应用"按钮在不传 exp 时即等价于"满级该武学"。
            int rawExp;
            if (req.Args.ContainsKey("exp"))
            {
                rawExp = req.GetInt("exp");
            }
            else
            {
                var cfg = GetWuXueConfig();
                rawExp = cfg?.DefaultExpValue ?? ExpMax;
            }
            int exp = ClampExp(rawExp, out bool clamped);

            var expDic = ReadWuXueExpDic();
            if (expDic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    WuXueExpDicFieldName + " 不可用");
            }

            try { expDic[id] = exp; }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "wuxueId", (long)id },
                { "exp", (long)exp },
                { "clamped", clamped },
            });
        }

        // ============================================================
        // op: max-learned (R4.4)
        // ============================================================

        private CheatResponse HandleMaxLearned()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var expDic = ReadWuXueExpDic();
            if (expDic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    WuXueExpDicFieldName + " 不可用");
            }

            // 不能边遍历边写 dic,先把 keys 物化。R4.4 明确"已存在的 key"——不新增条目。
            var keys = new List<int>(expDic.Count);
            foreach (var k in expDic.Keys)
            {
                if (k is int i) keys.Add(i);
            }

            int updated = 0;
            int failed = 0;
            for (int i = 0; i < keys.Count; i++)
            {
                int id = keys[i];
                try
                {
                    expDic[id] = ExpMax;
                    updated++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".max-learned id=" + id, ex);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "updated", (long)updated },
                { "failed", (long)failed },
                { "exp", (long)ExpMax },
            });
        }

        // ============================================================
        // op: equip-active (R4.7)
        // ============================================================

        private CheatResponse HandleEquipActive(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("wuxueId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 wuxueId");
            }
            int id = req.GetInt("wuxueId");

            // R4.7:先读 DBLoad.WuXue.Get(id).m_type(WuXueType),按类型路由。
            // 表 / 条目 / m_type 任一缺失时静默回退到 EquipActive(主动)路径。
            string typeName = ReadWuXueTypeName(id) ?? string.Empty;
            bool isPassive = string.Equals(typeName, PassiveTypeName, StringComparison.OrdinalIgnoreCase);
            string method = isPassive ? EquipPassiveMethodName : EquipActiveMethodName;

            string toastWhenFull = isPassive ? "被动技栏位已满" : "主动技栏位已满";
            return InvokeEquipMethod(id, method, toastWhenFull, typeName);
        }

        // ============================================================
        // op: equip-passive (R4.8)
        // ============================================================

        private CheatResponse HandleEquipPassive(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("wuxueId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 wuxueId");
            }
            int id = req.GetInt("wuxueId");

            return InvokeEquipMethod(id, EquipPassiveMethodName, "被动技栏位已满", PassiveTypeName);
        }

        /// <summary>
        /// 共享的 Equip 路径:同步反射调用 <paramref name="method"/>,捕获满栏异常后 toast 反馈。
        /// </summary>
        /// <remarks>
        /// <para>
        /// 这里<b>不走</b> <see cref="GameBridge.GameBridge.InvokeSync{T}"/> —— 它内部已经 try/catch
        /// 吞掉所有反射 / 业务异常返回 default(T),用户感知不到"栏位已满"。
        /// 改为直接 <see cref="MethodInfo.Invoke"/>,把异常抓在本层并 toast 反馈。
        /// </para>
        /// <para>
        /// Equip 调用频率极低(用户手动点击),同步反射成本可忽略。
        /// </para>
        /// </remarks>
        private CheatResponse InvokeEquipMethod(int id, string method, string toastWhenFull, string typeName)
        {
            var save = Ctx.Save;
            var sd = save.SaveDataObj;
            if (sd == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            // 直接走 MethodInfo.Invoke,跳过 GameBridge.InvokeSync 的 try/catch,以便捕获业务异常。
            MethodInfo mi;
            try
            {
                mi = sd.GetType().GetMethod(
                    method,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    binder: null,
                    types: new[] { typeof(int) },
                    modifiers: null);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".InvokeEquipMethod resolve " + method, ex);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "解析 " + method + " 失败");
            }
            if (mi == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 " + method + "(int) 方法");
            }

            try
            {
                mi.Invoke(sd, new object[] { id });
            }
            catch (Exception ex)
            {
                // 满栏 / 已装备 等业务错误经由 MethodInfo.Invoke 抛 TargetInvocationException 包装;
                // 一律 toast 反馈,日志保留全栈用于排错。
                Ctx?.Log?.Exception(ModuleId + "." + method + " id=" + id, ex);
                Ctx?.Events?.PushToast(toastWhenFull, ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    toastWhenFull + " (" + UnwrapMessage(ex) + ")");
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "wuxueId", (long)id },
                { "method", method },
                { "type", typeName ?? string.Empty },
            });
        }

        // ============================================================
        // op: read-all-secrets (R4.9)
        // ============================================================

        private CheatResponse HandleReadAllSecrets()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var sd = save.SaveDataObj;
            if (sd == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }

            int wuxueWrote = FillReadHash(sd, catalog, WuXueTableName, ReadWuXueFieldCandidates,
                out string wuxueStrategy);
            int danfangWrote = FillReadHash(sd, catalog, DanFangTableName, ReadDanFangFieldCandidates,
                out string danfangStrategy);
            int dazaoWrote = FillReadHash(sd, catalog, DaZaoTableName, ReadDaZaoFieldCandidates,
                out string dazaoStrategy);

            // 三个表至少一个成功 ⇒ 整体 ok;否则 REFLECTION_MISSING + toast。
            bool anyOk = !string.IsNullOrEmpty(wuxueStrategy)
                       || !string.IsNullOrEmpty(danfangStrategy)
                       || !string.IsNullOrEmpty(dazaoStrategy);
            if (!anyOk)
            {
                Ctx?.Events?.PushToast("该游戏版本不支持秘籍已读集合", ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "WuXue / DanFang / DaZao 已读集合字段全部不可用");
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "wuxue", new Dictionary<string, object>
                    { { "wrote", (long)wuxueWrote }, { "strategy", wuxueStrategy ?? string.Empty } } },
                { "danfang", new Dictionary<string, object>
                    { { "wrote", (long)danfangWrote }, { "strategy", danfangStrategy ?? string.Empty } } },
                { "dazao", new Dictionary<string, object>
                    { { "wrote", (long)dazaoWrote }, { "strategy", dazaoStrategy ?? string.Empty } } },
            });
        }

        /// <summary>
        /// 把 <paramref name="catalog"/>.Get(<paramref name="tableName"/>) 的全部 key 写入 SaveData
        /// 上候选字段中第一个命中的"已读集合"。返回写入条数;<paramref name="strategy"/> 输出命中的字段名,
        /// 全部缺失时输出空串。
        /// </summary>
        private int FillReadHash(object sd, DBLoadCatalog catalog, string tableName,
                                  string[] candidates, out string strategy)
        {
            strategy = null;
            var dic = catalog.Get(tableName);
            if (dic == null) return 0;

            // 1) 探测候选字段
            object collection = null;
            string hitField = null;
            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                IEnumerable raw;
                try { raw = Ctx.Bridge.ReadField<IEnumerable>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".read-all-secrets " + name, ex);
                    continue;
                }
                if (raw != null)
                {
                    collection = raw;
                    hitField = name;
                    break;
                }
            }
            if (collection == null) return 0;

            // 2) 解析 Add(int);HashSet<int> / List<int> / SortedSet<int> 都暴露 Add(int)。
            MethodInfo addMethod = null;
            try
            {
                addMethod = collection.GetType().GetMethod("Add",
                    BindingFlags.Public | BindingFlags.Instance,
                    binder: null,
                    types: new[] { typeof(int) },
                    modifiers: null);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".read-all-secrets resolve Add(int)", ex);
            }
            if (addMethod == null) return 0;

            strategy = hitField;
            int wrote = 0;
            var oneArg = new object[1];
            foreach (var k in dic.Keys)
            {
                if (!(k is int id)) continue;
                try
                {
                    oneArg[0] = id;
                    addMethod.Invoke(collection, oneArg);
                    wrote++;
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".read-all-secrets " + tableName + " id=" + id, ex);
                }
            }
            return wrote;
        }

        // ============================================================
        // 辅助
        // ============================================================

        /// <summary>
        /// 解析 SaveData 上的"学习武学"方法名(<see cref="LearnMethodCandidates"/> 顺序)。
        /// 命中即缓存,失败也缓存(_learnMethodName=null)以避免每次 op 重新反射。
        /// </summary>
        private string ResolveLearnMethodName()
        {
            if (_learnMethodResolved) return _learnMethodName;

            var sd = Ctx?.Save?.SaveDataObj;
            if (sd == null) return null;   // 不做缓存:SaveData 还没就绪不算永久失败
            var sdType = sd.GetType();

            for (int i = 0; i < LearnMethodCandidates.Length; i++)
            {
                var name = LearnMethodCandidates[i];
                MethodInfo mi;
                try
                {
                    mi = sdType.GetMethod(
                        name,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        binder: null,
                        types: new[] { typeof(int) },
                        modifiers: null);
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResolveLearnMethodName " + name, ex);
                    mi = null;
                }
                if (mi != null)
                {
                    _learnMethodName = name;
                    _learnMethodResolved = true;
                    return _learnMethodName;
                }
            }
            // 全部缺失 → 永久缓存为 null
            _learnMethodName = null;
            _learnMethodResolved = true;
            return null;
        }

        /// <summary>
        /// 判定指定 wuxueId 是否为主动技 —— 默认 true,只有 m_type 字符串 == "Passive"(忽略大小写) 时返回 false。
        /// catalog / 条目 / m_type 任一缺失也按主动处理(行为更激进一点,确保"unlock-actives"至少能跑)。
        /// </summary>
        private bool IsActiveType(int id)
        {
            string name = ReadWuXueTypeName(id);
            if (string.IsNullOrEmpty(name)) return true;
            return !string.Equals(name, PassiveTypeName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 读 WuXueData.m_type 的 enum 名称;表 / 条目 / 字段缺失返回 null。
        /// </summary>
        private string ReadWuXueTypeName(int id)
        {
            var dic = Ctx?.Catalog?.Get(WuXueTableName);
            if (dic == null || !dic.Contains(id)) return null;
            var entry = dic[id];
            if (entry == null) return null;
            return TryReadEnumName(entry, WuXueTypeFieldName);
        }

        /// <summary>
        /// 读 SaveData.m_wuXueExpDic 引用;字段缺失或 SaveData 未就绪返回 null。
        /// </summary>
        private IDictionary ReadWuXueExpDic()
        {
            var save = Ctx?.Save;
            if (save == null) return null;
            // 优先用 SaveManagerWrapper.WuXueExpDic 强类型属性,等价于 ReadField<IDictionary>。
            try { return save.WuXueExpDic; }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".ReadWuXueExpDic", ex);
                return null;
            }
        }

        /// <summary>
        /// 扫所有 <see cref="EquippedCollectionCandidates"/> 字段,把其中"看起来像 wuxueId"的元素聚合成 set。
        /// </summary>
        /// <remarks>
        /// 各兵器主动数组实际类型可能为 <c>List&lt;int&gt;</c> / <c>int[]</c> / <c>HashSet&lt;int&gt;</c>;
        /// 这里统一按 <see cref="IEnumerable"/> 处理,值能转 int 且 &gt; 0 即视为已装备 wuxueId。
        /// </remarks>
        private HashSet<int> BuildEquippedIdSet()
        {
            var set = new HashSet<int>();
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return set;
            var sd = save.SaveDataObj;
            if (sd == null) return set;

            for (int i = 0; i < EquippedCollectionCandidates.Length; i++)
            {
                string field = EquippedCollectionCandidates[i];
                IEnumerable raw;
                try { raw = Ctx.Bridge.ReadField<IEnumerable>(sd, field); }
                catch { raw = null; }
                if (raw == null) continue;
                foreach (var item in raw)
                {
                    int v = TryConvertToInt(item);
                    if (v > 0) set.Add(v);
                }
            }
            return set;
        }

        /// <summary>
        /// 取当前激活 profile 的 WuXueConfig;ConfigStore 不可用时返回 null。
        /// </summary>
        private WuXueConfig GetWuXueConfig()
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
            if (profile.Modules.WuXue == null) profile.Modules.WuXue = new WuXueConfig();
            return profile.Modules.WuXue;
        }

        // ---- 通用读字段辅助 -------------------------------------------------

        /// <summary>读 string 字段,失败返回 null。</summary>
        private string TryReadStringField(object instance, string fieldName)
        {
            if (instance == null) return null;
            try { return Ctx?.Bridge?.ReadField<string>(instance, fieldName); }
            catch { return null; }
        }

        /// <summary>
        /// 读取一个枚举字段,返回其名称(<see cref="object.ToString"/> 结果);
        /// 字段缺失或类型非枚举时返回 null。
        /// </summary>
        private string TryReadEnumName(object instance, string fieldName)
        {
            if (instance == null) return null;
            try
            {
                var raw = Ctx?.Bridge?.ReadField<object>(instance, fieldName);
                if (raw == null) return null;
                return raw.ToString();
            }
            catch { return null; }
        }

        /// <summary>读取 expDic 中 id 的整数值;缺失或类型异常返回 0。</summary>
        private static int ReadExp(IDictionary expDic, int id)
        {
            if (expDic == null) return 0;
            try
            {
                if (!expDic.Contains(id)) return 0;
                var raw = expDic[id];
                if (raw is int i) return i;
                if (raw == null) return 0;
                return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }

        /// <summary>把任意装箱整型 / enum 转 int。失败返回 0。</summary>
        private static int TryConvertToInt(object raw)
        {
            if (raw == null) return 0;
            switch (raw)
            {
                case int i: return i;
                case long l: return (int)l;
                case short s: return s;
                case byte b: return b;
                case Enum e: return Convert.ToInt32(e, CultureInfo.InvariantCulture);
                default:
                    try { return Convert.ToInt32(raw, CultureInfo.InvariantCulture); }
                    catch { return 0; }
            }
        }

        /// <summary>钳制 exp 到 [0, 999999] 区间。</summary>
        internal static int ClampExp(int v, out bool clamped)
        {
            if (v < ExpMin) { clamped = true; return ExpMin; }
            if (v > ExpMax) { clamped = true; return ExpMax; }
            clamped = false;
            return v;
        }

        /// <summary>
        /// 解出最内层异常的 Message —— <see cref="MethodInfo.Invoke"/> 把业务异常包在
        /// <see cref="TargetInvocationException"/> 里,直接读 outer.Message 用户看到的会是
        /// "Exception has been thrown by the target of an invocation",没意义。
        /// </summary>
        private static string UnwrapMessage(Exception ex)
        {
            if (ex == null) return string.Empty;
            var cur = ex;
            while (cur.InnerException != null) cur = cur.InnerException;
            return cur.Message ?? cur.GetType().Name;
        }
    }
}
