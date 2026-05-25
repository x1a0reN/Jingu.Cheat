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
    /// 装备模块 <c>equipment</c>。详见 design.md §M6 与 requirements.md R6.1 / R6.4 / R6.6 /
    /// R6.2 / R6.3 / R6.7。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>本模块(task 10.4)实现的 op 范围</b>:
    /// <list type="bullet">
    /// <item><description><c>list</c>(R6.1):遍历 <see cref="DBLoadCatalog.ItemEntries"/> 按
    ///     <see cref="EquipmentConfig.EquipItemTypes"/> 白名单筛选装备类物品,合并 owned
    ///     (<c>SaveData.m_itemDic</c>) + isEquipped(由 <c>SaveData.m_equipDic</c> 判定),
    ///     另外返回当前已穿戴列表 <c>equipped: [{ slot, equipId }]</c>。</description></item>
    /// <item><description><c>equip</c>(R6.4):args.equipId → <see cref="SaveManagerWrapper.Equip"/>。</description></item>
    /// <item><description><c>unload</c>(R6.4):args.equipType → <see cref="SaveManagerWrapper.Unload"/>。</description></item>
    /// <item><description><c>refresh-effect</c>(R6.6):
    ///     <see cref="EventManagerProxy.TrySend"/>(<c>"EquipChange"</c>) 强制游戏重算属性。</description></item>
    /// <item><description><c>wear-best</c>(R6.3):按 <c>m_type2</c>(EquipType) 分桶,每桶按 m_quality
    ///     降序取首个,逐件 <see cref="SaveManagerWrapper.Equip"/>;完成后 TrySend("EquipChange") 刷新。</description></item>
    /// <item><description><c>unlock-all</c>(R6.2):反射读 <c>SaveData.m_unlockedEquipBlueprints</c>
    ///     (含若干历史名候选),把 catalog 内所有装备 id 追加进集合,字段缺失或方法不可用
    ///     返回 REFLECTION_MISSING + toast 提示。</description></item>
    /// <item><description><c>give-all-equips</c>(R6.7):构造 <see cref="BatchOperation"/> 逐件
    ///     <c>ChangeItem(id, countPerItem, false)</c>,通过 <c>Ctx.Batch.Submit</c> 提交。</description></item>
    /// <item><description><c>set-effect-mul</c>(R6.5):按 effectId 设置目标倍率。
    ///     实现采用"目标值 = base * multiplier"近似:维护
    ///     <see cref="_appliedDeltas"/> 记录每个 effectId 当前已应用的 Δ;切换倍率时先反向
    ///     <c>AddEffectValue(effectId, -appliedDelta, true)</c> 撤销旧 Δ,再用
    ///     <c>multiplier - 1.0</c> 作为新基础 Δ 调
    ///     <c>AddEffectValue(effectId, multiplier - 1.0, true)</c>。
    ///     这是 best-effort 实现,符合"用户在 UI 拖滑条 → 装备效果按比例增减"的直觉。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>装备类型判定</b>:游戏内 <c>ItemData.m_type</c> 是 <c>ItemType</c> 枚举的底层 int,
    /// 不同版本的"装备"主类型编号会漂移,本模块通过 <see cref="EquipmentConfig.EquipItemTypes"/>
    /// (默认 <c>[3]</c>)把白名单交给用户配置 —— 命中白名单的物品视为装备,被纳入 <c>list</c> 返回。
    /// 单条物品的"装备子类型(EquipType)"由 <c>m_type2</c> 字段表征,直接透传给 UI 不做枚举映射。
    /// </para>
    /// <para>
    /// <b>SaveData == null 静默</b>:所有写入 op 在 <c>Ctx.Save.IsReady</c> 检查未通过时返回
    /// SESSION_FORBIDDEN;<c>list</c> 路径则降级为 owned/equipped 全 0,仍允许 UI 渲染面板列表。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;
    /// 模块自身不做战斗判定,写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>Snapshot/Restore</b>:序列化 <see cref="EquipmentConfig.EquipItemTypes"/> /
    /// <see cref="EquipmentConfig.EffectMultipliers"/> 与运行期 <see cref="_appliedDeltas"/>
    /// 三块状态(用户偏好 + 运行时 Δ),用于 ProfileManager 切换时还原(design.md §11)。
    /// Restore 不主动调用 <c>AddEffectValue</c>,新 profile 下的 Δ 在用户重新触发
    /// <c>set-effect-mul</c> 时再校准。
    /// </para>
    /// <para>
    /// <b>Revert 协议</b>:OnRevert 中遍历 <see cref="_appliedDeltas"/>,反向调
    /// <c>save.AddEffectValue(effectId, -delta, true)</c> 撤销所有运行时 Δ,然后清空字典。
    /// 用户偏好 <see cref="EquipmentConfig.EffectMultipliers"/> 不改动 —— 玩家配置在面板里
    /// 看到的"上次设置的倍率"应在重启 / 模块重启后保留。
    /// </para>
    /// </remarks>
    public sealed class EquipmentModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "equipment";

        /// <summary>装备物品静态表名,由 <see cref="DBLoadCatalog"/> 反射读取。</summary>
        public const string EquipTableName = "DBLoad.Equip";

        /// <summary>EquipChange 事件枚举名(R6.6 强制刷新装备效果)。</summary>
        public const string EquipChangeEventName = "EquipChange";

        /// <summary>SaveData 上承载已穿戴装备的字段名(key = slot/EquipType, value = equipId)。</summary>
        public const string EquipDicFieldName = "m_equipDic";

        /// <summary>
        /// SaveData 上"已解锁装备图鉴"集合的字段名候选(R6.2 unlock-all)。
        /// 不同版本游戏可能在 <c>m_unlockedEquipBlueprints</c> / <c>m_equipBlueprints</c> /
        /// <c>m_unlockedEquips</c> 之间漂移,按顺序探测,第一个命中的字段视为生效。
        /// </summary>
        public static readonly string[] UnlockedEquipFieldCandidates = new[]
        {
            "m_unlockedEquipBlueprints",
            "m_equipBlueprints",
            "m_unlockedEquips",
        };

        /// <summary>"give-all-equips" 单件发放数量的钳制下限(R6.7)。</summary>
        public const int GiveAllCountMin = 1;

        /// <summary>"give-all-equips" 单件发放数量的钳制上限(R6.7)。</summary>
        public const int GiveAllCountMax = 9999;

        /// <summary>"give-all-equips" 单件发放数量的默认值(R6.7)。</summary>
        public const int DefaultGiveAllCountPerItem = 1;

        /// <summary>"set-effect-mul" 倍率参数的钳制下限(0 表示完全清零该面板属性)。</summary>
        public const float EffectMultiplierMin = 0f;

        /// <summary>"set-effect-mul" 倍率参数的钳制上限(避免误触把属性写到溢出)。</summary>
        public const float EffectMultiplierMax = 10f;

        /// <summary>"set-effect-mul" 倍率默认值(等价于"无倍率覆写")。</summary>
        public const float DefaultEffectMultiplier = 1f;

        /// <summary><see cref="Originals"/> 中"effectMul.&lt;effectId&gt;"键的前缀,见 design.md §M5。</summary>
        public const string EffectMulOriginalsPrefix = "effectMul.";

        // ---- 私有运行时状态 ------------------------------------------------

        /// <summary>
        /// 当前已应用到 <c>SaveData.m_effectDic</c> 的 Δ 值。
        /// 键 = effectId 字符串(<c>"Atk"</c> / <c>"Def"</c> 等),值 = 上次写入时的 Δ
        /// (即 <c>multiplier - 1.0</c>)。
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>用途</b>:
        /// <list type="bullet">
        /// <item><description><c>set-effect-mul</c>:写入新值前先反向 <c>AddEffectValue(-oldDelta, relative=true)</c>
        ///     撤销上次累积。</description></item>
        /// <item><description><c>OnRevert</c>:模块整体禁用 / 紧急关闭时,把所有 effectId 的 Δ 都撤销回 0。</description></item>
        /// <item><description><c>Snapshot/Restore</c>:Profile 切换时随状态打包,新 profile 接管。</description></item>
        /// </list>
        /// </para>
        /// <para>
        /// <b>线程安全</b>:模块所有 op handler / Tick / Revert 均在主线程顺序执行,无需加锁。
        /// </para>
        /// </remarks>
        private readonly Dictionary<string, float> _appliedDeltas =
            new Dictionary<string, float>(StringComparer.Ordinal);

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "装备";

        /// <summary>
        /// AvailableIn = Field ∪ Minigame。Boot/Menu/Combat 不在可写集。
        /// 与 design.md §5 22-module 表 equipment 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field | SessionMask.Minigame;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.Equip(1)",
            "SaveData.Unload(1)",
            "DBLoad.Item",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list": return HandleList();
                case "equip": return HandleEquip(req);
                case "unload": return HandleUnload(req);
                case "refresh-effect": return HandleRefreshEffect();
                case "wear-best": return HandleWearBest();
                case "unlock-all": return HandleUnlockAll();
                case "give-all-equips": return HandleGiveAllEquips(req);
                case "set-effect-mul": return HandleSetEffectMul(req);
                case "get-state": return BuildGetStateResponseFromSnapshot();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- OnRegister:首次构建 catalog 物品索引(与 InventoryModule 相同的兜底) -----

        /// <summary>
        /// 注入依赖之后构建 <see cref="DBLoadCatalog.ItemEntries"/> 索引(仅在表已就绪时生效)。
        /// 表未就绪也不抛异常,由 <see cref="HandleList"/> 兜底懒构建。
        /// </summary>
        protected override void OnRegisterCore()
        {
            if (Ctx?.Catalog == null) return;
            try
            {
                Ctx.Catalog.BuildItemSearchIndex();
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".OnRegisterCore BuildItemSearchIndex", ex);
            }
        }

        // ============================================================
        // op: list (R6.1)
        // ============================================================

        private CheatResponse HandleList()
        {
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }

            // 懒构建 ItemEntries:OnRegisterCore 时表可能还没就绪,这里再尝试一次。
            var entries = catalog.ItemEntries;
            if (entries == null || entries.Count == 0)
            {
                catalog.BuildItemSearchIndex();
                entries = catalog.ItemEntries;
            }

            var cfg = GetEquipmentConfig();
            // 配置不可用时降级到默认白名单 [3],至少保证 UI 能看到列表。
            var equipTypes = cfg?.EquipItemTypes;
            if (equipTypes == null || equipTypes.Count == 0)
            {
                equipTypes = new List<int> { 3 };
            }
            var typeSet = new HashSet<int>(equipTypes);

            // SaveData 未就绪也允许 list:owned 字典与 equipDic 取空,前端能至少渲染白名单装备图鉴。
            IDictionary itemDic = null;
            IDictionary equipDic = null;
            try { itemDic = Ctx?.Save?.ItemDic; } catch { itemDic = null; }
            equipDic = TryReadEquipDic();

            // ---- 1) 装备列表(按白名单筛选 + 合并 owned / isEquipped) ----
            //    遍历前先把 equipDic 的 value(equipId) 物化成 HashSet,O(1) 查 isEquipped。
            //    某些版本 equipDic 可能 key=equipType / value=equipId,也可能 key=equipId / value=slot;
            //    这里保守按"value 含数字 id"识别 isEquipped,再用 keys 物化"equipped 列表"。
            var equippedIdSet = BuildEquippedIdSet(equipDic);
            int total = entries == null ? 0 : entries.Count;
            var items = new List<object>();
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (!typeSet.Contains(e.Type)) continue;

                    int owned = ReadOwned(itemDic, e.Id);
                    bool isEquipped = equippedIdSet.Contains(e.Id);

                    items.Add(new Dictionary<string, object>
                    {
                        { "id", (long)e.Id },
                        { "name", e.Name },
                        { "quality", (long)e.Quality },
                        // R6.1:每条装备需要 equipType 字段;游戏侧 ItemData.m_type2 即为 EquipType。
                        // 这里直接透传 int,前端按 design.md §M6 EquipType 划分映射文案。
                        { "equipType", (long)e.Type2 },
                        { "isEquipped", isEquipped },
                        { "owned", (long)owned },
                    });
                }
            }
            // 装备列表稳定排序:按 quality 降序 → id 升序,与 InventoryModule.search 一致的"高品质先看"风格。
            items.Sort((a, b) =>
            {
                var da = (IDictionary<string, object>)a;
                var db = (IDictionary<string, object>)b;
                long qa = (long)da["quality"];
                long qb = (long)db["quality"];
                int cmpQ = qb.CompareTo(qa);
                if (cmpQ != 0) return cmpQ;
                long ia = (long)da["id"];
                long ib = (long)db["id"];
                return ia.CompareTo(ib);
            });

            // ---- 2) 已穿戴列表(slot, equipId) ----
            //    equipDic 缺失时返回空数组。
            var equipped = new List<object>();
            if (equipDic != null)
            {
                foreach (DictionaryEntry kv in equipDic)
                {
                    int slot = TryConvertToInt(kv.Key);
                    int equipId = TryConvertToInt(kv.Value);
                    // 0 / 负值视为"空槽位",不下发给 UI(R6.4 Unload 后可能保留 0 占位)。
                    if (equipId <= 0) continue;
                    equipped.Add(new Dictionary<string, object>
                    {
                        { "slot", (long)slot },
                        { "equipId", (long)equipId },
                    });
                }
                // 按 slot 升序;不要求严格数值定义,只为前端渲染稳定。
                equipped.Sort((a, b) =>
                {
                    var da = (IDictionary<string, object>)a;
                    var db = (IDictionary<string, object>)b;
                    return ((long)da["slot"]).CompareTo((long)db["slot"]);
                });
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "items", items },
                { "equipped", equipped },
                { "totalCatalog", (long)total },
                { "filteredCount", (long)items.Count },
            });
        }

        // ============================================================
        // op: equip (R6.4)
        // ============================================================

        private CheatResponse HandleEquip(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("equipId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 equipId");
            }
            int equipId = req.GetInt("equipId");

            // SaveManagerWrapper.Equip 走 GameBridge.Invoke 异步派发,失败由 ConvertIfNeeded / 反射层吞掉。
            // 这里仅捕获本层抛出的"参数 / 类型不匹配"等罕见异常。
            try { save.Equip(equipId); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "equipId", (long)equipId },
            });
        }

        // ============================================================
        // op: unload (R6.4)
        // ============================================================

        private CheatResponse HandleUnload(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("equipType"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 equipType");
            }
            int equipType = req.GetInt("equipType");

            // SaveManagerWrapper.Unload 在游戏内签名为 Unload(int) —— 第一个参数是 EquipType 的底层 int。
            // 这里直接透传,enum 装箱不在本类处理(由 GameBridge.ConvertIfNeeded 兜底)。
            try { save.Unload(equipType); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "equipType", (long)equipType },
            });
        }

        // ============================================================
        // op: refresh-effect (R6.6)
        // ============================================================

        private CheatResponse HandleRefreshEffect()
        {
            // EventManagerProxy.TrySend 内置:类型 / 单例 / enum 解析任一失败都返回 false 静默跳过。
            // 这里把"分发是否排队成功"如实回传,前端可据此提示用户"事件未注册"等。
            // 注意:即使 EventManager 不可用,本 op 也不返回错误 —— UI 仅展示 ok=false 的状态而不抛异常。
            // 这与 R6.6 "强制刷新装备效果" 的 best-effort 语义一致。
            bool dispatched = false;
            try
            {
                var proxy = ResolveEventManagerProxy();
                dispatched = proxy != null && proxy.TrySend(EquipChangeEventName);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".refresh-effect", ex);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "ok", true },
                { "dispatched", dispatched },
            });
        }

        // ============================================================
        // op: wear-best (R6.3)
        // ============================================================

        /// <summary>
        /// 对每个 EquipType(<c>m_type2</c>)选品质最高的一件装备穿上。
        /// </summary>
        /// <remarks>
        /// 步骤:
        /// <list type="number">
        /// <item><description>读 <see cref="DBLoadCatalog.ItemEntries"/>,按
        ///     <see cref="EquipmentConfig.EquipItemTypes"/> 白名单(默认 [3])筛装备。</description></item>
        /// <item><description>按 <see cref="ItemSearchEntry.Type2"/> 分桶,每桶选 quality 最大的一件
        ///     (并列时优先 id 较小者,与 list 排序方向保持一致)。</description></item>
        /// <item><description>对每件 best 装备调 <see cref="SaveManagerWrapper.Equip"/>(异步派发);
        ///     R6.3 明确"该过程 SHALL 自动调用 Unload 卸下原有装备",由游戏自身保证。</description></item>
        /// <item><description>循环结束后调 <see cref="EventManagerProxy.TrySend"/>("EquipChange") 强制刷新。</description></item>
        /// </list>
        /// SaveData 未就绪 → SESSION_FORBIDDEN;catalog 不可用 → REFLECTION_MISSING。
        /// </remarks>
        private CheatResponse HandleWearBest()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }

            var entries = catalog.ItemEntries;
            if (entries == null || entries.Count == 0)
            {
                catalog.BuildItemSearchIndex();
                entries = catalog.ItemEntries;
            }
            if (entries == null || entries.Count == 0)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "DBLoad.Item 不可用,无法计算最佳穿戴");
            }

            var cfg = GetEquipmentConfig();
            var equipTypes = cfg?.EquipItemTypes;
            if (equipTypes == null || equipTypes.Count == 0)
            {
                equipTypes = new List<int> { 3 };
            }
            var typeSet = new HashSet<int>(equipTypes);

            // 按 m_type2 分桶,记录每个桶里 quality 最大的条目。
            // 并列时优先 id 较小的,保证 wear-best 的结果具有可重复性。
            var bestByEquipType = new Dictionary<int, ItemSearchEntry>();
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (!typeSet.Contains(e.Type)) continue;

                if (!bestByEquipType.TryGetValue(e.Type2, out var current))
                {
                    bestByEquipType[e.Type2] = e;
                    continue;
                }
                if (e.Quality > current.Quality ||
                    (e.Quality == current.Quality && e.Id < current.Id))
                {
                    bestByEquipType[e.Type2] = e;
                }
            }

            // 落盘:逐件派发 Equip。SaveManagerWrapper.Equip 内部走异步 Invoke,
            // 单条失败已在反射层吞掉,这里仅捕获本层抛出的"参数 / 类型不匹配"等罕见异常。
            var picked = new List<object>(bestByEquipType.Count);
            // 按 equipType 升序遍历:输出顺序稳定,便于测试断言与 UI 渲染。
            var equipTypesOrdered = new List<int>(bestByEquipType.Keys);
            equipTypesOrdered.Sort();
            foreach (var equipType in equipTypesOrdered)
            {
                var best = bestByEquipType[equipType];
                try { save.Equip(best.Id); }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".wear-best id=" + best.Id, ex); }
                picked.Add(new Dictionary<string, object>
                {
                    { "equipType", (long)equipType },
                    { "equipId", (long)best.Id },
                    { "quality", (long)best.Quality },
                });
            }

            // R6.3 / R6.6 联动:派发完装备后强制游戏重算属性。
            // EventManager 不可用时 TrySend 静默返回 false,不影响主路径。
            bool dispatched = false;
            try
            {
                var proxy = ResolveEventManagerProxy();
                dispatched = proxy != null && proxy.TrySend(EquipChangeEventName);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".wear-best refresh-effect", ex);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count", (long)picked.Count },
                { "items", picked },
                { "dispatched", dispatched },
            });
        }

        // ============================================================
        // op: unlock-all (R6.2)
        // ============================================================

        /// <summary>
        /// 把所有装备类物品 id 写入 <c>SaveData</c> 的"已解锁装备图鉴"集合。
        /// </summary>
        /// <remarks>
        /// <para>
        /// 不同版本游戏的字段名漂移,按 <see cref="UnlockedEquipFieldCandidates"/> 顺序探测,
        /// 第一个命中的字段视为生效。集合期望实现 <see cref="IEnumerable"/> 与 <c>Add(int)</c> 方法
        /// (HashSet&lt;int&gt; / List&lt;int&gt; 等都满足)。
        /// </para>
        /// <para>
        /// 字段或 Add 方法不可用时返回 <see cref="CheatIpcServer.ErrorReflectionMissing"/> 并 toast 提示
        /// "该游戏版本不支持装备解锁清单",上层据此降级隐藏按钮。
        /// </para>
        /// </remarks>
        private CheatResponse HandleUnlockAll()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var catalog = Ctx?.Catalog;
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }
            var sd = save.SaveDataObj;
            if (sd == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            // 1) 探测候选字段,记下第一个非 null 的引用与字段名。
            object collection = null;
            string strategy = null;
            for (int i = 0; i < UnlockedEquipFieldCandidates.Length; i++)
            {
                string name = UnlockedEquipFieldCandidates[i];
                IEnumerable raw;
                try { raw = Ctx.Bridge.ReadField<IEnumerable>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".unlock-all read " + name, ex);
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
                    "该游戏版本不支持装备解锁清单",
                    ToastLevel.Warning);
                Ctx?.Log?.Warning(ModuleId + ".unlock-all: " +
                    string.Join("/", UnlockedEquipFieldCandidates) + " 字段全部缺失");
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到装备解锁集合");
            }

            // 2) 解析 Add(int) 方法:HashSet<int> / List<int> / SortedSet<int> 都暴露同名重载。
            //    取按 int 形参的精确重载,避免误命中 Add(object) 等漂移。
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
                Ctx?.Log?.Exception(ModuleId + ".unlock-all resolve Add(int)", ex);
            }
            if (addMethod == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持装备解锁清单",
                    ToastLevel.Warning);
                Ctx?.Log?.Warning(ModuleId + ".unlock-all: 集合 " + collection.GetType().FullName +
                    " 上找不到 Add(int) 方法");
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "装备解锁集合上无 Add(int) 方法");
            }

            // 3) 按白名单遍历 catalog,逐件 Add。HashSet 重复 Add 自然幂等;
            //    List/SortedSet 重复 Add 也不影响功能,这里不做先 Contains 检查避免双倍反射开销。
            var entries = catalog.ItemEntries;
            if (entries == null || entries.Count == 0)
            {
                catalog.BuildItemSearchIndex();
                entries = catalog.ItemEntries;
            }
            var cfg = GetEquipmentConfig();
            var equipTypes = cfg?.EquipItemTypes;
            if (equipTypes == null || equipTypes.Count == 0)
            {
                equipTypes = new List<int> { 3 };
            }
            var typeSet = new HashSet<int>(equipTypes);

            int unlocked = 0;
            int failed = 0;
            if (entries != null)
            {
                var oneArg = new object[1];
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (!typeSet.Contains(e.Type)) continue;
                    try
                    {
                        oneArg[0] = e.Id;
                        addMethod.Invoke(collection, oneArg);
                        unlocked++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Ctx?.Log?.Exception(ModuleId + ".unlock-all id=" + e.Id, ex);
                    }
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "unlocked", (long)unlocked },
                { "failed", (long)failed },
                { "strategy", strategy },
            });
        }

        // ============================================================
        // op: give-all-equips (R6.7) — BatchOperation
        // ============================================================

        /// <summary>
        /// 把所有装备类物品按 <c>countPerItem</c> 份数发放到背包(分帧批量)。
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item><description><c>countPerItem</c> 默认 1,钳制到 [<see cref="GiveAllCountMin"/>,
        ///     <see cref="GiveAllCountMax"/>]。</description></item>
        /// <item><description>每条调 <c>save.ChangeItem(id, countPerItem, false)</c>:与 R5.3 give-all
        ///     同款的"不弹获得飘字"语义,避免批量发放时游戏 UI 被 toast 淹没。</description></item>
        /// <item><description>SaveData 未就绪 → SESSION_FORBIDDEN;catalog 空 → REFLECTION_MISSING;
        ///     BatchOperationRunner 不可用 → REFLECTION_MISSING。</description></item>
        /// </list>
        /// </remarks>
        private CheatResponse HandleGiveAllEquips(CheatRequest req)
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
            if (catalog == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "DBLoadCatalog 不可用");
            }

            var entries = catalog.ItemEntries;
            if (entries == null || entries.Count == 0)
            {
                catalog.BuildItemSearchIndex();
                entries = catalog.ItemEntries;
            }
            if (entries == null || entries.Count == 0)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "DBLoad.Item 不可用,无法批量发放");
            }

            int countPerItem = req != null && req.Args != null && req.Args.ContainsKey("countPerItem")
                ? req.GetInt("countPerItem")
                : DefaultGiveAllCountPerItem;
            if (countPerItem < GiveAllCountMin) countPerItem = GiveAllCountMin;
            if (countPerItem > GiveAllCountMax) countPerItem = GiveAllCountMax;

            var cfg = GetEquipmentConfig();
            var equipTypes = cfg?.EquipItemTypes;
            if (equipTypes == null || equipTypes.Count == 0)
            {
                equipTypes = new List<int> { 3 };
            }
            var typeSet = new HashSet<int>(equipTypes);

            // 锚定一份装备 id 列表;BatchOperation 在分帧推进时使用稳定快照,
            // 避免迭代过程中 catalog 索引被重建。
            var ids = new List<int>();
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (!typeSet.Contains(e.Type)) continue;
                ids.Add(e.Id);
            }
            if (ids.Count == 0)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "白名单内没有装备类物品,无法发放");
            }

            string batchId = "equipment-give-all-equips-" + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "发放全部装备",
                steps: GiveAllEquipsSteps(ids, countPerItem),
                total: ids.Count);
            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// give-all-equips 的 step 迭代器:每次 yield 推进一个装备 id,
        /// 直接 <c>ChangeItem(id, countPerItem, false)</c>,不与现有持有量 diff。
        /// 单条失败不中止整批,与 InventoryModule.give-all 语义一致。
        /// </summary>
        private IEnumerator<int> GiveAllEquipsSteps(List<int> ids, int countPerItem)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];

                var save = Ctx?.Save;
                if (save != null && save.IsReady && countPerItem > 0)
                {
                    try { save.ChangeItem(id, countPerItem, false); }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + ".give-all-equips id=" + id, ex);
                    }
                }
                yield return id;
            }
        }

        // ============================================================
        // op: set-effect-mul (R6.5)
        // ============================================================

        /// <summary>
        /// 把指定 <c>effectId</c> 的"全局倍率覆写"调到 <paramref name="req"/>.multiplier。
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>simplified 实现</b>:精确"目标值 = base * multiplier"需要拿到游戏内属性基线,
        /// 不易获取。这里维护 <see cref="_appliedDeltas"/> 记录每个 effectId 上次写入的 Δ
        /// (其值固定为 <c>multiplier - 1.0</c>),切换倍率时:
        /// <list type="number">
        /// <item><description>从字典读上一次的 <c>oldDelta</c>(缺失视为 0)。</description></item>
        /// <item><description>调 <c>save.AddEffectValue(effectId, -oldDelta, true)</c> 撤销上一次叠加。</description></item>
        /// <item><description>计算 <c>newDelta = multiplier - 1.0</c>。</description></item>
        /// <item><description>调 <c>save.AddEffectValue(effectId, newDelta, true)</c> 应用新基础 Δ。</description></item>
        /// <item><description>更新 <see cref="_appliedDeltas"/>[effectId] = newDelta。</description></item>
        /// <item><description>持久化 <see cref="EquipmentConfig.EffectMultipliers"/>[effectId] = multiplier。</description></item>
        /// <item><description>同步把 <c>newDelta</c> 写到 <see cref="CheatModuleBase.Originals"/>
        ///     (key = <c>"effectMul." + effectId</c>),与 design.md §M5 / §11 "Revert 反向调用"语义对齐。</description></item>
        /// </list>
        /// </para>
        /// <para>
        /// <b>错误码</b>:SaveData 未就绪 → SESSION_FORBIDDEN;effectId 缺失 / 非字符串 / 空串
        /// → BAD_REQUEST;multiplier 缺失或非数值 → BAD_REQUEST。
        /// 倍率超出 <see cref="EffectMultiplierMin"/> /
        /// <see cref="EffectMultiplierMax"/> 范围会被钳制(返回 ok 但 <c>clamped=true</c>)。
        /// </para>
        /// </remarks>
        private CheatResponse HandleSetEffectMul(CheatRequest req)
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
            if (req.Args == null || !req.Args.ContainsKey("multiplier"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 multiplier");
            }
            double rawMul = req.GetDouble("multiplier", double.NaN);
            if (double.IsNaN(rawMul))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "multiplier 不是合法数值");
            }
            float multiplier = ClampMultiplier((float)rawMul, out bool clamped);

            // 1) 读出上次"已记录的累计 Δ":运行时优先取 _appliedDeltas;若它为空(模块刚 Restore 进来)
            //    则回退到 EquipmentConfig.EffectMultipliers[effectId] - 1.0 推算出的 Δ。
            //    这两条路径在正常路径下结果一致,只在 Profile 切换 / Restore 后第一次设置时分叉。
            float previousMultiplier = DefaultEffectMultiplier;
            var cfg = GetEquipmentConfig();
            if (cfg != null && cfg.EffectMultipliers != null &&
                cfg.EffectMultipliers.TryGetValue(effectId, out var cfgMul))
            {
                previousMultiplier = cfgMul;
            }

            float oldDelta;
            if (!_appliedDeltas.TryGetValue(effectId, out oldDelta))
            {
                oldDelta = 0f; // 真正没下发过任何 Δ:不撤销。
            }

            // 2) 撤销旧 Δ(若不为 0)。relative=true 让游戏侧对当前 effect 做"加上 -oldDelta"。
            //    这里把整个写入过程包在 try/catch 里:撤销失败时也要尽力推进新值,避免卡在中间态。
            try
            {
                if (oldDelta != 0f)
                {
                    save.AddEffectValue(effectId, -oldDelta, true);
                }
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".set-effect-mul revoke old id=" + effectId, ex);
            }

            // 3) 应用新基础 Δ。multiplier=1.0 时 newDelta=0,等价于"重置为不修改"。
            float newDelta = multiplier - DefaultEffectMultiplier;
            try
            {
                if (newDelta != 0f)
                {
                    save.AddEffectValue(effectId, newDelta, true);
                }
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".set-effect-mul apply new id=" + effectId, ex);
            }

            // 4) 更新运行时状态。Δ=0 视为"未启用",从字典中移除以保持 Snapshot 紧凑。
            if (newDelta == 0f)
            {
                _appliedDeltas.Remove(effectId);
                Originals.Remove(EffectMulOriginalsPrefix + effectId);
            }
            else
            {
                _appliedDeltas[effectId] = newDelta;
                Originals[EffectMulOriginalsPrefix + effectId] = newDelta;
            }

            // 5) 持久化用户偏好。即使 multiplier=1.0(等于关闭),也写入 EffectMultipliers
            //    让 UI 重启后回显"用户上次确实按过滑条"。
            if (cfg != null)
            {
                if (cfg.EffectMultipliers == null) cfg.EffectMultipliers = new Dictionary<string, float>();
                cfg.EffectMultipliers[effectId] = multiplier;
                Ctx?.Config?.MarkDirty();
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "effectId", effectId },
                { "multiplier", (double)multiplier },
                { "previousMultiplier", (double)previousMultiplier },
                { "appliedDelta", (double)newDelta },
                { "clamped", clamped },
            });
        }

        private static float ClampMultiplier(float v, out bool clamped)
        {
            if (v < EffectMultiplierMin) { clamped = true; return EffectMultiplierMin; }
            if (v > EffectMultiplierMax) { clamped = true; return EffectMultiplierMax; }
            clamped = false;
            return v;
        }

        // ============================================================
        // Snapshot / Restore / Revert (R6.5 + design.md §11)
        // ============================================================

        /// <summary>
        /// 序列化当前激活 profile 的 EquipmentConfig 与运行时 <see cref="_appliedDeltas"/>。
        /// 用于 ProfileManager 切换时的整体复制(design.md §11)。
        /// </summary>
        /// <remarks>
        /// 输出 JSON 结构:
        /// <code>
        /// {
        ///   "equipItemTypes": [3],
        ///   "effectMultipliers": { "Atk": 2.0, "Crt": 1.5 },
        ///   "appliedDeltas":     { "Atk": 1.0, "Crt": 0.5 }
        /// }
        /// </code>
        /// EquipmentConfig 不可用时返回 null(交回基类语义"无需持久化")。
        /// </remarks>
        public override string Snapshot()
        {
            var cfg = GetEquipmentConfig();
            if (cfg == null && _appliedDeltas.Count == 0) return null;

            var equipTypes = new List<object>();
            if (cfg?.EquipItemTypes != null)
            {
                for (int i = 0; i < cfg.EquipItemTypes.Count; i++)
                {
                    equipTypes.Add((long)cfg.EquipItemTypes[i]);
                }
            }

            var effectMul = new Dictionary<string, object>();
            if (cfg?.EffectMultipliers != null)
            {
                foreach (var kv in cfg.EffectMultipliers)
                {
                    effectMul[kv.Key] = (double)kv.Value;
                }
            }

            var deltas = new Dictionary<string, object>();
            foreach (var kv in _appliedDeltas)
            {
                deltas[kv.Key] = (double)kv.Value;
            }

            return MiniJson.Serialize(new Dictionary<string, object>
            {
                { "equipItemTypes", equipTypes },
                { "effectMultipliers", effectMul },
                { "appliedDeltas", deltas },
            });
        }

        /// <summary>
        /// 反序列化 Snapshot 字符串,恢复 EquipmentConfig 与 <see cref="_appliedDeltas"/>。
        /// </summary>
        /// <remarks>
        /// <b>关键</b>:Restore 不主动调用 <c>AddEffectValue</c>。
        /// 新 profile 接管后,<see cref="_appliedDeltas"/> 与游戏侧 effect 状态可能不一致 ——
        /// 这种"漂移"由后续 <c>set-effect-mul</c> op 自动校准(撤销 oldDelta 时用的就是 Restore 进来的值)。
        /// 这样能避免 Restore 在主线程写入大量 effect 引发卡顿。
        /// </remarks>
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

            var cfg = GetEquipmentConfig();
            if (cfg != null)
            {
                // ---- equipItemTypes ----
                if (dict.TryGetValue("equipItemTypes", out var rawTypes) && rawTypes is IList<object> typesList)
                {
                    if (cfg.EquipItemTypes == null) cfg.EquipItemTypes = new List<int>();
                    cfg.EquipItemTypes.Clear();
                    for (int i = 0; i < typesList.Count; i++)
                    {
                        cfg.EquipItemTypes.Add(CoerceInt(typesList[i]));
                    }
                }

                // ---- effectMultipliers ----
                if (dict.TryGetValue("effectMultipliers", out var rawMul) &&
                    rawMul is IDictionary<string, object> mulDict)
                {
                    if (cfg.EffectMultipliers == null) cfg.EffectMultipliers = new Dictionary<string, float>();
                    cfg.EffectMultipliers.Clear();
                    foreach (var kv in mulDict)
                    {
                        cfg.EffectMultipliers[kv.Key] = (float)CoerceDouble(kv.Value, DefaultEffectMultiplier);
                    }
                }
            }

            // ---- appliedDeltas (运行时状态;不依赖 cfg) ----
            _appliedDeltas.Clear();
            // 同时清掉旧的 effectMul.* Originals 键,避免 Profile 切换后残留前一份运行时 Δ 标记。
            var stale = new List<string>();
            foreach (var key in Originals.Keys)
            {
                if (key != null && key.StartsWith(EffectMulOriginalsPrefix, StringComparison.Ordinal))
                    stale.Add(key);
            }
            for (int i = 0; i < stale.Count; i++) Originals.Remove(stale[i]);

            if (dict.TryGetValue("appliedDeltas", out var rawDeltas) &&
                rawDeltas is IDictionary<string, object> deltaDict)
            {
                foreach (var kv in deltaDict)
                {
                    float delta = (float)CoerceDouble(kv.Value, 0d);
                    if (delta == 0f) continue;
                    _appliedDeltas[kv.Key] = delta;
                    Originals[EffectMulOriginalsPrefix + kv.Key] = delta;
                }
            }

            Ctx?.Config?.MarkDirty();
        }

        /// <summary>
        /// 模块禁用 / 紧急关闭时,反向调用 <c>save.AddEffectValue(effectId, -delta, true)</c>
        /// 撤销所有运行时 Δ,然后清空 <see cref="_appliedDeltas"/>。
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item><description>SaveData 未就绪时只清空字典,不写入(下次进 Field 时由用户重新触发)。</description></item>
        /// <item><description>不动 <see cref="EquipmentConfig.EffectMultipliers"/> —— 用户偏好保留,
        ///     模块再次启用时仍然显示"上次的滑条位置"。</description></item>
        /// <item><description>本方法被 <see cref="CheatModuleBase.Revert"/> 调用前已包裹 try/catch,
        ///     单条 AddEffectValue 失败也不影响其余 effectId 的撤销。</description></item>
        /// </list>
        /// </remarks>
        protected override void OnRevert()
        {
            if (_appliedDeltas.Count == 0) return;

            var save = Ctx?.Save;
            bool canWrite = save != null && save.IsReady;
            if (canWrite)
            {
                // 拷贝一份 keys 防止迭代过程中 _appliedDeltas 被改动。
                var keys = new List<string>(_appliedDeltas.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    string effectId = keys[i];
                    float delta = _appliedDeltas[effectId];
                    if (delta == 0f) continue;
                    try
                    {
                        save.AddEffectValue(effectId, -delta, true);
                    }
                    catch (Exception ex)
                    {
                        Ctx?.Log?.Exception(ModuleId + ".OnRevert id=" + effectId, ex);
                    }
                }
            }

            _appliedDeltas.Clear();
            // 基类 Revert() 会在 finally 里 Originals.Clear(),无需在这里手动清。
        }

        // ============================================================
        // 辅助:配置 / SaveData / equip 索引
        // ============================================================

        /// <summary>
        /// 取当前激活 profile 的 EquipmentConfig;ConfigStore / Profiles 不可用时返回 null。
        /// 必要时初始化 <see cref="ProfileConfig.Modules"/> 与 <see cref="ModuleConfigs.Equipment"/>。
        /// </summary>
        private EquipmentConfig GetEquipmentConfig()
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
            if (profile.Modules.Equipment == null) profile.Modules.Equipment = new EquipmentConfig();
            return profile.Modules.Equipment;
        }

        /// <summary>
        /// 解析 <c>SaveData.m_equipDic</c> 引用。字段缺失或 SaveData 未就绪返回 null。
        /// </summary>
        /// <remarks>
        /// 装备字典在不同版本可能不存在(老存档 / 数据漂移),返回 null 时调用方按"已穿戴列表为空"
        /// 处理,这与 R6.1 的兜底语义一致。
        /// </remarks>
        private IDictionary TryReadEquipDic()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return null;
            var sd = save.SaveDataObj;
            if (sd == null) return null;
            try
            {
                return Ctx.Bridge.ReadField<IDictionary>(sd, EquipDicFieldName);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".TryReadEquipDic", ex);
                return null;
            }
        }

        /// <summary>
        /// 把 m_equipDic 中所有 value(已穿戴的 equipId)收集成 HashSet,
        /// 用于 list 路径的 O(1) isEquipped 判定。
        /// </summary>
        private static HashSet<int> BuildEquippedIdSet(IDictionary equipDic)
        {
            var set = new HashSet<int>();
            if (equipDic == null) return set;
            foreach (DictionaryEntry kv in equipDic)
            {
                int v = TryConvertToInt(kv.Value);
                if (v > 0) set.Add(v);
            }
            return set;
        }

        /// <summary>
        /// 通用 int 解包:支持 int / long / short / enum 装箱。失败返回 0(视为"无装备")。
        /// </summary>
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

        /// <summary>
        /// MiniJson 反序列化结果的 int 强制转换:long → int / double → int / 字符串 → int。
        /// 用于 <see cref="Restore"/> 中读取 equipItemTypes 数组元素。
        /// </summary>
        private static int CoerceInt(object raw)
        {
            switch (raw)
            {
                case null: return 0;
                case int i: return i;
                case long l: return (int)l;
                case double d: return (int)d;
                case bool b: return b ? 1 : 0;
                case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x): return x;
                default:
                    try { return Convert.ToInt32(raw, CultureInfo.InvariantCulture); }
                    catch { return 0; }
            }
        }

        /// <summary>
        /// MiniJson 反序列化结果的 double 强制转换:long → double / double → double / 字符串 → double。
        /// 用于 <see cref="Restore"/> 中读取 effectMultipliers / appliedDeltas 值。
        /// </summary>
        private static double CoerceDouble(object raw, double fallback)
        {
            switch (raw)
            {
                case null: return fallback;
                case double d: return d;
                case long l: return l;
                case int i: return i;
                case bool b: return b ? 1d : 0d;
                case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var x): return x;
                default: return fallback;
            }
        }

        /// <summary>读取背包里物品的持有数量;字典缺失或类型异常返回 0。</summary>
        private static int ReadOwned(IDictionary itemDic, int id)
        {
            if (itemDic == null) return 0;
            try
            {
                if (!itemDic.Contains(id)) return 0;
                var raw = itemDic[id];
                if (raw is int c) return c;
                if (raw == null) return 0;
                return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }

        /// <summary>
        /// 解析 EventManagerProxy:CheatContext 不直接持有,这里按需 lazy 构造一个共享 proxy。
        /// </summary>
        /// <remarks>
        /// 模块在 OnRegister 之后第一次调用 refresh-effect 时构造 proxy 并缓存到 <see cref="_eventProxy"/>;
        /// Bridge 不可用时返回 null。同步构造无需锁:Tick / Handle 都在主线程顺序执行。
        /// </remarks>
        private EventManagerProxy ResolveEventManagerProxy()
        {
            if (_eventProxy != null) return _eventProxy;
            if (Ctx?.Bridge == null) return null;
            _eventProxy = new EventManagerProxy(Ctx.Bridge);
            return _eventProxy;
        }

        private EventManagerProxy _eventProxy;
    }
}
