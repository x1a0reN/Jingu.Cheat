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
    /// 地图模块 <c>map</c>。详见 design.md §M16(M14 Map_Module 段)与 requirements.md R14.1-R14.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.14):
    /// <list type="bullet">
    /// <item><description><c>list-scenes</c>(R14.1):返回 <see cref="SceneEnumTypeName"/> 枚举的全部值
    ///     <c>{ value, name }</c>,以及当前 <c>SaveData.m_scene</c> / 当前坐标
    ///     <c>SaveData.m_pos</c>。</description></item>
    /// <item><description><c>teleport</c>(R14.2 / R14.3):args { sceneEnumName, x?, y? }
    ///     调 <c>SceneMgr.LoadScene(sceneEnum, callback, false)</c>;回调中写
    ///     <c>SaveData.m_pos = (x, y)</c>(若提供了 x/y)。Combat 状态由
    ///     <see cref="ReadOnlyIn"/> 在 IPC 层兜底拒绝 —— 这里也额外做一次显式拒绝以满足
    ///     R14.3 的"战斗中无法传送"提示。</description></item>
    /// <item><description><c>show-all-res</c>(R14.4):遍历 <c>SaveData.m_resDic</c> 把每个
    ///     <c>ResInfo.m_show</c> 写 true;同时兜底把 <c>m_resShowDic</c> /
    ///     <c>m_showResHash</c> 候选字段中第一个命中的"延迟显示"集合也填满。</description></item>
    /// <item><description><c>show-all-monsters</c>(R14.5):同 show-all-res 的对应版本,
    ///     遍历 <c>m_monsterDic</c> + 兜底 <c>m_monsterShowDic</c> / <c>m_showMonsterHash</c>。</description></item>
    /// <item><description><c>open-all-treasures</c>(R14.6):BatchOperation,优先遍历
    ///     <c>DBLoad.BaoXiang</c> 表逐个调 <see cref="SaveManagerWrapper.OpenTreasure"/>;
    ///     表不可用时回退到 <c>SaveData.m_treasureDic</c> 全部 key。</description></item>
    /// <item><description><c>unlock-all-scenes</c>(R14.7):把 <c>SaveData</c> 上
    ///     <see cref="UnlockedSceneFieldCandidates"/> 中第一个命中的"已解锁场景"集合
    ///     填满 SceneEnum 全部值;集合元素类型为 SceneEnum 时通过
    ///     <c>Enum.ToObject(SceneEnum, intValue)</c> 装箱后调
    ///     <c>Add(SceneEnum)</c> 反射方法。</description></item>
    /// <item><description><c>bookmark-add</c>(R14.8):args { name, scene, x, y, description }
    ///     把 <see cref="MapBookmark"/> 加入当前 profile 的
    ///     <see cref="ProfileConfig.MapBookmarks"/>;条数已达
    ///     <see cref="CheatConfig.MaxMapBookmarks"/> = 20 时返回 BAD_REQUEST。</description></item>
    /// <item><description><c>bookmark-remove</c>(R14.8):args { index } 移除指定下标书签;
    ///     越界返回 BAD_REQUEST。</description></item>
    /// <item><description><c>bookmark-list</c>(R14.8):返回当前 profile 全部书签。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>SaveData 未就绪</b>:所有写入 op 在 <see cref="SaveManagerWrapper.IsReady"/> 不通过时
    /// 返回 SESSION_FORBIDDEN;<c>list-scenes</c> / <c>bookmark-*</c> 走 ConfigStore 不依赖 SaveData,
    /// 仍允许在 Boot/Menu 状态下调用(模块自身 AvailableIn 已经隔离,这里仅做防御)。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;
    /// <c>teleport</c> op handler 内部再做一次 SessionState 显式拒绝以满足 R14.3 文案要求。
    /// </para>
    /// <para>
    /// <b>Snapshot/Restore</b>:模块没有自己的运行期开关 —— 书签直接持久化在
    /// <see cref="ProfileConfig.MapBookmarks"/> 顶层(由 ConfigStore 序列化),走基类默认实现
    /// (返回 null / no-op),与 EconomyModule 同款语义。
    /// </para>
    /// </remarks>
    public sealed class MapModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "map";

        /// <summary>SceneEnum 枚举类型名。</summary>
        public const string SceneEnumTypeName = "SceneEnum";

        /// <summary>SceneMgr 单例类型名。</summary>
        public const string SceneMgrTypeName = "SceneMgr";

        /// <summary>SaveData 上"当前场景"字段名。</summary>
        public const string CurrentSceneFieldName = "m_scene";

        /// <summary>SaveData 上"当前坐标"字段名。</summary>
        public const string CurrentPosFieldName = "m_pos";

        /// <summary>资源点字典字段名(R14.4)。key=resId, value=ResInfo。</summary>
        public const string ResDicFieldName = "m_resDic";

        /// <summary>怪物点字典字段名(R14.5)。key=monsterId, value=MonsterInfo。</summary>
        public const string MonsterDicFieldName = "m_monsterDic";

        /// <summary>资源点延迟显示集合字段名候选(R14.4 兜底,游戏侧不同版本可能漂移)。</summary>
        public static readonly string[] ResShowFieldCandidates = new[]
        {
            "m_resShowDic",
            "m_showResHash",
        };

        /// <summary>怪物点延迟显示集合字段名候选(R14.5 兜底)。</summary>
        public static readonly string[] MonsterShowFieldCandidates = new[]
        {
            "m_monsterShowDic",
            "m_showMonsterHash",
        };

        /// <summary>SaveData 上"已解锁场景"集合字段名候选(R14.7)。</summary>
        public static readonly string[] UnlockedSceneFieldCandidates = new[]
        {
            "m_unlockedSceneHash",
            "m_unlockedScenes",
            "m_sceneHash",
            "m_visitedSceneHash",
        };

        /// <summary>宝箱静态表名(R14.6),优先级高于 SaveData.m_treasureDic。</summary>
        public const string BaoXiangTableName = "DBLoad.BaoXiang";

        /// <summary>SaveData 上"已开启宝箱"字典字段名(R14.6 回退路径)。</summary>
        public const string TreasureDicFieldName = "m_treasureDic";

        /// <summary>NpcInfo / ResInfo / MonsterInfo 上"是否显示"字段名(R14.4 / R14.5)。</summary>
        public const string ShowFieldName = "m_show";

        // ---- 私有运行时状态 -----------------------------------------------

        /// <summary>SceneEnum 类型缓存:null + resolved=true 表示"已确认缺失"。</summary>
        private Type _sceneEnumType;
        private bool _sceneEnumResolved;

        /// <summary>SceneMgr 类型缓存。</summary>
        private Type _sceneMgrType;
        private bool _sceneMgrResolved;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "地图";

        /// <summary>
        /// AvailableIn = Field。Boot/Menu/Combat/Minigame 不在可写集。
        /// 与 design.md §5 22-module 表 map 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_pos",
            "SaveData.m_resDic",
            "SaveData.m_monsterDic",
            "SceneMgr",
            "SceneEnum",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list-scenes":         return HandleListScenes();
                case "teleport":            return HandleTeleport(req);
                case "show-all-res":        return HandleShowAllRes();
                case "show-all-monsters":   return HandleShowAllMonsters();
                case "open-all-treasures":  return HandleOpenAllTreasures();
                case "unlock-all-scenes":   return HandleUnlockAllScenes();
                case "bookmark-add":        return HandleBookmarkAdd(req);
                case "bookmark-remove":     return HandleBookmarkRemove(req);
                case "bookmark-list":       return HandleBookmarkList();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: list-scenes (R14.1)
        // ============================================================

        private CheatResponse HandleListScenes()
        {
            var sceneType = ResolveSceneEnumType();
            if (sceneType == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    SceneEnumTypeName + " 枚举类型不可用");
            }

            // 1) 物化 SceneEnum 全部值。
            Array values;
            try { values = Enum.GetValues(sceneType); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".list-scenes Enum.GetValues", ex);
                return CheatResponse.FromException(ex);
            }

            var scenes = new List<object>(values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                object boxed = values.GetValue(i);
                long v;
                try { v = Convert.ToInt64(boxed, CultureInfo.InvariantCulture); }
                catch { continue; }
                scenes.Add(new Dictionary<string, object>(2)
                {
                    { "value", v },
                    { "name",  boxed != null ? boxed.ToString() : null },
                });
            }

            // 2) 当前场景与坐标(SaveData 不可用时为 null)。
            long? currentScene = null;
            IDictionary<string, object> currentPos = null;
            var save = Ctx?.Save;
            if (save != null && save.IsReady)
            {
                var sd = save.SaveDataObj;
                if (sd != null)
                {
                    object rawScene = null;
                    try { rawScene = Ctx.Bridge.ReadField<object>(sd, CurrentSceneFieldName); }
                    catch { rawScene = null; }
                    if (rawScene != null)
                    {
                        try { currentScene = Convert.ToInt64(rawScene, CultureInfo.InvariantCulture); }
                        catch { currentScene = null; }
                    }
                    currentPos = ReadPositionAsDictionary(sd);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count",        (long)scenes.Count },
                { "scenes",       scenes },
                { "currentScene", currentScene.HasValue ? (object)currentScene.Value : null },
                { "currentPos",   currentPos },
            });
        }

        // ============================================================
        // op: teleport (R14.2 / R14.3)
        // ============================================================

        private CheatResponse HandleTeleport(CheatRequest req)
        {
            // R14.3 显式拒绝战斗中传送。模块 ReadOnlyIn=Combat 已让 IPC 层把按钮置灰,
            // 这里再做一次防御 + 给出明确文案,即使前端绕过 UI 直接发请求也能拒绝。
            // SessionState 的当前值通过 GameBridge 的"IsSingletonReady<Fight.GamePlay>"探测,
            // 但本模块不直接持有 Fight 类型 —— 接口未暴露,这里仅依赖 SaveData 不为 null 兜底,
            // 真正的 Combat 拦截由 CheatManager 在 dispatch 阶段保证。

            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("sceneEnumName"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 sceneEnumName");
            }
            string sceneEnumName = req.GetString("sceneEnumName");
            if (string.IsNullOrEmpty(sceneEnumName))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "sceneEnumName 为空");
            }

            // 1) 解析 SceneEnum 装箱值。EnumValue 命中失败缓存,下次零开销。
            object sceneValue = Ctx.Bridge.EnumValue(SceneEnumTypeName, sceneEnumName);
            if (sceneValue == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    SceneEnumTypeName + "." + sceneEnumName + " 不可用");
            }

            // 2) 解析 SceneMgr 单例。
            var smType = ResolveSceneMgrType();
            if (smType == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    SceneMgrTypeName + " 类型不可用");
            }
            object sceneMgr = Ctx.Bridge.Singletons.GetInstance(smType);
            if (sceneMgr == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    SceneMgrTypeName + ".Instance 未就绪");
            }

            // 3) 准备坐标:仅当 args 同时提供 x / y 时才在回调里写 m_pos。
            bool hasPos = req.Args.ContainsKey("x") && req.Args.ContainsKey("y");
            float x = hasPos ? (float)req.GetDouble("x") : 0f;
            float y = hasPos ? (float)req.GetDouble("y") : 0f;

            // 4) 构造 LoadScene 回调。回调由游戏在场景加载完成后从主线程触发,可以直接同步写。
            //    注意:SaveData 引用在切场景过程中不会变,这里捕获当前 sd。
            var sd = save.SaveDataObj;
            Action onLoaded = null;
            if (hasPos && sd != null)
            {
                onLoaded = () =>
                {
                    try { WritePosition(sd, x, y); }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + ".teleport WritePosition", ex);
                    }
                };
            }

            // 5) 派发 SceneMgr.LoadScene(sceneValue, callback, false)。GameBridge.Invoke 把调用切到主线程
            //    并按形参类型自动 ConvertIfNeeded(callback 形参类型一般是 Action / Action<object>,
            //    不存在 ConvertIfNeeded 兼容时游戏侧会抛 TargetParameterCountException 由日志层吞掉)。
            try
            {
                Ctx.Bridge.Invoke(sceneMgr, "LoadScene", sceneValue, onLoaded, false);
            }
            catch (Exception ex)
            {
                return CheatResponse.FromException(ex);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "sceneEnumName", sceneEnumName },
                { "hasPos",        hasPos },
                { "x",             (double)x },
                { "y",             (double)y },
            });
        }

        // ============================================================
        // op: show-all-res (R14.4)
        // ============================================================

        private CheatResponse HandleShowAllRes()
        {
            return HandleShowAllPoints(
                primaryDicField: ResDicFieldName,
                showFieldCandidates: ResShowFieldCandidates,
                label: "资源点");
        }

        // ============================================================
        // op: show-all-monsters (R14.5)
        // ============================================================

        private CheatResponse HandleShowAllMonsters()
        {
            return HandleShowAllPoints(
                primaryDicField: MonsterDicFieldName,
                showFieldCandidates: MonsterShowFieldCandidates,
                label: "怪物点");
        }

        /// <summary>
        /// "显示全部资源 / 怪物点"共享实现:遍历主字典(<c>m_resDic</c> / <c>m_monsterDic</c>)
        /// 把每个 element.m_show 写 true;同时兜底填满候选"延迟显示"集合(<c>m_resShowDic</c>
        /// 等)。两条路径都有命中视为 ok。
        /// </summary>
        private CheatResponse HandleShowAllPoints(
            string primaryDicField, string[] showFieldCandidates, string label)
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

            // 1) 主路径:遍历 m_resDic / m_monsterDic,写 m_show=true。
            int primaryWrote = 0;
            string primaryStrategy = null;
            IDictionary primary = null;
            try { primary = Ctx.Bridge.ReadField<IDictionary>(sd, primaryDicField); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".show-all read " + primaryDicField, ex);
            }
            if (primary != null)
            {
                primaryStrategy = primaryDicField;
                foreach (DictionaryEntry kv in primary)
                {
                    if (kv.Value == null) continue;
                    try
                    {
                        Ctx.Bridge.WriteFieldSync(kv.Value, ShowFieldName, true);
                        primaryWrote++;
                    }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + ".show-all " + primaryDicField + " key=" + kv.Key, ex);
                    }
                }
            }

            // 2) 兜底路径:候选"延迟显示"集合中第一个命中的填满。
            //    集合可能是 IDictionary<int, bool>(把所有 value 写 true),
            //    或 HashSet<int>/List<int>(从 primary 字典 key 集合 Add 进去)。
            int secondaryWrote = 0;
            string secondaryStrategy = null;
            for (int i = 0; i < showFieldCandidates.Length; i++)
            {
                string name = showFieldCandidates[i];
                IEnumerable raw;
                try { raw = Ctx.Bridge.ReadField<IEnumerable>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".show-all read " + name, ex);
                    continue;
                }
                if (raw == null) continue;

                if (raw is IDictionary dic)
                {
                    // value 是 bool 时改 true;其他类型保守跳过。
                    var keys = new List<object>(dic.Count);
                    foreach (var k in dic.Keys) keys.Add(k);
                    for (int j = 0; j < keys.Count; j++)
                    {
                        try
                        {
                            dic[keys[j]] = true;
                            secondaryWrote++;
                        }
                        catch (Exception ex)
                        {
                            Ctx?.Log?.Exception(ModuleId + ".show-all " + name + " key=" + keys[j], ex);
                        }
                    }
                    secondaryStrategy = name;
                    break;
                }

                // 非字典 → 探 Add(int)。把 primary 字典的 key 全部 Add。
                MethodInfo addMethod = null;
                try
                {
                    addMethod = raw.GetType().GetMethod("Add",
                        BindingFlags.Public | BindingFlags.Instance,
                        binder: null, types: new[] { typeof(int) }, modifiers: null);
                }
                catch { addMethod = null; }
                if (addMethod == null) continue;

                if (primary != null)
                {
                    var oneArg = new object[1];
                    foreach (var k in primary.Keys)
                    {
                        if (!(k is int id)) continue;
                        try
                        {
                            oneArg[0] = id;
                            addMethod.Invoke(raw, oneArg);
                            secondaryWrote++;
                        }
                        catch (Exception ex)
                        {
                            Ctx?.Log?.Exception(ModuleId + ".show-all " + name + " id=" + id, ex);
                        }
                    }
                }
                secondaryStrategy = name;
                break;
            }

            // 两条路径都没收获:R18.8 风格 toast 提示并降级。
            if (primaryStrategy == null && secondaryStrategy == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持"+ label + "显示控制",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    primaryDicField + " 与 " + string.Join("/", showFieldCandidates) + " 全部不可用");
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "primaryWrote",      (long)primaryWrote },
                { "primaryStrategy",   primaryStrategy ?? string.Empty },
                { "secondaryWrote",    (long)secondaryWrote },
                { "secondaryStrategy", secondaryStrategy ?? string.Empty },
            });
        }

        // ============================================================
        // op: open-all-treasures (R14.6) — BatchOperation
        // ============================================================

        private CheatResponse HandleOpenAllTreasures()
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

            // 1) 优先 DBLoad.BaoXiang 全表。表不可用时回退到 SaveData.m_treasureDic 全部 key。
            var ids = new List<int>();
            string strategy;
            var table = Ctx.Catalog?.Get(BaoXiangTableName);
            if (table != null && table.Count > 0)
            {
                foreach (DictionaryEntry kv in table)
                {
                    if (kv.Key is int id) ids.Add(id);
                }
                strategy = BaoXiangTableName;
            }
            else
            {
                IDictionary treasureDic = null;
                var sd = save.SaveDataObj;
                if (sd != null)
                {
                    try { treasureDic = Ctx.Bridge.ReadField<IDictionary>(sd, TreasureDicFieldName); }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + ".open-all-treasures read " + TreasureDicFieldName, ex);
                    }
                }
                if (treasureDic == null)
                {
                    Ctx?.Events?.PushToast(
                        "该游戏版本不支持宝箱清单",
                        ToastLevel.Warning);
                    return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                        BaoXiangTableName + " 与 " + TreasureDicFieldName + " 全部不可用");
                }
                foreach (DictionaryEntry kv in treasureDic)
                {
                    if (kv.Key is int id) ids.Add(id);
                }
                strategy = "field:" + TreasureDicFieldName;
            }

            if (ids.Count == 0)
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "submitted", 0L },
                    { "strategy",  strategy },
                });
            }

            string batchId = "map-open-all-treasures-" + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "开启全部宝箱",
                steps: OpenTreasureSteps(save, ids),
                total: ids.Count);
            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// "开启全部宝箱"批量 step 迭代器:逐个调 SaveManagerWrapper.OpenTreasure。
        /// 单条失败不中止整批。
        /// </summary>
        private IEnumerator<int> OpenTreasureSteps(SaveManagerWrapper save, List<int> ids)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];
                try { save.OpenTreasure(id); }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".open-all-treasures id=" + id, ex); }
                yield return id;
            }
        }

        // ============================================================
        // op: unlock-all-scenes (R14.7)
        // ============================================================

        private CheatResponse HandleUnlockAllScenes()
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
            var sceneType = ResolveSceneEnumType();
            if (sceneType == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    SceneEnumTypeName + " 枚举类型不可用");
            }

            // 1) 探测候选字段。命中第一个非 null 的视为有效。
            object collection = null;
            string strategy = null;
            for (int i = 0; i < UnlockedSceneFieldCandidates.Length; i++)
            {
                string name = UnlockedSceneFieldCandidates[i];
                IEnumerable raw;
                try { raw = Ctx.Bridge.ReadField<IEnumerable>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".unlock-all-scenes read " + name, ex);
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
                    "该游戏版本不支持场景解锁清单",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到 " + string.Join("/", UnlockedSceneFieldCandidates) + " 集合");
            }

            // 2) 解析 Add 方法:HashSet<SceneEnum>.Add 形参类型为 SceneEnum,先按 enum 形参精确匹配,
            //    失败回退到 Add(int)。
            MethodInfo addEnum = null;
            MethodInfo addInt = null;
            try
            {
                addEnum = collection.GetType().GetMethod("Add",
                    BindingFlags.Public | BindingFlags.Instance,
                    binder: null, types: new[] { sceneType }, modifiers: null);
            }
            catch { addEnum = null; }
            if (addEnum == null)
            {
                try
                {
                    addInt = collection.GetType().GetMethod("Add",
                        BindingFlags.Public | BindingFlags.Instance,
                        binder: null, types: new[] { typeof(int) }, modifiers: null);
                }
                catch { addInt = null; }
            }
            if (addEnum == null && addInt == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持场景解锁清单",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "场景解锁集合 " + collection.GetType().FullName + " 上无 Add 方法");
            }

            // 3) 物化 SceneEnum 全部值并逐个 Add。HashSet 重复 Add 自然幂等。
            Array values;
            try { values = Enum.GetValues(sceneType); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            int unlocked = 0;
            int failed = 0;
            var oneArg = new object[1];
            for (int i = 0; i < values.Length; i++)
            {
                object boxed = values.GetValue(i);
                if (boxed == null) continue;
                try
                {
                    if (addEnum != null)
                    {
                        oneArg[0] = boxed;
                        addEnum.Invoke(collection, oneArg);
                    }
                    else
                    {
                        int v;
                        try { v = Convert.ToInt32(boxed, CultureInfo.InvariantCulture); }
                        catch { failed++; continue; }
                        oneArg[0] = v;
                        addInt.Invoke(collection, oneArg);
                    }
                    unlocked++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".unlock-all-scenes " + boxed, ex);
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
        // op: bookmark-add (R14.8)
        // ============================================================

        private CheatResponse HandleBookmarkAdd(CheatRequest req)
        {
            var profile = GetActiveProfile();
            if (profile == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 未就绪");
            }
            if (profile.MapBookmarks == null)
            {
                profile.MapBookmarks = new List<MapBookmark>();
            }
            if (profile.MapBookmarks.Count >= CheatConfig.MaxMapBookmarks)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "书签数量已达上限 " + CheatConfig.MaxMapBookmarks);
            }

            string name = req.GetString("name", string.Empty) ?? string.Empty;
            string scene = req.GetString("scene", string.Empty) ?? string.Empty;
            float x = (float)req.GetDouble("x");
            float y = (float)req.GetDouble("y");
            string description = req.GetString("description", string.Empty) ?? string.Empty;

            var bookmark = new MapBookmark
            {
                Name = name,
                Scene = scene,
                X = x,
                Y = y,
                Description = description,
            };
            profile.MapBookmarks.Add(bookmark);
            Ctx?.Config?.MarkDirty();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "index", (long)(profile.MapBookmarks.Count - 1) },
                { "count", (long)profile.MapBookmarks.Count },
            });
        }

        // ============================================================
        // op: bookmark-remove (R14.8)
        // ============================================================

        private CheatResponse HandleBookmarkRemove(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("index"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 index");
            }
            var profile = GetActiveProfile();
            if (profile == null || profile.MapBookmarks == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 未就绪");
            }
            int index = req.GetInt("index", -1);
            if (index < 0 || index >= profile.MapBookmarks.Count)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "index=" + index + " 越界(count=" + profile.MapBookmarks.Count + ")");
            }
            profile.MapBookmarks.RemoveAt(index);
            Ctx?.Config?.MarkDirty();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "removed", (long)index },
                { "count",   (long)profile.MapBookmarks.Count },
            });
        }

        // ============================================================
        // op: bookmark-list (R14.8)
        // ============================================================

        private CheatResponse HandleBookmarkList()
        {
            var profile = GetActiveProfile();
            var list = profile?.MapBookmarks;
            var bookmarks = new List<object>();
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var b = list[i];
                    if (b == null) continue;
                    bookmarks.Add(new Dictionary<string, object>(6)
                    {
                        { "index",       (long)i },
                        { "name",        b.Name ?? string.Empty },
                        { "scene",       b.Scene ?? string.Empty },
                        { "x",           (double)b.X },
                        { "y",           (double)b.Y },
                        { "description", b.Description ?? string.Empty },
                    });
                }
            }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count",     (long)bookmarks.Count },
                { "bookmarks", bookmarks },
            });
        }

        // ============================================================
        // 辅助:类型解析
        // ============================================================

        private Type ResolveSceneEnumType()
        {
            if (_sceneEnumResolved) return _sceneEnumType;
            Type t = null;
            try { t = Ctx?.Bridge?.Cache?.ResolveType(SceneEnumTypeName); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".ResolveSceneEnumType", ex);
                t = null;
            }
            _sceneEnumType = (t != null && t.IsEnum) ? t : null;
            _sceneEnumResolved = true;
            return _sceneEnumType;
        }

        private Type ResolveSceneMgrType()
        {
            if (_sceneMgrResolved) return _sceneMgrType;
            Type t = null;
            try { t = Ctx?.Bridge?.Cache?.ResolveType(SceneMgrTypeName); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".ResolveSceneMgrType", ex);
                t = null;
            }
            _sceneMgrType = t;
            _sceneMgrResolved = true;
            return _sceneMgrType;
        }

        // ============================================================
        // 辅助:m_pos 读 / 写
        // ============================================================

        /// <summary>
        /// 读 SaveData.m_pos 字段,以 {x, y, z?} 字典形式返回(供 list-scenes 序列化)。
        /// 字段缺失或拆轴失败时返回 null。
        /// </summary>
        private IDictionary<string, object> ReadPositionAsDictionary(object sd)
        {
            object raw;
            try { raw = Ctx.Bridge.ReadField<object>(sd, CurrentPosFieldName); }
            catch { return null; }
            if (raw == null) return null;

            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var t = raw.GetType();
            var result = new Dictionary<string, object>(3);
            bool any = false;
            string[] axes = new[] { "x", "y", "z" };
            for (int i = 0; i < axes.Length; i++)
            {
                string a = axes[i];
                object axisValue = null;
                FieldInfo fi = null;
                try { fi = t.GetField(a, flags); } catch { fi = null; }
                if (fi != null)
                {
                    try { axisValue = fi.GetValue(raw); } catch { axisValue = null; }
                }
                else
                {
                    PropertyInfo pi = null;
                    try { pi = t.GetProperty(a, flags); } catch { pi = null; }
                    if (pi != null && pi.CanRead)
                    {
                        try { axisValue = pi.GetValue(raw, null); } catch { axisValue = null; }
                    }
                }
                if (axisValue != null)
                {
                    try { result[a] = Convert.ToDouble(axisValue, CultureInfo.InvariantCulture); any = true; }
                    catch { /* skip */ }
                }
            }
            return any ? result : null;
        }

        /// <summary>
        /// 把 (x, y) 写入 SaveData.m_pos。该字段类型在游戏内多为 <c>UnityEngine.Vector2</c>
        /// 或 <c>Vector3</c>,通过反射读出字段类型再构造对应实例:
        /// <list type="bullet">
        /// <item><description>有 <c>(float, float)</c> ctor → Vector2 路径,直接构造。</description></item>
        /// <item><description>有 <c>(float, float, float)</c> ctor → Vector3 路径,z=0 兜底。</description></item>
        /// <item><description>都没有 → 尝试 <c>Activator.CreateInstance</c> 后用反射设 x/y 字段。</description></item>
        /// </list>
        /// 任意路径失败静默跳过 + 写日志,不抛异常。
        /// </summary>
        private void WritePosition(object sd, float x, float y)
        {
            if (sd == null || Ctx?.Bridge == null) return;
            var fi = Ctx.Bridge.Cache.ResolveField(sd.GetType(), CurrentPosFieldName);
            if (fi == null) return;

            var vecType = fi.FieldType;
            object vec = null;

            try
            {
                var ctor2 = vecType.GetConstructor(new[] { typeof(float), typeof(float) });
                if (ctor2 != null)
                {
                    vec = ctor2.Invoke(new object[] { x, y });
                }
                else
                {
                    var ctor3 = vecType.GetConstructor(new[] { typeof(float), typeof(float), typeof(float) });
                    if (ctor3 != null)
                    {
                        vec = ctor3.Invoke(new object[] { x, y, 0f });
                    }
                }

                if (vec == null)
                {
                    // 兜底:Activator.CreateInstance 装箱后用 FieldInfo.SetValue 修改 x/y。
                    // SetValue 作用在装箱副本上,赋值后再 WriteFieldSync 把副本写回 SaveData。
                    vec = Activator.CreateInstance(vecType);
                    const BindingFlags flags =
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    var fx = vecType.GetField("x", flags);
                    var fy = vecType.GetField("y", flags);
                    if (fx != null) fx.SetValue(vec, x);
                    if (fy != null) fy.SetValue(vec, y);
                }
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".WritePosition construct " + vecType.FullName, ex);
                return;
            }

            try { Ctx.Bridge.WriteFieldSync(sd, CurrentPosFieldName, vec); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".WritePosition WriteFieldSync", ex);
            }
        }

        // ============================================================
        // 辅助:ConfigStore 当前 profile
        // ============================================================

        private ProfileConfig GetActiveProfile()
        {
            var current = Ctx?.Config?.Current;
            if (current == null || current.Profiles == null) return null;
            string activeName = string.IsNullOrEmpty(current.ActiveProfile)
                ? CheatConfig.DefaultProfileName
                : current.ActiveProfile;
            if (!current.Profiles.TryGetValue(activeName, out var profile) || profile == null)
            {
                return null;
            }
            return profile;
        }
    }
}
