using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 成就 / 图鉴模块 <c>achievement</c>。详见 design.md §M17(M18 Achievement_Module 段落)与
    /// requirements.md R19.1-R19.9。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.15):
    /// <list type="bullet">
    /// <item><description><c>unlock-all-achieve</c>(R19.1):BatchOperation,遍历 <c>DBLoad.Achieve</c>
    ///     全表;对每个 id 先调 <c>AchieveCompleted(id)</c> 候选方法做幂等检查,未完成才调
    ///     <c>CompleteAchieve(id)</c>。Steam API <b>不可撤销</b>,因此 args 必须显式
    ///     <c>confirm=true</c>,否则直接返回 BAD_REQUEST 并 toast 警告。</description></item>
    /// <item><description><c>collect-items</c>(R19.2):把 <c>DBLoad.Item</c> 表全部 id 加入
    ///     <see cref="CollectedItemFieldCandidates"/> 命中的"已收集物品"集合。</description></item>
    /// <item><description><c>collect-props</c>(R19.3):同上,使用 <c>DBLoad.Prop</c> 与
    ///     <see cref="CollectedPropFieldCandidates"/>。</description></item>
    /// <item><description><c>collect-mats</c>(R19.4):同上,使用 <c>DBLoad.Mat</c> 与
    ///     <see cref="CollectedMatFieldCandidates"/>。Mat 表在游戏部分版本中可能缺失,
    ///     缺失时返回 REFLECTION_MISSING。</description></item>
    /// <item><description><c>collect-fish-hunt</c>(R19.5):同时填满 <c>DBLoad.Fish</c> 对应
    ///     <see cref="CollectedFishFieldCandidates"/> 与 <c>DBLoad.Hunt</c> 对应
    ///     <see cref="CollectedAnimalFieldCandidates"/> 两个集合;两条路径独立计数。</description></item>
    /// <item><description><c>read-all-books</c>(R19.6):把 <c>DBLoad.Book</c> 全部 id 加入
    ///     <see cref="ReadBookFieldCandidates"/> 命中的"已读书籍"集合。</description></item>
    /// <item><description><c>unlock-guides</c>(R19.7):把 <c>DBLoad.Guide</c> 全部 id 加入
    ///     <see cref="UnlockedGuideFieldCandidates"/> 命中的"已解锁新手引导"集合。</description></item>
    /// <item><description><c>set-point</c>(R19.8):args { points } 直写"成就点"字段。
    ///     字段名按 <see cref="AchievePointFieldCandidates"/> 顺序在 SaveData 上探测,
    ///     失败再到 GlobalData 上探测;两边都缺失返回 REFLECTION_MISSING。</description></item>
    /// <item><description><c>refresh-steam</c>(R19.9):调 <see cref="RefreshSteamMethodCandidates"/>
    ///     候选方法,优先 SaveData 再 GlobalData。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>SaveData / GlobalData 未就绪</b>:写入 op 在 <see cref="SaveManagerWrapper.IsReady"/>
    /// 不通过时返回 SESSION_FORBIDDEN —— GlobalData 通过 SaveManager 暴露,SaveManager 单例
    /// 没起来时两者都不可用,是同一道闸。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;模块自身不做战斗
    /// 判定,写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>跨档不可逆</b>:<c>GlobalData.CompleteAchieve</c> 一旦写入会触发 Steam API 解锁成就,
    /// 跨存档共享且 Steam 端无法回滚(详见 design.md §11.5)。Snapshot/Restore 不重写 ——
    /// 一是模块没有自己的运行期开关,二是这种"已经发到 Steam 服务器"的写入即便本地清掉 hash
    /// 也回不去,索性不假装能 revert。
    /// </para>
    /// </remarks>
    public sealed class AchievementModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "achievement";

        /// <summary>成就静态表名(R19.1)。</summary>
        public const string AchieveTableName = "DBLoad.Achieve";

        /// <summary>物品静态表名(R19.2)。</summary>
        public const string ItemTableName = "DBLoad.Item";

        /// <summary>道具静态表名(R19.3)。</summary>
        public const string PropTableName = "DBLoad.Prop";

        /// <summary>材料静态表名(R19.4),部分版本可能缺失。</summary>
        public const string MatTableName = "DBLoad.Mat";

        /// <summary>钓鱼静态表名(R19.5)。</summary>
        public const string FishTableName = "DBLoad.Fish";

        /// <summary>打猎静态表名(R19.5)。</summary>
        public const string HuntTableName = "DBLoad.Hunt";

        /// <summary>书籍静态表名(R19.6)。</summary>
        public const string BookTableName = "DBLoad.Book";

        /// <summary>新手引导静态表名(R19.7)。</summary>
        public const string GuideTableName = "DBLoad.Guide";

        /// <summary>"完成成就"方法名候选(R19.1)。GlobalData 上的实例方法。</summary>
        public static readonly string[] CompleteAchieveMethodCandidates = new[]
        {
            "CompleteAchieve",
            "UnlockAchieve",
            "AchieveComplete",
        };

        /// <summary>"成就是否已完成"查询方法名候选(R19.1)。返回 bool,用于跳过已完成项避免重复触发 Steam API。</summary>
        public static readonly string[] AchieveCompletedMethodCandidates = new[]
        {
            "AchieveCompleted",
            "IsAchieveCompleted",
            "HasAchieve",
        };

        /// <summary>"已收集物品"集合字段名候选(R19.2)。</summary>
        public static readonly string[] CollectedItemFieldCandidates = new[]
        {
            "m_collectedItemHash",
            "m_itemCollectHash",
        };

        /// <summary>"已收集道具"集合字段名候选(R19.3)。</summary>
        public static readonly string[] CollectedPropFieldCandidates = new[]
        {
            "m_collectedPropHash",
            "m_propCollectHash",
        };

        /// <summary>"已收集材料"集合字段名候选(R19.4)。</summary>
        public static readonly string[] CollectedMatFieldCandidates = new[]
        {
            "m_collectedMatHash",
            "m_matCollectHash",
        };

        /// <summary>"已钓鱼图鉴"集合字段名候选(R19.5)。</summary>
        public static readonly string[] CollectedFishFieldCandidates = new[]
        {
            "m_collectedFishHash",
            "m_fishCollectHash",
        };

        /// <summary>"已猎物 / 兽类图鉴"集合字段名候选(R19.5)。</summary>
        public static readonly string[] CollectedAnimalFieldCandidates = new[]
        {
            "m_collectedAnimalHash",
            "m_animalCollectHash",
            "m_collectedHuntHash",
            "m_huntCollectHash",
        };

        /// <summary>"已读书籍"集合字段名候选(R19.6)。</summary>
        public static readonly string[] ReadBookFieldCandidates = new[]
        {
            "m_readBookHash",
            "m_bookReadHash",
            "m_readedHash",
            "m_readBookList",
        };

        /// <summary>"已解锁新手引导"集合字段名候选(R19.7)。</summary>
        public static readonly string[] UnlockedGuideFieldCandidates = new[]
        {
            "m_unlockedGuideHash",
            "m_guideUnlockedHash",
            "m_unlockedGuides",
            "m_guideHash",
        };

        /// <summary>"成就点"字段名候选(R19.8)。SaveData / GlobalData 双探测。</summary>
        public static readonly string[] AchievePointFieldCandidates = new[]
        {
            "m_achievePoint",
            "m_achievementPoint",
        };

        /// <summary>"刷新 Steam 状态"方法名候选(R19.9)。SaveData / GlobalData 双探测。</summary>
        public static readonly string[] RefreshSteamMethodCandidates = new[]
        {
            "RefreshSteamAchievement",
            "RefreshSteam",
            "SyncSteamAchievement",
        };

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "成就/图鉴";

        /// <summary>
        /// AvailableIn = Field ∪ Menu。Boot/Combat/Minigame 不在可写集。
        /// 与 design.md §5 22-module 表 achievement 行一致(R2.2 / R19)。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field | SessionMask.Menu;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "DBLoad.Achieve",
            "DBLoad.Item",
            "DBLoad.Prop",
            "DBLoad.Fish",
            "DBLoad.Hunt",
            "DBLoad.Book",
            "DBLoad.Guide",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "unlock-all-achieve": return HandleUnlockAllAchieve(req);
                case "collect-items":      return HandleFillCollection(
                    ItemTableName, CollectedItemFieldCandidates, "物品", "achievement-collect-items-");
                case "collect-props":      return HandleFillCollection(
                    PropTableName, CollectedPropFieldCandidates, "道具", "achievement-collect-props-");
                case "collect-mats":       return HandleFillCollection(
                    MatTableName, CollectedMatFieldCandidates, "材料", "achievement-collect-mats-");
                case "collect-fish-hunt":  return HandleCollectFishHunt();
                case "read-all-books":     return HandleFillCollection(
                    BookTableName, ReadBookFieldCandidates, "书籍", "achievement-read-books-");
                case "unlock-guides":      return HandleFillCollection(
                    GuideTableName, UnlockedGuideFieldCandidates, "新手引导", "achievement-unlock-guides-");
                case "set-point":          return HandleSetPoint(req);
                case "refresh-steam":      return HandleRefreshSteam();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: unlock-all-achieve (R19.1) — BatchOperation,要求二次确认
        // ============================================================

        private CheatResponse HandleUnlockAllAchieve(CheatRequest req)
        {
            // 1) 二次确认闸 —— 该操作触发 Steam API,不可撤销。
            //    UI 必须显式带 args.confirm=true 才放行;否则推 toast 警告并返回 BAD_REQUEST。
            if (!req.GetBool("confirm"))
            {
                Ctx?.Events?.PushToast(
                    "请二次确认成就解锁不可撤销",
                    ToastLevel.Warning);
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "该操作不可撤销,需要 args.confirm=true 二次确认");
            }

            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (Ctx?.Batch == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "BatchOperationRunner 不可用");
            }

            // 2) GlobalData 是 CompleteAchieve / AchieveCompleted 的宿主(跨档持久化)。
            object globalData = save.GlobalDataObj;
            if (globalData == null)
            {
                Ctx?.Events?.PushToast(
                    "GlobalData 未就绪,无法解锁成就",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "GlobalData 未就绪");
            }

            // 3) 解析 CompleteAchieve(int) / AchieveCompleted(int) 方法名。
            //    AchieveCompleted 返回 bool 用于幂等检查;缺失时降级为"无脑 CompleteAchieve",
            //    Steam API 在 GlobalData 内部一般也会做幂等(已解锁的不会重复触发),只是会多走一次反射。
            string completeMethod = ResolveInstanceIntMethod(
                globalData, CompleteAchieveMethodCandidates, "ResolveCompleteAchieve");
            if (string.IsNullOrEmpty(completeMethod))
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持成就解锁",
                    ToastLevel.Warning);
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing,
                    "GlobalData 上未找到 CompleteAchieve/UnlockAchieve/AchieveComplete 方法");
            }
            string completedQueryMethod = ResolveBoolIntQueryMethod(
                globalData, AchieveCompletedMethodCandidates, "ResolveAchieveCompleted");
            // completedQueryMethod 可以为 null(降级为无幂等检查),不阻断流程。

            // 4) 物化 DBLoad.Achieve 全部 id。
            var dic = Ctx.Catalog?.Get(AchieveTableName);
            if (dic == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing,
                    AchieveTableName + " 表不可用");
            }
            var ids = new List<int>(dic.Count);
            foreach (DictionaryEntry kv in dic)
            {
                if (kv.Key is int id) ids.Add(id);
            }
            if (ids.Count == 0)
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "submitted", 0L },
                    { "strategy",  "empty-table" },
                });
            }

            // 5) 入队前先推一次警告 toast —— 确认按钮按下到 batch 真正跑起来之间也告诉用户。
            Ctx?.Events?.PushToast("该操作不可撤销", ToastLevel.Warning);

            string batchId = "achievement-unlock-all-achieve-" + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "解锁全部成就",
                steps: UnlockAchieveSteps(globalData, ids, completeMethod, completedQueryMethod),
                total: ids.Count);
            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// "解锁全部成就"批量 step 迭代器:每条先 AchieveCompleted(id) 幂等查,未完成才 CompleteAchieve(id)。
        /// 单条失败不中止整批。
        /// </summary>
        private IEnumerator<int> UnlockAchieveSteps(
            object globalData, List<int> ids, string completeMethod, string completedQueryMethod)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];

                // 幂等查询:命中失败按"未完成"处理(查询失败也允许 CompleteAchieve 兜底,
                // GlobalData 内部一般也会 dedup,顶多多走一次反射)。
                bool alreadyDone = false;
                if (!string.IsNullOrEmpty(completedQueryMethod))
                {
                    try
                    {
                        alreadyDone = Ctx.Bridge.InvokeSync<bool>(
                            globalData, completedQueryMethod, id);
                    }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(
                            ModuleId + "." + completedQueryMethod + " id=" + id, ex);
                        alreadyDone = false;
                    }
                }

                if (!alreadyDone)
                {
                    try { Ctx.Bridge.Invoke(globalData, completeMethod, id); }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + "." + completeMethod + " id=" + id, ex);
                    }
                }
                yield return id;
            }
        }

        // ============================================================
        // op: collect-items / collect-props / collect-mats / read-all-books / unlock-guides
        //     (R19.2 / 19.3 / 19.4 / 19.6 / 19.7) — 单集合填充
        // ============================================================

        /// <summary>
        /// 通用"把表全部 key 加入 SaveData 上某集合"骨架。
        /// 表不可用 → REFLECTION_MISSING;集合字段全部缺失 → REFLECTION_MISSING + toast 降级。
        /// </summary>
        private CheatResponse HandleFillCollection(
            string tableName, string[] fieldCandidates, string label, string batchPrefix)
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
            var dic = Ctx.Catalog?.Get(tableName);
            if (dic == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing,
                    tableName + " 表不可用");
            }

            string strategy;
            int wrote = FillIntCollection(sd, dic, fieldCandidates, label, out strategy);
            if (string.IsNullOrEmpty(strategy))
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持" + label + "图鉴",
                    ToastLevel.Warning);
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 " + string.Join("/", fieldCandidates) + " 集合");
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "wrote",    (long)wrote },
                { "total",    (long)dic.Count },
                { "strategy", "field:" + strategy },
                { "table",    tableName },
                // 模块没有走 BatchOperation —— 集合 Add 几千条本地操作纳秒级完成,无需分帧。
                // 保留 batchPrefix 形参是为了与 unlock-all-achieve 等真正分帧的 op 在 IPC 文档上
                // 形态一致;若后续要切到 BatchOperation 直接复用前缀。
                { "batchPrefix", batchPrefix },
            });
        }

        // ============================================================
        // op: collect-fish-hunt (R19.5)
        // ============================================================

        /// <summary>
        /// 同时填满 Fish / Hunt 两个图鉴集合。两条路径独立计数:任一成功 ⇒ 整体 ok。
        /// </summary>
        private CheatResponse HandleCollectFishHunt()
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

            int fishWrote = 0, fishTotal = 0;
            string fishStrategy = null;
            var fishDic = catalog.Get(FishTableName);
            if (fishDic != null)
            {
                fishTotal = fishDic.Count;
                fishWrote = FillIntCollection(sd, fishDic, CollectedFishFieldCandidates, "鱼类",
                    out fishStrategy);
            }

            int huntWrote = 0, huntTotal = 0;
            string huntStrategy = null;
            var huntDic = catalog.Get(HuntTableName);
            if (huntDic != null)
            {
                huntTotal = huntDic.Count;
                huntWrote = FillIntCollection(sd, huntDic, CollectedAnimalFieldCandidates, "猎物",
                    out huntStrategy);
            }

            bool anyOk = !string.IsNullOrEmpty(fishStrategy) || !string.IsNullOrEmpty(huntStrategy);
            if (!anyOk)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持钓鱼/打猎图鉴",
                    ToastLevel.Warning);
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing,
                    "Fish / Hunt 图鉴集合全部不可用");
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "fish", new Dictionary<string, object>
                    {
                        { "wrote",    (long)fishWrote },
                        { "total",    (long)fishTotal },
                        { "strategy", fishStrategy ?? string.Empty },
                    } },
                { "hunt", new Dictionary<string, object>
                    {
                        { "wrote",    (long)huntWrote },
                        { "total",    (long)huntTotal },
                        { "strategy", huntStrategy ?? string.Empty },
                    } },
            });
        }

        // ============================================================
        // op: set-point (R19.8)
        // ============================================================

        private CheatResponse HandleSetPoint(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("points"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 points");
            }
            int points = req.GetInt("points");

            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            // 1) 先 SaveData。FieldInfo 命中即写;命中并写成功直接返回。
            object sd = save.SaveDataObj;
            if (sd != null)
            {
                string hitField = TryWriteIntField(sd, AchievePointFieldCandidates, points);
                if (!string.IsNullOrEmpty(hitField))
                {
                    return CheatResponse.Ok(new Dictionary<string, object>
                    {
                        { "points",   (long)points },
                        { "target",   "SaveData" },
                        { "strategy", "field:" + hitField },
                    });
                }
            }

            // 2) SaveData 上没有 → 兜底到 GlobalData。
            object gd = save.GlobalDataObj;
            if (gd != null)
            {
                string hitField = TryWriteIntField(gd, AchievePointFieldCandidates, points);
                if (!string.IsNullOrEmpty(hitField))
                {
                    return CheatResponse.Ok(new Dictionary<string, object>
                    {
                        { "points",   (long)points },
                        { "target",   "GlobalData" },
                        { "strategy", "field:" + hitField },
                    });
                }
            }

            // 3) 都没有 → 反射缺失。
            Ctx?.Events?.PushToast("该游戏版本不支持成就点修改", ToastLevel.Warning);
            return CheatResponse.Error(
                CheatIpcServer.ErrorReflectionMissing,
                "SaveData / GlobalData 上未找到 " + string.Join("/", AchievePointFieldCandidates) + " 字段");
        }

        // ============================================================
        // op: refresh-steam (R19.9)
        // ============================================================

        private CheatResponse HandleRefreshSteam()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            // 1) 先 SaveData。
            object sd = save.SaveDataObj;
            if (sd != null)
            {
                string method = ResolveInstanceNoArgMethod(
                    sd, RefreshSteamMethodCandidates, "ResolveRefreshSteam.Save");
                if (!string.IsNullOrEmpty(method))
                {
                    try { Ctx.Bridge.Invoke(sd, method); }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + ".refresh-steam SaveData." + method, ex);
                        return CheatResponse.FromException(ex);
                    }
                    return CheatResponse.Ok(new Dictionary<string, object>
                    {
                        { "target", "SaveData" },
                        { "method", method },
                    });
                }
            }

            // 2) SaveData 上没有 → 兜底到 GlobalData。
            object gd = save.GlobalDataObj;
            if (gd != null)
            {
                string method = ResolveInstanceNoArgMethod(
                    gd, RefreshSteamMethodCandidates, "ResolveRefreshSteam.Global");
                if (!string.IsNullOrEmpty(method))
                {
                    try { Ctx.Bridge.Invoke(gd, method); }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + ".refresh-steam GlobalData." + method, ex);
                        return CheatResponse.FromException(ex);
                    }
                    return CheatResponse.Ok(new Dictionary<string, object>
                    {
                        { "target", "GlobalData" },
                        { "method", method },
                    });
                }
            }

            // 3) 都没有 → 反射缺失。
            Ctx?.Events?.PushToast(
                "该游戏版本不支持 Steam 状态刷新",
                ToastLevel.Warning);
            return CheatResponse.Error(
                CheatIpcServer.ErrorReflectionMissing,
                "SaveData / GlobalData 上未找到 " + string.Join("/", RefreshSteamMethodCandidates) + " 方法");
        }

        // ============================================================
        // 辅助:集合 / 字段 / 方法探测
        // ============================================================

        /// <summary>
        /// 把 <paramref name="dic"/> 的全部 int key 加入 SaveData 上 <paramref name="fieldCandidates"/>
        /// 中第一个命中的集合。返回写入条数;<paramref name="strategy"/> 输出命中的字段名,
        /// 全部缺失时输出 null。
        /// 集合需暴露 <c>Add(int)</c>(HashSet&lt;int&gt; / List&lt;int&gt; / SortedSet&lt;int&gt;
        /// 都满足);未命中 Add(int) 时降级为输出 null,由调用方走 toast + REFLECTION_MISSING。
        /// </summary>
        private int FillIntCollection(
            object sd, IDictionary dic, string[] fieldCandidates, string label,
            out string strategy)
        {
            strategy = null;
            if (sd == null || dic == null) return 0;

            // 1) 探测候选字段。命中第一个非 null 的视为有效。
            object collection = null;
            string hitField = null;
            for (int i = 0; i < fieldCandidates.Length; i++)
            {
                string name = fieldCandidates[i];
                IEnumerable raw;
                try { raw = Ctx.Bridge.ReadField<IEnumerable>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + "." + label + " read " + name, ex);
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

            // 2) 解析 Add(int)。
            MethodInfo addMethod = null;
            try
            {
                addMethod = collection.GetType().GetMethod(
                    "Add",
                    BindingFlags.Public | BindingFlags.Instance,
                    binder: null,
                    types: new[] { typeof(int) },
                    modifiers: null);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + "." + label + " resolve Add(int)", ex);
            }
            if (addMethod == null) return 0;

            // 3) 遍历 dic.Keys 并 Add。HashSet 重复 Add 自然幂等。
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
                    Ctx?.Log?.Exception(ModuleId + "." + label + " Add id=" + id, ex);
                }
            }
            strategy = hitField;
            return wrote;
        }

        /// <summary>
        /// 在 <paramref name="target"/> 上按 <paramref name="fieldCandidates"/> 顺序探测可写
        /// int 字段;命中第一个即调 <see cref="GameBridge.GameBridge.WriteFieldSync"/> 写入。
        /// 返回命中的字段名,全部缺失返回 null。
        /// </summary>
        private string TryWriteIntField(object target, string[] fieldCandidates, int value)
        {
            if (target == null) return null;
            var bridge = Ctx?.Bridge;
            if (bridge == null) return null;
            var targetType = target.GetType();

            for (int i = 0; i < fieldCandidates.Length; i++)
            {
                string name = fieldCandidates[i];
                FieldInfo fi;
                try { fi = bridge.Cache.ResolveField(targetType, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".set-point resolve " + name, ex);
                    continue;
                }
                if (fi == null) continue;

                try
                {
                    bridge.WriteFieldSync(target, name, value);
                    return name;
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".set-point write " + name, ex);
                    // 写失败继续尝试下一个候选
                }
            }
            return null;
        }

        /// <summary>
        /// 在 <paramref name="target"/> 类型上按 <paramref name="candidates"/> 顺序探测
        /// <c>void XXX(int)</c> 实例方法;命中即返回方法名,全部缺失返回 null。
        /// </summary>
        private string ResolveInstanceIntMethod(object target, string[] candidates, string debugTag)
        {
            if (target == null) return null;
            var t = target.GetType();
            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                MethodInfo mi;
                try
                {
                    mi = t.GetMethod(
                        name,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        binder: null,
                        types: new[] { typeof(int) },
                        modifiers: null);
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + "." + debugTag + " " + name, ex);
                    mi = null;
                }
                if (mi != null) return name;
            }
            return null;
        }

        /// <summary>
        /// 在 <paramref name="target"/> 类型上按 <paramref name="candidates"/> 顺序探测
        /// <c>bool XXX(int)</c> 实例方法;命中即返回方法名,全部缺失返回 null。
        /// </summary>
        private string ResolveBoolIntQueryMethod(object target, string[] candidates, string debugTag)
        {
            if (target == null) return null;
            var t = target.GetType();
            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                MethodInfo mi;
                try
                {
                    mi = t.GetMethod(
                        name,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        binder: null,
                        types: new[] { typeof(int) },
                        modifiers: null);
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + "." + debugTag + " " + name, ex);
                    mi = null;
                }
                if (mi != null && mi.ReturnType == typeof(bool)) return name;
            }
            return null;
        }

        /// <summary>
        /// 在 <paramref name="target"/> 类型上按 <paramref name="candidates"/> 顺序探测
        /// 无形参实例方法;命中即返回方法名,全部缺失返回 null。
        /// </summary>
        private string ResolveInstanceNoArgMethod(object target, string[] candidates, string debugTag)
        {
            if (target == null) return null;
            var t = target.GetType();
            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                MethodInfo mi;
                try
                {
                    mi = t.GetMethod(
                        name,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        binder: null,
                        types: Type.EmptyTypes,
                        modifiers: null);
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + "." + debugTag + " " + name, ex);
                    mi = null;
                }
                if (mi != null) return name;
            }
            return null;
        }
    }
}
