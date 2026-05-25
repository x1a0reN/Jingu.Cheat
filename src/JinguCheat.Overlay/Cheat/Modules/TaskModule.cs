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
    /// 任务模块 <c>task</c>。详见 design.md §M12(M10 Task_Module 段落)与
    /// requirements.md R11.1-R11.9。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.10):
    /// <list type="bullet">
    /// <item><description><c>list</c>(R11.1):遍历 <c>SaveData.m_taskDic</c>,每个 TaskInfo 返回
    ///     <c>{ id, name, state, branch, isMain, description }</c>。<c>state</c> 来自
    ///     <see cref="StateFieldCandidates"/> 解析(TaskState 枚举:未接 / 进行中 / 已完成 / 失败)。</description></item>
    /// <item><description><c>receive</c>(R11.2):args { taskId } → <see cref="SaveManagerWrapper.ReceiveTask"/>。</description></item>
    /// <item><description><c>complete</c>(R11.3):args { taskId } → 先 ReceiveTask(false) 再
    ///     CompleteTask(true) 实现"自动补 Receive"语义。游戏自身的 ReceiveTask 是幂等的,
    ///     即使任务已接受重复 Receive 也只是 no-op。</description></item>
    /// <item><description><c>fail</c>(R11.4):args { taskId } → <see cref="SaveManagerWrapper.FailTask"/>。</description></item>
    /// <item><description><c>complete-main</c>(R11.5):BatchOperation 遍历主线任务(<c>isMain=true</c>),
    ///     逐条 ReceiveTask + CompleteTask。</description></item>
    /// <item><description><c>complete-side</c>(R11.6):BatchOperation 遍历支线任务(<c>isMain=false</c>)。</description></item>
    /// <item><description><c>clear-failed</c>(R11.7):把所有 <c>m_state=Failed</c> 的任务从
    ///     <c>m_taskDic</c> 移除;先尝试 RemoveTask(int) 候选方法,失败回退到 IDictionary.Remove。</description></item>
    /// <item><description><c>unlock-all-dialogs</c>(R11.8):遍历 <c>DBLoad.Dialog</c> 表把所有
    ///     id 加入 SaveData 上对话进度集合 <c>m_dialogHash</c> / <c>m_unlockedDialogs</c>。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>主线 / 支线判定</b>:<c>TaskData.m_branch</c> 是 int,0/1 哪个代表主线由游戏决定。
    /// <see cref="OnRegisterCore"/> 时遍历 <c>DBLoad.Task</c> 表按 m_branch 分组并按计数排序,
    /// 取较少的一组作为"主线"候选(主线任务一般少于支线)。结果缓存为
    /// <see cref="_mainTaskIds"/> / <see cref="_sideTaskIds"/>。
    /// </para>
    /// <para>
    /// <b>用户切换映射</b>:complete-main / complete-side 的 args 接受可选 <c>branchOverride</c>:
    /// <list type="bullet">
    /// <item><description><c>"swap"</c>:本次调用临时反转主线 / 支线集合。</description></item>
    /// <item><description><c>"persist-swap"</c>:翻转 <see cref="_branchSwapped"/> 持久化标志,
    ///     后续调用都按反转后的映射执行,直到再次 persist-swap。</description></item>
    /// <item><description>未提供 / 其他:按 <see cref="_branchSwapped"/> 当前状态执行。</description></item>
    /// </list>
    /// 持久化标志通过 <see cref="Snapshot"/> / <see cref="Restore"/> 序列化跟随 ProfileManager 切换。
    /// </para>
    /// <para>
    /// <b>SaveData 未就绪</b>:所有 op 在 <see cref="SaveManagerWrapper.IsReady"/> 不通过时返回
    /// SESSION_FORBIDDEN —— 没有存档读任务列表无意义,写入更不可能。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;模块自身不做战斗判定,
    /// 写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>Snapshot/Restore</b>:仅序列化 <see cref="_branchSwapped"/> 一个 bool 标志。
    /// <see cref="_mainTaskIds"/> / <see cref="_sideTaskIds"/> 由 OnRegisterCore 时的 DBLoad.Task
    /// 推算得出,profile 切换时无须保存。
    /// </para>
    /// </remarks>
    public sealed class TaskModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "task";

        /// <summary>DBLoad.Task 静态表名。</summary>
        public const string TaskTableName = "DBLoad.Task";

        /// <summary>DBLoad.Dialog 静态表名,unlock-all-dialogs 用。</summary>
        public const string DialogTableName = "DBLoad.Dialog";

        /// <summary>SaveData 上"任务字典"字段名(R11.1)。key=taskId,value=TaskInfo。</summary>
        public const string TaskDicFieldName = "m_taskDic";

        /// <summary>TaskState 枚举类型名候选 —— 不同版本可能在 <c>TaskState</c> 与 <c>DBLoad.TaskState</c> 漂移。</summary>
        public static readonly string[] TaskStateTypeNameCandidates = new[]
        {
            "TaskState",
            "DBLoad.TaskState",
        };

        /// <summary>TaskInfo 上"状态"字段名候选。</summary>
        public static readonly string[] StateFieldCandidates = new[]
        {
            "m_state",
            "m_taskState",
        };

        /// <summary>TaskInfo 上"任务 id"字段名候选(供 list 输出 id 时兜底)。</summary>
        public static readonly string[] IdFieldCandidates = new[]
        {
            "m_id",
            "m_taskId",
        };

        /// <summary>TaskData(DBLoad.Task 条目)上 branch 字段名候选。</summary>
        public static readonly string[] BranchFieldCandidates = new[]
        {
            "m_branch",
        };

        /// <summary>TaskData 上 name / title / desc 字段名候选(list 用)。</summary>
        public static readonly string[] NameFieldCandidates = new[]
        {
            "m_name",
            "m_title",
        };

        /// <summary>TaskData 上 description 字段名候选。</summary>
        public static readonly string[] DescFieldCandidates = new[]
        {
            "m_desc",
            "m_description",
            "m_text",
        };

        /// <summary>SaveData 上"已解锁对话"集合字段名候选(R11.8)。</summary>
        public static readonly string[] DialogHashFieldCandidates = new[]
        {
            "m_dialogHash",
            "m_unlockedDialogs",
            "m_dialogSet",
        };

        /// <summary>SaveData 上"按 id 删除任务"方法名候选(clear-failed 优先尝试)。</summary>
        public static readonly string[] RemoveTaskMethodCandidates = new[]
        {
            "RemoveTask",
            "DeleteTask",
            "ClearTask",
        };

        /// <summary>"已失败"枚举名候选 —— 用于把 m_state 的装箱 enum 与字符串 "Failed" 对齐。</summary>
        public static readonly string[] FailedEnumNameCandidates = new[]
        {
            "Failed",
            "Fail",
            "Failure",
        };

        // ---- 私有运行时状态 -----------------------------------------------

        /// <summary>主线任务 id 集合(OnRegisterCore 推算,运行期不可变;branch 翻转时切换的是"使用方向")。</summary>
        private HashSet<int> _mainTaskIds = new HashSet<int>();

        /// <summary>支线任务 id 集合。</summary>
        private HashSet<int> _sideTaskIds = new HashSet<int>();

        /// <summary>用户在 UI 是否翻转过主线 / 支线映射方向。Snapshot/Restore 持久化这一个 bool。</summary>
        private bool _branchSwapped;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "任务";

        /// <summary>
        /// AvailableIn = Field。Boot/Menu/Combat/Minigame 不在可写集。
        /// 与 design.md §5 22-module 表 task 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_taskDic",
            "SaveData.ReceiveTask(2)",
            "SaveData.CompleteTask(2)",
            "SaveData.FailTask(2)",
            "DBLoad.Task",
        };

        // ---- 生命周期 -----------------------------------------------------

        /// <summary>
        /// 注入依赖之后扫描 <c>DBLoad.Task</c> 表,按 <c>m_branch</c> 分组并按计数排序,
        /// 取较少的一组作为"主线"候选缓存到 <see cref="_mainTaskIds"/>。
        /// 表不可用 / branch 字段缺失时静默退场:_main / _side 保持空集合,
        /// complete-main / complete-side 后续返回 0 条提交。
        /// </summary>
        protected override void OnRegisterCore()
        {
            BuildBranchIndex();
        }

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list":               return HandleList();
                case "receive":            return HandleReceive(req);
                case "complete":           return HandleComplete(req);
                case "fail":               return HandleFail(req);
                case "complete-main":      return HandleCompleteBranch(req, isMainSide: true);
                case "complete-side":      return HandleCompleteBranch(req, isMainSide: false);
                case "clear-failed":       return HandleClearFailed();
                case "unlock-all-dialogs": return HandleUnlockAllDialogs();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: list (R11.1)
        // ============================================================

        private CheatResponse HandleList()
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

            IDictionary taskDic = null;
            try { taskDic = Ctx.Bridge.ReadField<IDictionary>(sd, TaskDicFieldName); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".list read m_taskDic", ex);
            }
            if (taskDic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_taskDic 不可用");
            }

            // 物化条目列表(taskId, TaskInfo)。物化后再遍历,避免序列化期间字典被改动引发
            // InvalidOperationException。
            var entries = new List<KeyValuePair<int, object>>();
            foreach (DictionaryEntry e in taskDic)
            {
                if (e.Key is int id) entries.Add(new KeyValuePair<int, object>(id, e.Value));
            }
            entries.Sort((a, b) => a.Key.CompareTo(b.Key));

            // 同步抓一份 DBLoad.Task 用于 list 输出 name / branch / description 字段。
            var taskTable = Ctx.Catalog?.Get(TaskTableName);
            // 主线集合:按当前 swap 状态确定方向。
            var mainSet = ResolveMainSet();

            var tasks = new List<object>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                int id = entries[i].Key;
                object info = entries[i].Value;
                tasks.Add(BuildTaskDescription(id, info, taskTable, mainSet));
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count",         (long)tasks.Count },
                { "tasks",         tasks },
                { "mainCount",     (long)_mainTaskIds.Count },
                { "sideCount",     (long)_sideTaskIds.Count },
                { "branchSwapped", _branchSwapped },
            });
        }

        /// <summary>
        /// 构建单个任务的 6 字段描述。所有缺失字段以 null 回填。
        /// </summary>
        private IDictionary<string, object> BuildTaskDescription(
            int id, object info, IDictionary taskTable, HashSet<int> mainSet)
        {
            // 1) 从 TaskInfo 读 state(m_state 是 TaskState enum 的装箱值)。
            long? state = ReadEnumIntFieldNullable(info, StateFieldCandidates);

            // 2) 从 DBLoad.Task 表读 name / branch / description。
            //    info 上一般也带 m_id 字段,但 dic 的 key 已经是权威 id,这里复用 key。
            object taskData = null;
            if (taskTable != null && taskTable.Contains(id))
            {
                try { taskData = taskTable[id]; } catch { taskData = null; }
            }

            string name = taskData != null
                ? ReadStringFieldNullable(taskData, NameFieldCandidates)
                : null;
            string description = taskData != null
                ? ReadStringFieldNullable(taskData, DescFieldCandidates)
                : null;
            long? branch = taskData != null
                ? ReadInt64FieldNullable(taskData, BranchFieldCandidates)
                : null;

            bool isMain = mainSet.Contains(id);

            return new Dictionary<string, object>(6)
            {
                { "id",          (long)id },
                { "name",        name },
                { "state",       state.HasValue ? (object)state.Value : null },
                { "branch",      branch.HasValue ? (object)branch.Value : null },
                { "isMain",      isMain },
                { "description", description },
            };
        }

        // ============================================================
        // op: receive (R11.2)
        // ============================================================

        private CheatResponse HandleReceive(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("taskId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 taskId");
            }
            int taskId = req.GetInt("taskId");

            try { save.ReceiveTask(taskId); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "taskId", (long)taskId },
            });
        }

        // ============================================================
        // op: complete (R11.3) — 自动补 Receive
        // ============================================================

        private CheatResponse HandleComplete(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("taskId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 taskId");
            }
            int taskId = req.GetInt("taskId");

            // 自动补 Receive:游戏侧 ReceiveTask 是幂等的(已 receive 状态再调一次只是 no-op),
            // 这里直接两步派发,免去查 m_receiveHash 的反射开销。
            // show=false 避免连续两次飘字干扰用户视线;CompleteTask 走默认 show=true 给反馈。
            try { save.ReceiveTask(taskId, false); }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".complete pre-Receive id=" + taskId, ex); }

            try { save.CompleteTask(taskId); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "taskId", (long)taskId },
            });
        }

        // ============================================================
        // op: fail (R11.4)
        // ============================================================

        private CheatResponse HandleFail(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("taskId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 taskId");
            }
            int taskId = req.GetInt("taskId");

            try { save.FailTask(taskId); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "taskId", (long)taskId },
            });
        }

        // ============================================================
        // op: complete-main / complete-side (R11.5 / R11.6) — BatchOperation
        // ============================================================

        /// <summary>
        /// 批量完成主线 / 支线任务。<paramref name="isMainSide"/>=true 取主线集合,false 取支线。
        /// </summary>
        /// <remarks>
        /// 支持 args.branchOverride:
        /// <list type="bullet">
        /// <item><description><c>"swap"</c>:仅本次反转主 / 支线方向。</description></item>
        /// <item><description><c>"persist-swap"</c>:翻转 <see cref="_branchSwapped"/> 持久化标志。</description></item>
        /// </list>
        /// </remarks>
        private CheatResponse HandleCompleteBranch(CheatRequest req, bool isMainSide)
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

            // 处理 branchOverride。
            string overrideMode = req?.GetString("branchOverride");
            bool persistSwap = string.Equals(overrideMode, "persist-swap", StringComparison.OrdinalIgnoreCase);
            bool oneShotSwap = string.Equals(overrideMode, "swap", StringComparison.OrdinalIgnoreCase);
            if (persistSwap)
            {
                _branchSwapped = !_branchSwapped;
                Ctx?.Config?.MarkDirty();
            }

            // 决定本次实际使用的"主线集合"。
            HashSet<int> mainSet = ResolveMainSet();
            if (oneShotSwap)
            {
                // 仅本次反转:isMainSide=true 改为取 _sideTaskIds 与 _mainTaskIds 的反向。
                mainSet = ReferenceEquals(mainSet, _mainTaskIds) ? _sideTaskIds : _mainTaskIds;
            }

            HashSet<int> targetSet = isMainSide
                ? mainSet
                : (ReferenceEquals(mainSet, _mainTaskIds) ? _sideTaskIds : _mainTaskIds);

            var ids = new List<int>(targetSet);
            ids.Sort();
            if (ids.Count == 0)
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "submitted",     0L },
                    { "branchSwapped", _branchSwapped },
                });
            }

            string label = isMainSide ? "主线" : "支线";
            string batchId = "task-complete-" + (isMainSide ? "main" : "side") + "-" +
                             Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "完成全部" + label + "任务",
                steps: CompleteBranchSteps(save, ids),
                total: ids.Count);

            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// "完成全部主 / 支线任务" 批量 step 迭代器:逐条 ReceiveTask + CompleteTask。
        /// 单条失败不中止整批。
        /// </summary>
        private IEnumerator<int> CompleteBranchSteps(SaveManagerWrapper save, List<int> ids)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];
                try { save.ReceiveTask(id, false); }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".complete-branch Receive id=" + id, ex); }
                try { save.CompleteTask(id, false); }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".complete-branch Complete id=" + id, ex); }
                yield return id;
            }
        }

        // ============================================================
        // op: clear-failed (R11.7)
        // ============================================================

        /// <summary>
        /// 清除所有处于"失败"状态的任务。先尝试 SaveData 上 RemoveTask(int) 候选方法
        /// (能让游戏侧顺带清掉 m_failHash 等关联结构),否则回退到直接 m_taskDic.Remove。
        /// </summary>
        private CheatResponse HandleClearFailed()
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

            IDictionary taskDic = null;
            try { taskDic = Ctx.Bridge.ReadField<IDictionary>(sd, TaskDicFieldName); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".clear-failed read m_taskDic", ex);
            }
            if (taskDic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_taskDic 不可用");
            }

            // 1) 解析 TaskState 枚举类型与"失败"成员值,作为筛选基准。
            //    类型缺失时用"state == 3"启发式作为兜底(常见枚举顺序:None / Receive / Complete / Failed)。
            object failedBoxed = ResolveFailedEnumValue();
            long? failedAsInt = null;
            if (failedBoxed != null)
            {
                try { failedAsInt = Convert.ToInt64(failedBoxed, CultureInfo.InvariantCulture); }
                catch { failedAsInt = null; }
            }

            // 2) 物化失败任务 id 列表(物化后再删,避免迭代期改字典抛 InvalidOperationException)。
            var failedIds = new List<int>();
            foreach (DictionaryEntry e in taskDic)
            {
                if (!(e.Key is int id) || e.Value == null) continue;
                long? cur = ReadEnumIntFieldNullable(e.Value, StateFieldCandidates);
                if (!cur.HasValue) continue;
                bool match = failedAsInt.HasValue
                    ? cur.Value == failedAsInt.Value
                    : cur.Value == 3L; // 兜底启发式
                if (match) failedIds.Add(id);
            }

            if (failedIds.Count == 0)
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "removed",  0L },
                    { "strategy", "noop" },
                });
            }

            // 3) 优先调 SaveData.RemoveTask(int) 候选方法。
            string removeMethod = ResolveRemoveTaskMethod(sd);
            int removed = 0;
            if (!string.IsNullOrEmpty(removeMethod))
            {
                for (int i = 0; i < failedIds.Count; i++)
                {
                    int id = failedIds[i];
                    try
                    {
                        Ctx.Bridge.Invoke(sd, removeMethod, id);
                        removed++;
                    }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + ".clear-failed " + removeMethod + " id=" + id, ex);
                    }
                }
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "removed",  (long)removed },
                    { "strategy", "method:" + removeMethod },
                });
            }

            // 4) 回退到直接 m_taskDic.Remove(id)。
            for (int i = 0; i < failedIds.Count; i++)
            {
                int id = failedIds[i];
                try
                {
                    if (taskDic.Contains(id))
                    {
                        taskDic.Remove(id);
                        removed++;
                    }
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".clear-failed dic.Remove id=" + id, ex);
                }
            }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "removed",  (long)removed },
                { "strategy", "field:m_taskDic.Remove" },
            });
        }

        // ============================================================
        // op: unlock-all-dialogs (R11.8)
        // ============================================================

        /// <summary>
        /// 把 <c>DBLoad.Dialog</c> 表的所有 id 加入 SaveData 上对话进度集合。
        /// 字段名按 <see cref="DialogHashFieldCandidates"/> 顺序探测,集合需暴露 <c>Add(int)</c> 方法
        /// (HashSet&lt;int&gt; / List&lt;int&gt; / SortedSet&lt;int&gt; 都满足)。
        /// </summary>
        private CheatResponse HandleUnlockAllDialogs()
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

            // 1) 探测目标集合(m_dialogHash / m_unlockedDialogs 等)。
            object collection = null;
            string strategy = null;
            for (int i = 0; i < DialogHashFieldCandidates.Length; i++)
            {
                string name = DialogHashFieldCandidates[i];
                IEnumerable raw;
                try { raw = Ctx.Bridge.ReadField<IEnumerable>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".unlock-all-dialogs read " + name, ex);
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
                    "该游戏版本不支持对话解锁清单",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 " + string.Join("/", DialogHashFieldCandidates) + " 集合");
            }

            // 2) 解析 Add(int) 方法。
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
                Ctx?.Log?.Exception(ModuleId + ".unlock-all-dialogs resolve Add(int)", ex);
            }
            if (addMethod == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持对话解锁清单",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "对话集合 " + collection.GetType().FullName + " 无 Add(int) 方法");
            }

            // 3) 遍历 DBLoad.Dialog 全表 id 并 Add。HashSet 重复 Add 自然幂等。
            var dialogTable = Ctx.Catalog?.Get(DialogTableName);
            if (dialogTable == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    DialogTableName + " 表不可用");
            }

            int unlocked = 0;
            int failed = 0;
            var oneArg = new object[1];
            foreach (DictionaryEntry e in dialogTable)
            {
                if (!(e.Key is int id)) continue;
                try
                {
                    oneArg[0] = id;
                    addMethod.Invoke(collection, oneArg);
                    unlocked++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".unlock-all-dialogs id=" + id, ex);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "unlocked", (long)unlocked },
                { "failed",   (long)failed },
                { "strategy", "field:" + strategy },
            });
        }

        // ============================================================
        // Snapshot / Restore (design.md §11)
        // ============================================================

        /// <inheritdoc />
        public override string Snapshot()
        {
            return MiniJson.Serialize(new Dictionary<string, object>
            {
                { "branchSwapped", _branchSwapped },
            });
        }

        /// <inheritdoc />
        public override void Restore(string state)
        {
            if (string.IsNullOrEmpty(state)) return;
            object root;
            try { root = MiniJson.Deserialize(state); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".Restore parse", ex);
                return;
            }
            if (!(root is IDictionary<string, object> dict)) return;

            if (dict.TryGetValue("branchSwapped", out var raw) && raw is bool b)
            {
                _branchSwapped = b;
            }
        }

        // ============================================================
        // 辅助:branch 索引构建
        // ============================================================

        /// <summary>
        /// 扫描 <c>DBLoad.Task</c> 表,按 <c>m_branch</c> 分组,计数较少的一组写入
        /// <see cref="_mainTaskIds"/>。表 / 字段缺失时静默退场(集合保持空)。
        /// </summary>
        private void BuildBranchIndex()
        {
            _mainTaskIds = new HashSet<int>();
            _sideTaskIds = new HashSet<int>();

            var taskTable = Ctx?.Catalog?.Get(TaskTableName);
            if (taskTable == null) return;

            // 物化 (id, branch) 对,branch 缺失的条目跳过。
            var byBranch = new Dictionary<long, List<int>>();
            foreach (DictionaryEntry e in taskTable)
            {
                if (!(e.Key is int id) || e.Value == null) continue;
                long? br = ReadInt64FieldNullable(e.Value, BranchFieldCandidates);
                if (!br.HasValue) continue;
                if (!byBranch.TryGetValue(br.Value, out var list))
                {
                    list = new List<int>();
                    byBranch[br.Value] = list;
                }
                list.Add(id);
            }

            if (byBranch.Count == 0) return;

            // 单一 branch 时全部纳入支线(主线集合留空,UI 侧通过 swap 让它们去主线)。
            if (byBranch.Count == 1)
            {
                foreach (var kv in byBranch)
                {
                    foreach (var id in kv.Value) _sideTaskIds.Add(id);
                }
                Ctx?.Log?.Info(ModuleId + ".BuildBranchIndex: 单一 branch,全部任务归入支线;count=" +
                               _sideTaskIds.Count);
                return;
            }

            // 取计数最小的 branch 作为主线候选;其余归支线。
            long mainBranch = 0;
            int mainCount = int.MaxValue;
            foreach (var kv in byBranch)
            {
                if (kv.Value.Count < mainCount)
                {
                    mainCount = kv.Value.Count;
                    mainBranch = kv.Key;
                }
            }
            foreach (var kv in byBranch)
            {
                bool toMain = kv.Key == mainBranch;
                foreach (var id in kv.Value)
                {
                    if (toMain) _mainTaskIds.Add(id);
                    else _sideTaskIds.Add(id);
                }
            }
            Ctx?.Log?.Info(ModuleId + ".BuildBranchIndex: branch=" + mainBranch +
                           " 视为主线;主线 " + _mainTaskIds.Count +
                           " / 支线 " + _sideTaskIds.Count);
        }

        /// <summary>按 <see cref="_branchSwapped"/> 返回当前生效的"主线 id 集合"引用。</summary>
        private HashSet<int> ResolveMainSet()
        {
            return _branchSwapped ? _sideTaskIds : _mainTaskIds;
        }

        // ============================================================
        // 辅助:TaskState 枚举值解析
        // ============================================================

        /// <summary>
        /// 在 TaskState 枚举上解析"失败"成员值。类型 / 成员名缺失时返回 null,
        /// 调用方启发式回退到 state==3。
        /// </summary>
        private object ResolveFailedEnumValue()
        {
            var bridge = Ctx?.Bridge;
            if (bridge == null) return null;
            for (int i = 0; i < TaskStateTypeNameCandidates.Length; i++)
            {
                string typeName = TaskStateTypeNameCandidates[i];
                for (int j = 0; j < FailedEnumNameCandidates.Length; j++)
                {
                    string memberName = FailedEnumNameCandidates[j];
                    object v;
                    try { v = bridge.EnumValue(typeName, memberName); }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + ".ResolveFailedEnumValue " + typeName + "." + memberName, ex);
                        continue;
                    }
                    if (v != null) return v;
                }
            }
            return null;
        }

        /// <summary>探测 SaveData 上的 RemoveTask(int) 候选方法,返回首个签名匹配的方法名。</summary>
        private string ResolveRemoveTaskMethod(object saveData)
        {
            if (saveData == null) return null;
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var t = saveData.GetType();
            for (int i = 0; i < RemoveTaskMethodCandidates.Length; i++)
            {
                string name = RemoveTaskMethodCandidates[i];
                MethodInfo mi;
                try
                {
                    mi = t.GetMethod(name, flags, null, new[] { typeof(int) }, null);
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResolveRemoveTaskMethod " + name, ex);
                    continue;
                }
                if (mi != null) return name;
            }
            return null;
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

        private static long? ReadInt64FieldNullable(object instance, string[] candidates)
        {
            object raw = ReadFirstFieldRaw(instance, candidates);
            if (raw == null) return null;
            try { return Convert.ToInt64(raw, CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        /// <summary>读取候选字段的 enum 值,以底层 int 形式回填。失败返回 null。</summary>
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
                    /* 继续候选 */
                }
            }
            return null;
        }
    }
}
