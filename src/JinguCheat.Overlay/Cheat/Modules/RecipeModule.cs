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
    /// 食谱 / 丹方 / 锻造 / 感悟模块 <c>recipe</c>。详见 design.md §M6 与 requirements.md R7.1-R7.7。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.6):
    /// <list type="bullet">
    /// <item><description><c>unlock-danfang</c>(R7.1):BatchOperation,遍历 <c>DBLoad.DanFang</c> 全表,
    ///     逐个调 <c>SaveData.LearnDanFang(id)</c>(候选名 <see cref="LearnDanFangMethodCandidates"/>)。</description></item>
    /// <item><description><c>unlock-dazao</c>(R7.2):BatchOperation,遍历 <c>DBLoad.DaZao</c> 全表,
    ///     候选名 <see cref="LearnDaZaoMethodCandidates"/>。</description></item>
    /// <item><description><c>unlock-recipe</c>(R7.3):args { recipeType: "danfang"|"dazao"|"all" } 路由到
    ///     上述两个之一或全部 —— "all" 路径会顺序提交两个独立批次,响应内的
    ///     <c>batchIds</c> 数组同时包含两个 id。</description></item>
    /// <item><description><c>active-ganwu</c>(R7.4):args.id 仅激活该 id;不传 id 则遍历
    ///     <c>DBLoad.GanWu</c> 全表(为 BatchOperation)。候选名 <see cref="ActiveGanWuMethodCandidates"/>。</description></item>
    /// <item><description><c>read-all-books</c>(R7.7):把 SaveData 上的"已读丹方"/"已读锻造"/"已读书籍"
    ///     三类集合填满,候选字段名见 <see cref="ReadDanFangFieldCandidates"/> /
    ///     <see cref="ReadDaZaoFieldCandidates"/> / <see cref="ReadBookFieldCandidates"/>。</description></item>
    /// <item><description><c>test-synth</c>(R7.6):args { danFangId } 调
    ///     <see cref="UIManagerProxy.OpenUI(string, object[])"/>(<c>WindowType.LianDanWindow, danFangId</c>),
    ///     提供"试做"功能 —— 直接打开炼丹界面,绕过寻找 NPC 的剧情流程。</description></item>
    /// <item><description><c>stats</c>(R7.5):返回四个分组统计
    ///     <c>{ danfang: { total, learned }, dazao: {...}, ganwu: {...}, recipe: { total } }</c>;
    ///     <c>total</c> 来自 catalog Dic.Count,<c>learned</c> 取 SaveData 上对应集合的 Count
    ///     —— SaveData 不可用时 learned 全部归零,UI 仍能渲染图鉴。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>方法名候选</b>:不同版本游戏在"学习一招丹方/锻造图/感悟"上的方法名可能漂移,
    /// 优先 <c>LearnXxx</c> / <c>UnlockXxx</c> / <c>AddXxx</c> / <c>ReadXxx</c> 顺序探测;
    /// 全部缺失时 → 返回 REFLECTION_MISSING + toast,模块降级。
    /// </para>
    /// <para>
    /// <b>SaveData == null 静默</b>:写入 op 在 <see cref="SaveManagerWrapper.IsReady"/> = false 时返回
    /// SESSION_FORBIDDEN;<c>stats</c> 路径仍允许返回 catalog 全表 total(learned 全 0),
    /// 与 EquipmentModule.list 一致的"无存档时仍可看图鉴"语义。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;
    /// 模块自身不做战斗判定,写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>持久化</b>:本模块没有需要长期保存的运行期状态(开关、倍率等都没有),
    /// <see cref="CheatModuleBase.Snapshot"/> / <see cref="CheatModuleBase.Restore"/> 走基类默认实现
    /// (返回 null / no-op)。
    /// </para>
    /// </remarks>
    public sealed class RecipeModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "recipe";

        /// <summary>丹方静态表名(R7.1 / R7.5)。</summary>
        public const string DanFangTableName = "DBLoad.DanFang";

        /// <summary>锻造静态表名(R7.2 / R7.5)。</summary>
        public const string DaZaoTableName = "DBLoad.DaZao";

        /// <summary>感悟静态表名(R7.4 / R7.5)。可能在游戏版本中缺失,缺失时 stats / active-ganwu 降级。</summary>
        public const string GanWuTableName = "DBLoad.GanWu";

        /// <summary>炼丹窗口 <c>WindowType</c> 字面量(R7.6 test-synth)。</summary>
        public const string LianDanWindowName = "LianDanWindow";

        /// <summary>
        /// "学习丹方"方法名候选(R7.1)。按顺序探测,第一个命中的视为生效;
        /// 全部缺失时返回 REFLECTION_MISSING。
        /// </summary>
        public static readonly string[] LearnDanFangMethodCandidates = new[]
        {
            "LearnDanFang",
            "UnlockDanFang",
            "AddDanFang",
            "ReadDanFang",
        };

        /// <summary>"学习锻造图"方法名候选(R7.2)。</summary>
        public static readonly string[] LearnDaZaoMethodCandidates = new[]
        {
            "LearnDaZao",
            "UnlockDaZao",
            "AddDaZao",
            "ReadDaZao",
        };

        /// <summary>"激活感悟"方法名候选(R7.4)。</summary>
        public static readonly string[] ActiveGanWuMethodCandidates = new[]
        {
            "ActiveGanWu",
            "UnlockGanWu",
            "AddGanWu",
            "LearnGanWu",
        };

        /// <summary>SaveData 上"已读丹方"集合的字段名候选(R7.7 read-all-books / stats learned 兼用)。</summary>
        public static readonly string[] ReadDanFangFieldCandidates = new[]
        {
            "m_readDanFangHash",
            "m_danFangReadHash",
            "m_readDanFang",
        };

        /// <summary>SaveData 上"已读锻造图"集合的字段名候选。</summary>
        public static readonly string[] ReadDaZaoFieldCandidates = new[]
        {
            "m_readDaZaoHash",
            "m_daZaoReadHash",
            "m_readDaZao",
        };

        /// <summary>SaveData 上"已读书籍"集合的字段名候选(R7.7)。</summary>
        public static readonly string[] ReadBookFieldCandidates = new[]
        {
            "m_readBookHash",
            "m_bookReadHash",
            "m_readedHash",
            "m_readBookList",
        };

        /// <summary>
        /// SaveData 上"已学丹方"集合字段名候选(R7.5 stats learned 计数)。
        /// 与"已读丹方"语义重叠时通常是同一个字段,这里保留独立列表以便 schema 漂移。
        /// </summary>
        public static readonly string[] LearnedDanFangFieldCandidates = new[]
        {
            "m_danFangHash",
            "m_learnedDanFangHash",
            "m_unlockedDanFangs",
            "m_danFangs",
            "m_readDanFangHash",
        };

        /// <summary>SaveData 上"已学锻造图"集合字段名候选(R7.5)。</summary>
        public static readonly string[] LearnedDaZaoFieldCandidates = new[]
        {
            "m_daZaoHash",
            "m_learnedDaZaoHash",
            "m_unlockedDaZaos",
            "m_daZaos",
            "m_readDaZaoHash",
        };

        /// <summary>SaveData 上"已激活感悟"集合字段名候选(R7.5)。</summary>
        public static readonly string[] ActivedGanWuFieldCandidates = new[]
        {
            "m_ganWuHash",
            "m_activedGanWuHash",
            "m_activeGanWuHash",
            "m_ganWuActivedHash",
            "m_unlockedGanWuHash",
        };

        // ---- 注入钩子(internal 暴露给单元测试 / 主控装配) ---------------------

        /// <summary>
        /// 直接注入 <see cref="UIManagerProxy"/>(覆盖默认在 <see cref="OnRegisterCore"/> 中基于
        /// <see cref="CheatContext.Bridge"/> 构造的实例)。仅供单元测试 / 主控装配使用。
        /// </summary>
        internal UIManagerProxy UIManagerProxyOverride { get; set; }

        // ---- 私有运行时状态 ------------------------------------------------

        // 缓存解析后的方法名;null + resolved=true 表示"已确认缺失",后续 op 直接短路返回 REFLECTION_MISSING。
        private string _learnDanFangMethodName;
        private bool _learnDanFangResolved;
        private string _learnDaZaoMethodName;
        private bool _learnDaZaoResolved;
        private string _activeGanWuMethodName;
        private bool _activeGanWuResolved;

        /// <summary><see cref="OnRegisterCore"/> 阶段确定的 UIManager 反射代理(R7.6 test-synth 使用)。</summary>
        private UIManagerProxy _ui;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "丹方/锻造/食谱/感悟";

        /// <summary>
        /// AvailableIn = Field ∪ Minigame。Boot/Menu/Combat 不在可写集。
        /// 与 design.md §5 22-module 表 recipe 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field | SessionMask.Minigame;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "DBLoad.DanFang",
            "DBLoad.DaZao",
        };

        // ---- 生命周期 -----------------------------------------------------

        /// <summary>
        /// 注入依赖之后建立 <see cref="UIManagerProxy"/>。优先取 <see cref="UIManagerProxyOverride"/>,
        /// 否则基于 <see cref="CheatContext.Bridge"/> 自建。与 <see cref="GmConsoleModule"/> 同款套路。
        /// </summary>
        protected override void OnRegisterCore()
        {
            _ui = UIManagerProxyOverride;
            if (_ui == null && Ctx?.Bridge != null)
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
                case "unlock-danfang":  return HandleUnlockKind(RecipeKind.DanFang);
                case "unlock-dazao":    return HandleUnlockKind(RecipeKind.DaZao);
                case "unlock-recipe":   return HandleUnlockRecipe(req);
                case "active-ganwu":    return HandleActiveGanWu(req);
                case "read-all-books":  return HandleReadAllBooks();
                case "test-synth":      return HandleTestSynth(req);
                case "stats":           return HandleStats();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: unlock-danfang / unlock-dazao (R7.1 / R7.2) — BatchOperation
        // ============================================================

        /// <summary>三选一的"配方种类"标记。仅在内部分发用,不暴露到 IPC。</summary>
        private enum RecipeKind { DanFang, DaZao }

        private CheatResponse HandleUnlockKind(RecipeKind kind)
        {
            return SubmitLearnBatch(kind);
        }

        /// <summary>
        /// 共享的"批量学习"提交逻辑:两种 op (unlock-danfang / unlock-dazao) 区别仅在
        /// <paramref name="kind"/> 选择的表 + 候选方法集合。
        /// </summary>
        private CheatResponse SubmitLearnBatch(RecipeKind kind)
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
            string tableName = kind == RecipeKind.DanFang ? DanFangTableName : DaZaoTableName;
            string label     = kind == RecipeKind.DanFang ? "丹方"        : "锻造图";
            string prefix    = kind == RecipeKind.DanFang ? "recipe-unlock-danfang-" : "recipe-unlock-dazao-";

            var catalog = Ctx?.Catalog;
            var dic = catalog?.Get(tableName);
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    tableName + " 表不可用");
            }

            // 先解析方法名,失败立即拒绝,避免提交一个空跑的 batch。
            string method = ResolveLearnMethodName(kind);
            if (string.IsNullOrEmpty(method))
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持" + label + "解锁",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 " + label + " 学习方法");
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
                steps: LearnSteps(ids, method),
                total: ids.Count);
            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// "学习配方"批量 step 迭代器:每次 yield 推进一个 id。
        /// 单条失败不中止整批,与 EquipmentModule.give-all-equips / WuXueModule.unlock-all 语义一致。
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
        // op: unlock-recipe (R7.3) — 路由
        // ============================================================

        /// <summary>
        /// args.recipeType ∈ { "danfang", "dazao", "all" }。"all" 路径顺序提交两个独立批次,
        /// 响应 data 内 <c>batchIds</c> 携带 [danfangBatchId, dazaoBatchId];任一批次入队失败
        /// 整体降级为对应错误响应(失败语义透传 BatchOperationRunner.Submit 的 BUSY / REFLECTION_MISSING)。
        /// </summary>
        private CheatResponse HandleUnlockRecipe(CheatRequest req)
        {
            string recipeType = req.GetString("recipeType", "all");
            if (string.IsNullOrEmpty(recipeType)) recipeType = "all";

            switch (recipeType.ToLowerInvariant())
            {
                case "danfang": return HandleUnlockKind(RecipeKind.DanFang);
                case "dazao":   return HandleUnlockKind(RecipeKind.DaZao);
                case "all":     return HandleUnlockAll();
                default:
                    return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                        "recipeType 仅支持 danfang / dazao / all,实际 " + recipeType);
            }
        }

        /// <summary>
        /// "all" 路径:依次提交丹方 + 锻造两批。任一失败即返回该批错误(已成功提交的另一批不回滚 ——
        /// 用户语义上"已经在跑"的批次理应继续,与 BatchOperationRunner.Cancel 解耦)。
        /// </summary>
        private CheatResponse HandleUnlockAll()
        {
            // 先提交丹方,失败直接返回。BatchOperationRunner 内部已经做了 BUSY / 队列保护。
            var danResp = SubmitLearnBatch(RecipeKind.DanFang);
            if (!danResp.IsOk) return danResp;
            string danBatchId = TryReadBatchId(danResp.Data);

            var zaoResp = SubmitLearnBatch(RecipeKind.DaZao);
            if (!zaoResp.IsOk) return zaoResp;
            string zaoBatchId = TryReadBatchId(zaoResp.Data);

            var ids = new List<object>(2);
            if (!string.IsNullOrEmpty(danBatchId)) ids.Add(danBatchId);
            if (!string.IsNullOrEmpty(zaoBatchId)) ids.Add(zaoBatchId);

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "batchIds", ids },
                { "danFangBatchId", danBatchId ?? string.Empty },
                { "daZaoBatchId",   zaoBatchId ?? string.Empty },
            });
        }

        /// <summary>从 <c>BatchOperationRunner.Submit</c> 返回的 data 字典中读 <c>batchId</c>。</summary>
        private static string TryReadBatchId(object data)
        {
            if (data is IDictionary<string, object> dict
                && dict.TryGetValue("batchId", out var v)
                && v is string s)
            {
                return s;
            }
            return null;
        }

        // ============================================================
        // op: active-ganwu (R7.4)
        // ============================================================

        /// <summary>
        /// args.id 单个;不传 id 则遍历 <c>DBLoad.GanWu</c> 全表(走 BatchOperation)。
        /// GanWu 表在游戏中可能缺失(design.md §M6 标注"可缺失"),缺失时返回 REFLECTION_MISSING。
        /// </summary>
        private CheatResponse HandleActiveGanWu(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            string method = ResolveActiveGanWuMethodName();
            if (string.IsNullOrEmpty(method))
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持感悟激活",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 ActiveGanWu / UnlockGanWu 等方法");
            }

            // 单 id 路径:同步触发,UI 端在按按钮后立即得到反馈。
            if (req.Args != null && req.Args.ContainsKey("id"))
            {
                int id = req.GetInt("id");
                var sd = save.SaveDataObj;
                if (sd != null)
                {
                    try { Ctx.Bridge.Invoke(sd, method, id); }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + "." + method + " id=" + id, ex);
                        return CheatResponse.FromException(ex);
                    }
                }
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "id",     (long)id },
                    { "method", method },
                });
            }

            // 全表路径:走 BatchOperation,与 unlock-danfang / unlock-dazao 行为一致。
            if (Ctx?.Batch == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "BatchOperationRunner 不可用");
            }
            var dic = Ctx?.Catalog?.Get(GanWuTableName);
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    GanWuTableName + " 表不可用");
            }
            var ids = new List<int>(dic.Count);
            foreach (DictionaryEntry kv in dic)
            {
                if (kv.Key is int id) ids.Add(id);
            }
            if (ids.Count == 0)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    GanWuTableName + " 中没有可激活项");
            }

            string batchId = "recipe-active-ganwu-" + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "激活全部感悟",
                steps: LearnSteps(ids, method),
                total: ids.Count);
            return Ctx.Batch.Submit(op);
        }

        // ============================================================
        // op: read-all-books (R7.7)
        // ============================================================

        /// <summary>
        /// 把 SaveData 上的"已读丹方 / 已读锻造 / 已读书籍"三类集合填满。
        /// 三个表至少一个成功 ⇒ 整体 ok;否则 REFLECTION_MISSING + toast。
        /// </summary>
        private CheatResponse HandleReadAllBooks()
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

            int danfangWrote = FillReadHash(sd, catalog, DanFangTableName, ReadDanFangFieldCandidates,
                out string danfangStrategy);
            int dazaoWrote = FillReadHash(sd, catalog, DaZaoTableName, ReadDaZaoFieldCandidates,
                out string dazaoStrategy);
            // 书籍表(DBLoad.Book)未在 catalog 默认 32 表中预置 m_dic 探测,Get 同样会触发反射。
            int bookWrote = FillReadHash(sd, catalog, "DBLoad.Book", ReadBookFieldCandidates,
                out string bookStrategy);

            bool anyOk = !string.IsNullOrEmpty(danfangStrategy)
                       || !string.IsNullOrEmpty(dazaoStrategy)
                       || !string.IsNullOrEmpty(bookStrategy);
            if (!anyOk)
            {
                Ctx?.Events?.PushToast("该游戏版本不支持已读集合", ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "DanFang / DaZao / Book 已读集合字段全部不可用");
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "danfang", new Dictionary<string, object>
                    { { "wrote", (long)danfangWrote }, { "strategy", danfangStrategy ?? string.Empty } } },
                { "dazao", new Dictionary<string, object>
                    { { "wrote", (long)dazaoWrote },   { "strategy", dazaoStrategy ?? string.Empty   } } },
                { "book", new Dictionary<string, object>
                    { { "wrote", (long)bookWrote },    { "strategy", bookStrategy ?? string.Empty    } } },
            });
        }

        /// <summary>
        /// 把 <paramref name="catalog"/>.Get(<paramref name="tableName"/>) 的全部 key 写入 SaveData
        /// 上候选字段中第一个命中的"已读集合"。返回写入条数;<paramref name="strategy"/> 输出命中的
        /// 字段名,全部缺失时输出空串。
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
                    Ctx?.Log?.Exception(ModuleId + ".read-all-books " + name, ex);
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
                Ctx?.Log?.Exception(ModuleId + ".read-all-books resolve Add(int)", ex);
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
                    Ctx?.Log?.Exception(ModuleId + ".read-all-books " + tableName + " id=" + id, ex);
                }
            }
            return wrote;
        }

        // ============================================================
        // op: test-synth (R7.6)
        // ============================================================

        /// <summary>
        /// args { danFangId } 调 <c>UIManager.OpenUI(WindowType.LianDanWindow, danFangId)</c>,
        /// 直接打开炼丹界面试做该丹方,绕过寻找 NPC 流程。
        /// </summary>
        private CheatResponse HandleTestSynth(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("danFangId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 danFangId");
            }
            int danFangId = req.GetInt("danFangId");

            if (_ui == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "UIManagerProxy 未就绪");
            }

            var bridge = Ctx?.Bridge;
            if (bridge == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "Bridge 未注入");
            }

            // WindowType.LianDanWindow 可用性预检 —— EnumValue 命中失败缓存,下次调用零开销。
            if (bridge.EnumValue(UIManagerProxy.DefaultWindowTypeEnumName, LianDanWindowName) == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorWindowNotFound,
                    "WindowType." + LianDanWindowName + " 在当前游戏版本中不可用");
            }

            // OpenUI 的第二个形参对应 IL 签名里的 object[],UIManagerProxy 内部已把 args 整体作为
            // 一个实参传入(详见 UIManagerProxy.OpenUI 的 IL 注释)。这里 (LianDanWindow, danFangId)
            // 即等价于游戏内 UIManager.OpenUI(WindowType.LianDanWindow, danFangId)。
            try
            {
                _ui.OpenUI(LianDanWindowName, danFangId);
            }
            catch (Exception ex)
            {
                return CheatResponse.FromException(ex);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "danFangId", (long)danFangId },
                { "window",    LianDanWindowName },
            });
        }

        // ============================================================
        // op: stats (R7.5)
        // ============================================================

        /// <summary>
        /// 返回四个分组统计:<c>{ danfang: { total, learned }, dazao: {...}, ganwu: {...}, recipe: { total } }</c>。
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item><description><c>recipe.total</c>:design.md / requirements.md 的"食谱"在游戏内对应丹方 + 锻造两类配方,
        ///     这里取两个 catalog Dic.Count 之和,对应 R7.5 UI 上"食谱"分组的总数文案。</description></item>
        /// <item><description><c>learned</c>:扫 SaveData 上对应集合,取 <see cref="ICollection.Count"/>;
        ///     字段不可用时返回 0,UI 不应阻断。</description></item>
        /// <item><description>SaveData 未就绪时仅 total 有值,learned 全部 0 —— 与 EquipmentModule.list 的"无存档时仍可看图鉴"
        ///     语义一致。</description></item>
        /// </list>
        /// </remarks>
        private CheatResponse HandleStats()
        {
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }

            int danFangTotal = catalog.Get(DanFangTableName)?.Count ?? 0;
            int daZaoTotal   = catalog.Get(DaZaoTableName)?.Count ?? 0;
            int ganWuTotal   = catalog.Get(GanWuTableName)?.Count ?? 0;
            int recipeTotal  = danFangTotal + daZaoTotal;

            // SaveData 未就绪也允许 stats:learned 走默认 0。
            int danFangLearned = 0, daZaoLearned = 0, ganWuLearned = 0;
            string danFangStrategy = string.Empty;
            string daZaoStrategy   = string.Empty;
            string ganWuStrategy   = string.Empty;

            var save = Ctx?.Save;
            object sd = null;
            if (save != null && save.IsReady)
            {
                try { sd = save.SaveDataObj; } catch { sd = null; }
            }
            if (sd != null)
            {
                danFangLearned = ReadCollectionCount(sd, LearnedDanFangFieldCandidates, out danFangStrategy);
                daZaoLearned   = ReadCollectionCount(sd, LearnedDaZaoFieldCandidates,   out daZaoStrategy);
                ganWuLearned   = ReadCollectionCount(sd, ActivedGanWuFieldCandidates,   out ganWuStrategy);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "danfang", new Dictionary<string, object>
                    {
                        { "total",    (long)danFangTotal },
                        { "learned",  (long)danFangLearned },
                        { "strategy", danFangStrategy ?? string.Empty },
                    } },
                { "dazao", new Dictionary<string, object>
                    {
                        { "total",    (long)daZaoTotal },
                        { "learned",  (long)daZaoLearned },
                        { "strategy", daZaoStrategy ?? string.Empty },
                    } },
                { "ganwu", new Dictionary<string, object>
                    {
                        { "total",    (long)ganWuTotal },
                        { "learned",  (long)ganWuLearned },
                        { "strategy", ganWuStrategy ?? string.Empty },
                    } },
                { "recipe", new Dictionary<string, object>
                    {
                        { "total", (long)recipeTotal },
                    } },
            });
        }

        /// <summary>
        /// 在 SaveData 上按 <paramref name="candidates"/> 顺序探测集合字段,返回首个命中字段的元素数。
        /// 集合不实现 <see cref="ICollection"/> 或为 null 时返回 0;<paramref name="strategy"/>
        /// 输出命中字段名(全部缺失时为空串)。
        /// </summary>
        private int ReadCollectionCount(object sd, string[] candidates, out string strategy)
        {
            strategy = string.Empty;
            if (sd == null || candidates == null) return 0;
            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
                IEnumerable raw;
                try { raw = Ctx?.Bridge?.ReadField<IEnumerable>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".stats read " + name, ex);
                    continue;
                }
                if (raw == null) continue;

                strategy = name;
                if (raw is ICollection col) return col.Count;

                // 非 ICollection(罕见):枚举一遍计数。
                int count = 0;
                foreach (var _ in raw) count++;
                return count;
            }
            return 0;
        }

        // ============================================================
        // 辅助:方法名解析
        // ============================================================

        private string ResolveLearnMethodName(RecipeKind kind)
        {
            switch (kind)
            {
                case RecipeKind.DanFang:
                    return ResolveCandidate(
                        ref _learnDanFangMethodName, ref _learnDanFangResolved,
                        LearnDanFangMethodCandidates,
                        debugTag: "ResolveLearnDanFang");
                case RecipeKind.DaZao:
                    return ResolveCandidate(
                        ref _learnDaZaoMethodName, ref _learnDaZaoResolved,
                        LearnDaZaoMethodCandidates,
                        debugTag: "ResolveLearnDaZao");
                default:
                    return null;
            }
        }

        private string ResolveActiveGanWuMethodName()
        {
            return ResolveCandidate(
                ref _activeGanWuMethodName, ref _activeGanWuResolved,
                ActiveGanWuMethodCandidates,
                debugTag: "ResolveActiveGanWu");
        }

        /// <summary>
        /// 在 SaveData 类型上按 <paramref name="candidates"/> 顺序探测 <c>void XXX(int)</c> 实例方法。
        /// 命中即缓存(<paramref name="cachedName"/> + <paramref name="resolved"/>=true),失败也缓存
        /// (cachedName=null + resolved=true) —— SaveData 未就绪不视为永久失败,下次仍会重新尝试。
        /// </summary>
        private string ResolveCandidate(
            ref string cachedName, ref bool resolved,
            string[] candidates, string debugTag)
        {
            if (resolved) return cachedName;

            var sd = Ctx?.Save?.SaveDataObj;
            if (sd == null) return null;   // 不缓存:SaveData 还没就绪不算永久失败
            var sdType = sd.GetType();

            for (int i = 0; i < candidates.Length; i++)
            {
                string name = candidates[i];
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
                    Ctx?.Log?.Exception(ModuleId + "." + debugTag + " " + name, ex);
                    mi = null;
                }
                if (mi != null)
                {
                    cachedName = name;
                    resolved = true;
                    return cachedName;
                }
            }
            // 全部缺失 → 永久缓存为 null
            cachedName = null;
            resolved = true;
            return null;
        }
    }
}
