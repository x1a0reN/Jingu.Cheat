using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 钓鱼 / 打猎 / 驯兽模块 <c>hunting</c>。详见 design.md §M7 与 requirements.md R8.1-R8.7、R18.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.7):
    /// <list type="bullet">
    /// <item><description><c>unlock-fish</c>(R8.1):BatchOperation,遍历 <c>DBLoad.Fish</c> 表全部 key,
    ///     依次写入 SaveData 上的"已钓获鱼类"集合(候选字段
    ///     <see cref="UnlockedFishFieldCandidates"/> = <c>m_unlockedFishHash</c> /
    ///     <c>m_fishCaughtHash</c> / <c>m_fishGotHash</c>)。</description></item>
    /// <item><description><c>unlock-hunt</c>(R8.2):同上,针对 <c>DBLoad.Animal</c> 表与
    ///     <see cref="UnlockedAnimalFieldCandidates"/>(<c>m_unlockedAnimalHash</c> /
    ///     <c>m_huntHash</c>)。</description></item>
    /// <item><description><c>fish-must-catch-toggle</c>(R8.3):args { enabled:bool } 持久化到
    ///     <see cref="HuntingConfig.FishMustCatch"/>;开启状态下 <see cref="OnTick"/> 每 100ms
    ///     扫 FishWindow 实例字段并写入"成功"常量。</description></item>
    /// <item><description><c>hunt-must-hit-toggle</c>(R8.4):同上,作用 HuntWindow。</description></item>
    /// <item><description><c>max-animal-exp</c>(R8.5):把 <c>SaveData.m_animalExpDic</c> 中已存在
    ///     的 key 全部设为 <see cref="HuntingConfig.DefaultAnimalExp"/>(默认 999999)。</description></item>
    /// <item><description><c>feed-animal</c>(R8.6):args { animalId, foodId, count } 优先调
    ///     <c>SaveData.AnimalEat(animalId, foodId, count)</c>;不可用时回退到
    ///     <c>SaveData.FeedAnimal(animalId, count)</c> 或 <c>AddAnimalExp(animalId, exp)</c>。</description></item>
    /// <item><description><c>set-fish-rod</c>(R8.7):args { rodId } 优先调
    ///     <c>SaveData.SetFishRod(rodId)</c>;不可用时直写字段
    ///     <see cref="FishRodFieldCandidates"/> 中第一个命中的(<c>m_currentFishRodId</c> /
    ///     <c>m_fishRob</c>)。</description></item>
    /// <item><description><c>set-hunt-bow</c>(R8.7):args { bowId } 同上,作用
    ///     <see cref="HuntBowFieldCandidates"/>(<c>m_currentBowId</c> / <c>m_huntBow</c>)。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>FishMustCatch / HuntMustHit 实现策略</b>(design.md §M7、R18.8):
    /// <list type="number">
    /// <item><description>每 100ms tick 取 <c>UIManagerProxy.GetWindow(windowName)</c> 的实例;
    ///     窗口未打开返回 null,直接 skip 本次 tick(语义上"窗口关了再开"无需重新解析)。</description></item>
    /// <item><description>遍历候选字段名(<see cref="FishStateFieldCandidates"/> /
    ///     <see cref="HuntStateFieldCandidates"/>),拿到第一个匹配类型(int / bool)的字段,
    ///     按 <see cref="SuccessValueCandidates"/> = <c>[0, 1, 2, 3]</c> 的顺序尝试写入,
    ///     首次写入成功(没有抛异常)即视为生效,缓存结果到
    ///     <see cref="_resolvedFishField"/> / <see cref="_resolvedHuntField"/>,
    ///     后续 tick 直接命中缓存。本段实现暂定写入值固定为 <c>1</c>(任务 10.7 描述)。</description></item>
    /// <item><description>所有候选字段都缺失时,按 <b>R18.8</b> 处理:
    ///     <list type="bullet">
    ///     <item><description>写日志:<c>该游戏版本不支持钓鱼必中/打猎必中</c></description></item>
    ///     <item><description>把 <see cref="HuntingConfig.FishMustCatch"/> /
    ///         <see cref="HuntingConfig.HuntMustHit"/> 自动置回 false</description></item>
    ///     <item><description><c>PushToast(Warning)</c> 给 UI:"该游戏版本不支持钓鱼必中"</description></item>
    ///     <item><description>缓存"已确认缺失"标志(<see cref="_fishFieldUnsupported"/> /
    ///         <see cref="_huntFieldUnsupported"/>),后续 tick 永久 skip,不影响游戏。</description></item>
    ///     </list></description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>SaveData == null 静默</b>:写入 op 在 <c>Ctx.Save.IsReady</c> 不通过时返回
    /// SESSION_FORBIDDEN;OnTick 在 SaveData 不可用时直接 return。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;
    /// 模块自身不做战斗判定,写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>Snapshot/Restore</b>:仅持久化 <see cref="HuntingConfig"/> 三个字段(走 ConfigStore 的
    /// profile schema),不需要在模块自己的 Snapshot 字符串里再保存运行期状态 ——
    /// FishMustCatch / HuntMustHit 的"已应用值缓存"在模块再启用时由 OnTick 自然解析。
    /// 这里 Snapshot / Restore 走基类默认实现(返回 null / no-op)。
    /// </para>
    /// </remarks>
    public sealed class HuntingModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "hunting";

        /// <summary>FishMustCatch / HuntMustHit 驱动 OnTick 的间隔,单位毫秒(design.md §M7)。</summary>
        public const int MustCatchTickIntervalMs = 100;

        /// <summary>鱼类静态表名(R8.1)。</summary>
        public const string FishTableName = "DBLoad.Fish";

        /// <summary>动物静态表名(R8.5)。</summary>
        public const string AnimalTableName = "DBLoad.Animal";

        /// <summary>动物食物静态表名(R8.6,前端校验 foodId 时用)。</summary>
        public const string AnimalFoodTableName = "DBLoad.AnimalFood";

        /// <summary>动物经验"已存在 key 设为目标值"的默认目标(R8.5)。</summary>
        public const int DefaultAnimalExpFallback = 999999;

        /// <summary>FishWindow 字面量(用于 UIManagerProxy.GetWindow)。</summary>
        public const string FishWindowName = "FishWindow";

        /// <summary>HuntWindow 字面量(用于 UIManagerProxy.GetWindow)。</summary>
        public const string HuntWindowName = "HuntWindow";

        /// <summary>SaveData 上 m_animalExpDic 字段名。</summary>
        public const string AnimalExpDicFieldName = "m_animalExpDic";

        /// <summary>
        /// SaveData 上"已解锁/钓获鱼类"集合的字段名候选(R8.1)。
        /// requirements.md 同时提到 <c>m_fishGotHash</c>,这里一并放入候选。
        /// </summary>
        public static readonly string[] UnlockedFishFieldCandidates = new[]
        {
            "m_unlockedFishHash",
            "m_fishCaughtHash",
            "m_fishGotHash",
        };

        /// <summary>SaveData 上"已解锁动物"集合的字段名候选(R8.2)。</summary>
        public static readonly string[] UnlockedAnimalFieldCandidates = new[]
        {
            "m_unlockedAnimalHash",
            "m_huntHash",
            "m_animalGotHash",
        };

        /// <summary>FishMustCatch 字段名候选(design.md §M7)。</summary>
        public static readonly string[] FishStateFieldCandidates = new[]
        {
            "m_fishingState",
            "m_progress",
            "m_result",
        };

        /// <summary>HuntMustHit 字段名候选(design.md §M7)。</summary>
        public static readonly string[] HuntStateFieldCandidates = new[]
        {
            "m_huntState",
            "m_huntProgress",
            "m_huntResult",
            "m_progress",
            "m_result",
        };

        /// <summary>"成功"常量候选,从前到后依次尝试(design.md §M7)。当前实现固定写入 1,保留候选数组以便后续按版本扩展。</summary>
        public static readonly int[] SuccessValueCandidates = new[] { 0, 1, 2, 3 };

        /// <summary>"set-fish-rod" 方法名候选,优先 SetFishRod,再 SetFishRob(typo)。</summary>
        public static readonly string[] SetFishRodMethodCandidates = new[]
        {
            "SetFishRod",
            "SetFishRob",
            "ChangeFishRod",
            "EquipFishRod",
        };

        /// <summary>"set-hunt-bow" 方法名候选。</summary>
        public static readonly string[] SetHuntBowMethodCandidates = new[]
        {
            "SetHuntBow",
            "SetBow",
            "ChangeHuntBow",
            "EquipHuntBow",
        };

        /// <summary>当前装备鱼竿的字段名候选(R8.7 / 兼容游戏内 typo m_fishRob)。</summary>
        public static readonly string[] FishRodFieldCandidates = new[]
        {
            "m_currentFishRodId",
            "m_currentFishRob",
            "m_fishRodId",
            "m_fishRob",
            "m_fishRod",
        };

        /// <summary>当前装备弓的字段名候选(R8.7)。</summary>
        public static readonly string[] HuntBowFieldCandidates = new[]
        {
            "m_currentBowId",
            "m_huntBowId",
            "m_huntBow",
            "m_bow",
        };

        /// <summary>"feed-animal" 方法名候选,优先 AnimalEat(animalId, foodId, count) ——
        /// requirements.md R8.6 明确指定该签名。</summary>
        public static readonly string[] AnimalEatMethodCandidates = new[]
        {
            "AnimalEat",
            "FeedAnimal",
        };

        /// <summary>"feed-animal" 兜底"直接加经验"方法名候选(无食物 id 形参)。</summary>
        public static readonly string[] AddAnimalExpMethodCandidates = new[]
        {
            "AddAnimalExp",
            "AddAnimalExperience",
        };

        // ---- 私有运行时状态(FishMustCatch / HuntMustHit) ---------------------

        /// <summary>FishMustCatch:解析后命中的字段名;null + resolved=true 表示"已确认缺失"。</summary>
        private FieldInfo _resolvedFishField;
        private bool _fishFieldResolved;
        private bool _fishFieldUnsupported;

        /// <summary>HuntMustHit 同上。</summary>
        private FieldInfo _resolvedHuntField;
        private bool _huntFieldResolved;
        private bool _huntFieldUnsupported;

        /// <summary><see cref="OnRegisterCore"/> 阶段构造的 UIManager 反射代理。</summary>
        private UIManagerProxy _ui;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "钓鱼 / 打猎 / 驯兽";

        /// <summary>
        /// AvailableIn = Field ∪ Minigame。Boot/Menu/Combat 不在可写集。
        /// 与 design.md §5 22-module 表 hunting 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field | SessionMask.Minigame;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <summary>仅 FishMustCatch / HuntMustHit 开关启用时驱动 OnTick(100ms),关闭时整 tick no-op。</summary>
        public override int TickIntervalMs => MustCatchTickIntervalMs;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "DBLoad.Fish",
            "DBLoad.Animal",
            "SaveData.m_animalExpDic",
        };

        // ---- 生命周期 -----------------------------------------------------

        /// <summary>
        /// 注入依赖之后建立 <see cref="UIManagerProxy"/>。与 RecipeModule 同款构造方式 ——
        /// 失败也不抛,只在 OnTick / op 路径上短路成 no-op / REFLECTION_MISSING。
        /// </summary>
        protected override void OnRegisterCore()
        {
            if (Ctx?.Bridge != null)
            {
                _ui = new UIManagerProxy(Ctx.Bridge, log: null);
            }
        }

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "unlock-fish":             return HandleUnlockKind(HuntingKind.Fish);
                case "unlock-hunt":             return HandleUnlockKind(HuntingKind.Animal);
                case "fish-must-catch-toggle":  return HandleMustCatchToggle(req, fish: true);
                case "hunt-must-hit-toggle":    return HandleMustCatchToggle(req, fish: false);
                case "max-animal-exp":          return HandleMaxAnimalExp();
                case "feed-animal":             return HandleFeedAnimal(req);
                case "set-fish-rod":            return HandleSetFishRod(req);
                case "set-hunt-bow":            return HandleSetHuntBow(req);
                case "get-state":               return BuildGetStateResponseFromSnapshot();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: unlock-fish / unlock-hunt (R8.1 / R8.2) — BatchOperation
        // ============================================================

        /// <summary>三选一的"解锁种类"标记,内部分发用,不暴露到 IPC。</summary>
        private enum HuntingKind { Fish, Animal }

        private CheatResponse HandleUnlockKind(HuntingKind kind)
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
            var sd = save.SaveDataObj;
            if (sd == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            string tableName    = kind == HuntingKind.Fish ? FishTableName        : AnimalTableName;
            string label        = kind == HuntingKind.Fish ? "钓获鱼类"          : "猎物动物";
            string prefix       = kind == HuntingKind.Fish ? "hunting-unlock-fish-" : "hunting-unlock-hunt-";
            string[] candidates = kind == HuntingKind.Fish
                ? UnlockedFishFieldCandidates
                : UnlockedAnimalFieldCandidates;

            var dic = Ctx?.Catalog?.Get(tableName);
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    tableName + " 表不可用");
            }

            // 探测候选字段:第一个非 null 的视为命中。
            object collection = null;
            string strategy = null;
            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                IEnumerable raw;
                try { raw = Ctx.Bridge.ReadField<IEnumerable>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".unlock " + name, ex);
                    continue;
                }
                if (raw != null)
                {
                    collection = raw;
                    strategy = name;
                    break;
                }
            }
            if (collection == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持" + label + "解锁",
                    ToastLevel.Warning);
                Ctx?.Log?.Warning(ModuleId + ".unlock: " +
                    string.Join("/", candidates) + " 字段全部缺失");
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 " + label + " 解锁集合");
            }

            // 解析 Add(int):HashSet<int> / List<int> 等都暴露。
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
                Ctx?.Log?.Exception(ModuleId + ".unlock resolve Add(int)", ex);
            }
            if (addMethod == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持" + label + "解锁",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    label + "解锁集合上无 Add(int) 方法");
            }

            // 锚定 id 列表的稳定快照,batch 推进期间游戏侧字典变化也不影响本批进度。
            var ids = new List<int>(dic.Count);
            foreach (DictionaryEntry kv in dic)
            {
                if (kv.Key is int id) ids.Add(id);
            }
            if (ids.Count == 0)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    tableName + " 中没有可解锁项");
            }

            string batchId = prefix + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "解锁全部" + label,
                steps: UnlockSteps(collection, addMethod, ids, label),
                total: ids.Count);

            var resp = Ctx.Batch.Submit(op);
            if (resp != null && resp.IsOk)
            {
                // 回填 strategy 字段,便于 UI 展示"命中的字段名"。
                // 这里复制原 data 后追加 strategy,避免修改不可变 IDictionary。
                if (resp.Data is IDictionary<string, object> data)
                {
                    data["strategy"] = strategy;
                }
            }
            return resp;
        }

        /// <summary>
        /// "解锁集合"批量 step 迭代器:每次 yield 推进一个 id,失败不中止整批。
        /// </summary>
        private IEnumerator<int> UnlockSteps(object collection, MethodInfo addMethod, List<int> ids, string label)
        {
            var oneArg = new object[1];
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];
                try
                {
                    oneArg[0] = id;
                    addMethod.Invoke(collection, oneArg);
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".unlock " + label + " id=" + id, ex);
                }
                yield return id;
            }
        }

        // ============================================================
        // op: fish-must-catch-toggle / hunt-must-hit-toggle (R8.3 / R8.4)
        // ============================================================

        private CheatResponse HandleMustCatchToggle(CheatRequest req, bool fish)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetHuntingConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            bool enabled = req.GetBool("enabled");
            if (fish) cfg.FishMustCatch = enabled;
            else      cfg.HuntMustHit = enabled;

            // 切回 false 时清掉"已确认缺失"标志 —— 用户可能通过下一版本游戏再次启用。
            if (!enabled)
            {
                if (fish)
                {
                    _fishFieldUnsupported = false;
                    _fishFieldResolved = false;
                    _resolvedFishField = null;
                }
                else
                {
                    _huntFieldUnsupported = false;
                    _huntFieldResolved = false;
                    _resolvedHuntField = null;
                }
            }

            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { fish ? "fishMustCatch" : "huntMustHit", enabled },
            });
        }

        // ============================================================
        // op: max-animal-exp (R8.5)
        // ============================================================

        private CheatResponse HandleMaxAnimalExp()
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
            IDictionary expDic;
            try { expDic = Ctx.Bridge.ReadField<IDictionary>(sd, AnimalExpDicFieldName); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".max-animal-exp read " + AnimalExpDicFieldName, ex);
                return CheatResponse.FromException(ex);
            }
            if (expDic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    AnimalExpDicFieldName + " 不可用");
            }

            int target = GetHuntingConfig()?.DefaultAnimalExp ?? DefaultAnimalExpFallback;

            // 物化 keys:直接遍历时改写 value 通常安全,但为了兼容游戏侧字典实现,
            // 还是先复制一份 keys。
            var keys = new List<object>(expDic.Count);
            foreach (DictionaryEntry e in expDic)
            {
                if (e.Key != null) keys.Add(e.Key);
            }
            int written = 0;
            int failed = 0;
            for (int i = 0; i < keys.Count; i++)
            {
                try
                {
                    expDic[keys[i]] = target;
                    written++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".max-animal-exp key=" + keys[i], ex);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "written", (long)written },
                { "failed",  (long)failed },
                { "target",  (long)target },
            });
        }

        // ============================================================
        // op: feed-animal (R8.6)
        // ============================================================

        private CheatResponse HandleFeedAnimal(CheatRequest req)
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
            if (req.Args == null || !req.Args.ContainsKey("animalId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 animalId");
            }
            int animalId = req.GetInt("animalId");
            int count = req.Args.ContainsKey("count") ? req.GetInt("count") : 1;
            if (count < 1) count = 1;

            // 1) 优先尝试 AnimalEat(animalId, foodId, count) —— R8.6 明确指定的签名。
            //    foodId 必须出现在 args 里,否则跳到兜底路径(直接加经验)。
            if (req.Args.ContainsKey("foodId"))
            {
                int foodId = req.GetInt("foodId");
                // 校验 foodId 在 DBLoad.AnimalFood 内 —— R8.6 要求"如食物 id 不存在则拒绝执行"。
                var foodDic = Ctx?.Catalog?.Get(AnimalFoodTableName);
                if (foodDic != null && !foodDic.Contains(foodId))
                {
                    return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                        "foodId=" + foodId + " 不在 " + AnimalFoodTableName + " 中");
                }

                string method = ResolveMethodOnSaveData(sd, AnimalEatMethodCandidates, 3);
                if (!string.IsNullOrEmpty(method))
                {
                    try { Ctx.Bridge.Invoke(sd, method, animalId, foodId, count); }
                    catch (Exception ex) { return CheatResponse.FromException(ex); }
                    return CheatResponse.Ok(new Dictionary<string, object>
                    {
                        { "animalId", (long)animalId },
                        { "foodId",   (long)foodId },
                        { "count",    (long)count },
                        { "strategy", method },
                    });
                }
                // AnimalEat 类方法都不可用 → 落到兜底路径(直接加经验)。
            }

            // 2) 兜底:AddAnimalExp(animalId, exp) —— 没有 foodId 概念,exp 取 args.exp 或 count * 100。
            int exp = req.Args.ContainsKey("exp") ? req.GetInt("exp") : count * 100;
            if (exp < 1) exp = 1;
            string addExpMethod = ResolveMethodOnSaveData(sd, AddAnimalExpMethodCandidates, 2);
            if (string.IsNullOrEmpty(addExpMethod))
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持喂食动物",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 AnimalEat / AddAnimalExp 等方法");
            }
            try { Ctx.Bridge.Invoke(sd, addExpMethod, animalId, exp); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "animalId", (long)animalId },
                { "exp",      (long)exp },
                { "strategy", addExpMethod },
            });
        }

        // ============================================================
        // op: set-fish-rod / set-hunt-bow (R8.7)
        // ============================================================

        private CheatResponse HandleSetFishRod(CheatRequest req)
        {
            return HandleSetEquipped(req,
                argName: "rodId",
                methodCandidates: SetFishRodMethodCandidates,
                fieldCandidates: FishRodFieldCandidates,
                label: "鱼竿");
        }

        private CheatResponse HandleSetHuntBow(CheatRequest req)
        {
            return HandleSetEquipped(req,
                argName: "bowId",
                methodCandidates: SetHuntBowMethodCandidates,
                fieldCandidates: HuntBowFieldCandidates,
                label: "弓");
        }

        private CheatResponse HandleSetEquipped(
            CheatRequest req,
            string argName,
            string[] methodCandidates,
            string[] fieldCandidates,
            string label)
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
            if (req.Args == null || !req.Args.ContainsKey(argName))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 " + argName);
            }
            int id = req.GetInt(argName);

            // 1) 优先调"Setter 方法"—— 若游戏内有该方法,会同时触发装备效果重算等副作用。
            string method = ResolveMethodOnSaveData(sd, methodCandidates, 1);
            if (!string.IsNullOrEmpty(method))
            {
                try { Ctx.Bridge.Invoke(sd, method, id); }
                catch (Exception ex) { return CheatResponse.FromException(ex); }
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { argName,    (long)id },
                    { "strategy", method },
                });
            }

            // 2) 兜底:直写字段。命中第一个存在的候选字段。
            FieldInfo fi = ResolveFieldOnSaveData(sd, fieldCandidates);
            if (fi == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持切换" + label,
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到" + label + "切换方法或字段");
            }
            try
            {
                Ctx.Bridge.WriteFieldSync(sd, fi.Name, id);
            }
            catch (Exception ex) { return CheatResponse.FromException(ex); }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { argName,    (long)id },
                { "strategy", "field:" + fi.Name },
            });
        }

        // ============================================================
        // OnTick:FishMustCatch / HuntMustHit 实现(R8.3 / R8.4 / R18.8)
        // ============================================================

        /// <summary>
        /// 100ms 节流的 tick:仅在 FishMustCatch / HuntMustHit 任一开关启用时做实际工作。
        /// 两个开关都关闭 → 整 tick 是 no-op,零开销。
        /// </summary>
        protected override void OnTick(long nowMs)
        {
            var cfg = GetHuntingConfig();
            if (cfg == null) return;

            // FishMustCatch 路径
            if (cfg.FishMustCatch && !_fishFieldUnsupported)
            {
                ApplyMustWin(
                    cfg,
                    fish: true,
                    windowName: FishWindowName,
                    candidates: FishStateFieldCandidates,
                    label: "钓鱼必中");
            }

            // HuntMustHit 路径
            if (cfg.HuntMustHit && !_huntFieldUnsupported)
            {
                ApplyMustWin(
                    cfg,
                    fish: false,
                    windowName: HuntWindowName,
                    candidates: HuntStateFieldCandidates,
                    label: "打猎必中");
            }
        }

        /// <summary>
        /// 在指定窗口实例上扫候选字段,写入"成功"常量。命中失败按 R18.8 处理。
        /// </summary>
        private void ApplyMustWin(
            HuntingConfig cfg,
            bool fish,
            string windowName,
            string[] candidates,
            string label)
        {
            if (_ui == null) return;
            object window;
            try { window = _ui.GetWindow(windowName); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".OnTick GetWindow " + windowName, ex);
                return;
            }
            if (window == null) return; // 窗口未打开 —— 等下个 tick

            // 已解析过字段:直接复用。
            FieldInfo fi = fish ? _resolvedFishField : _resolvedHuntField;
            bool resolved = fish ? _fishFieldResolved : _huntFieldResolved;
            if (!resolved)
            {
                fi = ResolveStateField(window.GetType(), candidates);
                if (fi == null)
                {
                    // R18.8:写日志、置回开关、推 toast、缓存 unsupported。
                    Ctx?.Log?.Warning(ModuleId + " " + label + ":" +
                        string.Join("/", candidates) + " 字段全部缺失,自动禁用开关");
                    if (fish) cfg.FishMustCatch = false; else cfg.HuntMustHit = false;
                    Ctx?.Config?.MarkDirty();
                    Ctx?.Events?.PushToast(
                        "该游戏版本不支持" + label,
                        ToastLevel.Warning);
                    if (fish) _fishFieldUnsupported = true; else _huntFieldUnsupported = true;
                    if (fish) _fishFieldResolved = true; else _huntFieldResolved = true;
                    return;
                }
                if (fish)
                {
                    _resolvedFishField = fi;
                    _fishFieldResolved = true;
                }
                else
                {
                    _resolvedHuntField = fi;
                    _huntFieldResolved = true;
                }
            }
            if (fi == null) return;

            // 写入"成功"常量。任务 10.7 描述指定暂定写 1 ——
            // 后续可基于 SuccessValueCandidates 做"逐个尝试"扩展。
            object value = ConvertSuccessValue(fi.FieldType, 1);
            if (value == null) return;
            try
            {
                fi.SetValue(window, value);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".OnTick SetValue " + fi.Name, ex);
            }
        }

        // ============================================================
        // 私有辅助
        // ============================================================

        /// <summary>取当前激活 profile 的 HuntingConfig;ConfigStore / Profiles 不可用时返回 null。</summary>
        private HuntingConfig GetHuntingConfig()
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
            if (profile.Modules.Hunting == null) profile.Modules.Hunting = new HuntingConfig();
            return profile.Modules.Hunting;

        }

        /// <summary>序列化 HuntingConfig 为 MiniJson 字符串。</summary>
        public override string Snapshot()
        {
            var cfg = GetHuntingConfig();
            if (cfg == null) return null;
            return MiniJson.Serialize(new Dictionary<string, object>
            {
                { "fishMustCatch", cfg.FishMustCatch },
                { "huntMustHit", cfg.HuntMustHit },
                { "defaultAnimalExp", (long)cfg.DefaultAnimalExp },
            });
        }

        /// <summary>反序列化 Snapshot 字符串到 HuntingConfig。</summary>
        public override void Restore(string state)
        {
            if (string.IsNullOrEmpty(state)) return;
            object root;
            try { root = MiniJson.Deserialize(state); }
            catch { return; }
            if (!(root is IDictionary<string, object> dict)) return;
            var cfg = GetHuntingConfig();
            if (cfg == null) return;
            if (dict.TryGetValue("fishMustCatch", out var f) && f is bool fb) cfg.FishMustCatch = fb;
            if (dict.TryGetValue("huntMustHit", out var h) && h is bool hb) cfg.HuntMustHit = hb;
            if (dict.TryGetValue("defaultAnimalExp", out var e))
            {
                if (e is long el) cfg.DefaultAnimalExp = (int)el;
                else if (e is double ed) cfg.DefaultAnimalExp = (int)ed;
            }
            Ctx?.Config?.MarkDirty();
        }

        /// <summary>
        /// 在 SaveData 实例上按候选名 + 形参个数查找方法。优先精确名匹配,缺失返回 null。
        /// </summary>
        private string ResolveMethodOnSaveData(object sd, string[] candidates, int parameterCount)
        {
            if (sd == null || candidates == null) return null;
            var t = sd.GetType();
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                if (string.IsNullOrEmpty(name)) continue;
                MethodInfo[] methods;
                try { methods = t.GetMethods(flags); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResolveMethod " + name, ex);
                    return null;
                }
                for (int j = 0; j < methods.Length; j++)
                {
                    var m = methods[j];
                    if (!string.Equals(m.Name, name, StringComparison.Ordinal)) continue;
                    var ps = m.GetParameters();
                    if (ps.Length == parameterCount) return name;
                }
            }
            return null;
        }

        /// <summary>在 SaveData 上按候选字段名查找,返回第一个存在的 FieldInfo。</summary>
        private FieldInfo ResolveFieldOnSaveData(object sd, string[] candidates)
        {
            if (sd == null || candidates == null) return null;
            var t = sd.GetType();
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                if (string.IsNullOrEmpty(name)) continue;
                FieldInfo fi;
                try { fi = t.GetField(name, flags); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResolveField " + name, ex);
                    continue;
                }
                if (fi != null) return fi;
            }
            return null;
        }

        /// <summary>
        /// 在窗口类型上扫候选 state 字段。要求字段类型为 int / bool / 任意 enum。
        /// 命中第一个匹配的字段返回其 FieldInfo。
        /// </summary>
        private static FieldInfo ResolveStateField(Type windowType, string[] candidates)
        {
            if (windowType == null || candidates == null) return null;
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                if (string.IsNullOrEmpty(name)) continue;
                FieldInfo fi;
                try { fi = windowType.GetField(name, flags); }
                catch { continue; }
                if (fi == null) continue;
                var ft = fi.FieldType;
                if (ft == typeof(int) || ft == typeof(bool) || (ft != null && ft.IsEnum))
                {
                    return fi;
                }
            }
            return null;
        }

        /// <summary>
        /// 把"成功"常量(整数语义)按字段类型适配:int → 直接装箱;bool → true;enum → underlying 整数。
        /// 不支持的类型返回 null,调用方跳过本次写入。
        /// </summary>
        private static object ConvertSuccessValue(Type fieldType, int rawValue)
        {
            if (fieldType == null) return null;
            if (fieldType == typeof(int)) return rawValue;
            if (fieldType == typeof(bool)) return rawValue != 0;
            if (fieldType.IsEnum)
            {
                try { return Enum.ToObject(fieldType, rawValue); }
                catch { return null; }
            }
            // 其他数值类型(uint / short 等)按需扩展;当前 design.md §M7 仅枚举 int / bool。
            return null;
        }
    }
}
