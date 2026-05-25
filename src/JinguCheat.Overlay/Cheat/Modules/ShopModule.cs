using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 商店模块 <c>shop</c>。详见 design.md §M11 与 requirements.md R12.1 / R12.2 / R12.6 / R18.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.11):
    /// <list type="bullet">
    /// <item><description><c>refresh-all</c>(R12.1):遍历 <c>m_npcDic</c> 全部 NPC,
    ///     依次调用候选方法 <see cref="RefreshShopMethodCandidates"/>
    ///     (<c>RefreshShop</c> / <c>ResetShop</c> / <c>RebuildShop</c>),首个命中即视为生效。</description></item>
    /// <item><description><c>refresh-one</c>(R12.2):args { npcId } 调单个 NPC 的 RefreshShop。</description></item>
    /// <item><description><c>infinite-stock-toggle</c>(R12.6):args { enabled } 持久化到
    ///     <see cref="ShopConfig.InfiniteStock"/>;开启状态下 <see cref="OnTick"/> 每秒
    ///     遍历全部 NPC 的库存字典并把每条 &lt; 99 的数量补到 99。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>InfiniteShopStock 实现策略</b>(design.md §M11、R12.6):
    /// <list type="number">
    /// <item><description>每 1000ms tick 一次,启动时把 m_npcDic 的 key 列表物化为 <see cref="_npcCursor"/>
    ///     游标驱动的稳定列表;之后每帧推进 <see cref="StockBatchSize"/> = 20 个 NPC,
    ///     扫完全部后归零游标,等下次 tick 重新物化。</description></item>
    /// <item><description>对每个 NPC 反射读取 <c>m_shopItemDic</c>(候选字段
    ///     <see cref="ShopItemDicFieldCandidates"/>),IDictionary 中 value 类型可能是 int / long /
    ///     short / byte 等多种整型,本模块统一按 long 比较与写回。</description></item>
    /// <item><description>所有候选字段都缺失时,按 <b>R18.8</b> 处理:把 <see cref="ShopConfig.InfiniteStock"/>
    ///     置回 false 并 <c>PushToast(Warning)</c>;缓存 <see cref="_shopFieldUnsupported"/> 永久 skip。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>SaveData 未就绪</b>:写入 op 在 <see cref="SaveManagerWrapper.IsReady"/> 不通过时
    /// 返回 SESSION_FORBIDDEN。OnTick 在 SaveData 不可用时 return,不抛异常、不写日志(R2.9 风格)。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;
    /// 写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>Snapshot/Restore</b>:模块仅持久化 <see cref="ShopConfig.InfiniteStock"/>(走 ConfigStore 的
    /// profile schema),不需要在模块自己的 Snapshot 字符串里再保存运行期状态。
    /// 走基类默认实现(返回 null / no-op)。
    /// </para>
    /// </remarks>
    public sealed class ShopModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "shop";

        /// <summary>InfiniteShopStock 驱动 OnTick 的间隔,单位毫秒(design.md §M11)。</summary>
        public const int StockTickIntervalMs = 1000;

        /// <summary>InfiniteShopStock 单次 tick 推进的 NPC 数(R12.6 / design.md §M11)。</summary>
        public const int StockBatchSize = 20;

        /// <summary>InfiniteShopStock 库存补齐目标值(R12.6 固定值)。</summary>
        public const int StockTarget = 99;

        /// <summary>"刷新单个 NPC 商店"的方法名候选,优先 RefreshShop。</summary>
        public static readonly string[] RefreshShopMethodCandidates = new[]
        {
            "RefreshShop",
            "ResetShop",
            "RebuildShop",
        };

        /// <summary>NPC 上"商店库存字典"的字段名候选(design.md §M11 与 R12.6 均提及 m_itemDic)。</summary>
        public static readonly string[] ShopItemDicFieldCandidates = new[]
        {
            "m_shopItemDic",
            "m_storeItemDic",
            "m_itemDic",
        };

        // ---- 私有运行时状态(InfiniteShopStock) ---------------------------

        /// <summary>当前批次稳定的 NPC id 快照;新一轮扫描时重新物化。</summary>
        private List<int> _stockNpcIds;

        /// <summary>当前批次推进游标,指向 <see cref="_stockNpcIds"/> 的下一个待处理位置。</summary>
        private int _npcCursor;

        /// <summary>"已确认 m_shopItemDic 字段缺失"标志,触达后永久 skip(R18.8)。</summary>
        private bool _shopFieldUnsupported;

        /// <summary>RefreshShop 候选方法在 NpcInfo 上的命中缓存。null + resolved=true 表示"已确认缺失"。</summary>
        private string _resolvedRefreshShop;
        private bool _refreshShopResolved;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "商店";

        /// <summary>
        /// AvailableIn = Field。Boot/Menu/Combat/Minigame 不在可写集。
        /// 与 design.md §5 22-module 表 shop 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <summary>仅 InfiniteShopStock 启用时驱动 OnTick(1000ms),关闭时整 tick no-op。</summary>
        public override int TickIntervalMs => StockTickIntervalMs;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_npcDic",
            "NpcInfo",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "refresh-all":            return HandleRefreshAll();
                case "refresh-one":            return HandleRefreshOne(req);
                case "infinite-stock-toggle":  return HandleInfiniteStockToggle(req);
                case "get-state":              return BuildGetStateResponseFromSnapshot();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: refresh-all (R12.1)
        // ============================================================

        private CheatResponse HandleRefreshAll()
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

            // 物化 (id, npcInfo) 元组,避免遍历期间字典被改动。
            var entries = new List<KeyValuePair<int, object>>(dic.Count);
            foreach (DictionaryEntry e in dic)
            {
                if (e.Key is int id && e.Value != null)
                {
                    entries.Add(new KeyValuePair<int, object>(id, e.Value));
                }
            }
            if (entries.Count == 0)
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "refreshed", 0L },
                    { "failed",    0L },
                });
            }

            // 解析候选方法,首个命中即视为生效;命中后缓存。所有 NPC 共享同一个方法名。
            string method = ResolveRefreshShopMethod(entries[0].Value);
            if (string.IsNullOrEmpty(method))
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持商店刷新",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "NpcInfo 上未找到 RefreshShop / ResetShop / RebuildShop 方法");
            }

            int refreshed = 0;
            int failed = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                int id = entries[i].Key;
                object npcInfo = entries[i].Value;
                try
                {
                    Ctx.Bridge.Invoke(npcInfo, method);
                    refreshed++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".refresh-all id=" + id, ex);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "refreshed", (long)refreshed },
                { "failed",    (long)failed },
                { "strategy",  method },
            });
        }

        // ============================================================
        // op: refresh-one (R12.2)
        // ============================================================

        private CheatResponse HandleRefreshOne(CheatRequest req)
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

            string method = ResolveRefreshShopMethod(npcInfo);
            if (string.IsNullOrEmpty(method))
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持商店刷新",
                    ToastLevel.Warning);
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "NpcInfo 上未找到 RefreshShop / ResetShop / RebuildShop 方法");
            }

            try { Ctx.Bridge.Invoke(npcInfo, method); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "npcId",    (long)npcId },
                { "strategy", method },
            });
        }

        // ============================================================
        // op: infinite-stock-toggle (R12.6)
        // ============================================================

        private CheatResponse HandleInfiniteStockToggle(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetShopConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            bool enabled = req.GetBool("enabled");
            cfg.InfiniteStock = enabled;

            // 切回 false 时清掉运行期游标 + "字段缺失"标志,
            // 让用户在下一版本游戏 / 重启后能重新探测。
            if (!enabled)
            {
                _stockNpcIds = null;
                _npcCursor = 0;
                _shopFieldUnsupported = false;
            }

            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "infiniteStock", enabled },
            });
        }

        // ============================================================
        // OnTick:InfiniteShopStock (R12.6 / R18.8)
        // ============================================================

        /// <summary>
        /// 1Hz 节流的 tick:仅在 InfiniteStock 启用时做实际工作。
        /// 关闭时整 tick 是 no-op,零开销。
        /// </summary>
        protected override void OnTick(long nowMs)
        {
            var cfg = GetShopConfig();
            if (cfg == null || !cfg.InfiniteStock) return;
            if (_shopFieldUnsupported) return;

            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return; // SaveData 未就绪 → 静默跳过(R2.9 风格)

            var dic = save.NpcDic;
            if (dic == null) return;

            // 一轮扫描结束(或首次进入)时,重新物化 id 列表。
            // 物化期间过滤掉 null value,避免每帧内层多余的 null 检查。
            if (_stockNpcIds == null || _npcCursor >= _stockNpcIds.Count)
            {
                _stockNpcIds = new List<int>(dic.Count);
                foreach (DictionaryEntry e in dic)
                {
                    if (e.Key is int id && e.Value != null)
                    {
                        _stockNpcIds.Add(id);
                    }
                }
                _npcCursor = 0;
                if (_stockNpcIds.Count == 0) return;
            }

            // 单 tick 最多推进 StockBatchSize(20) 个 NPC,与 design.md §M11 对齐。
            int end = Math.Min(_npcCursor + StockBatchSize, _stockNpcIds.Count);
            for (int i = _npcCursor; i < end; i++)
            {
                int id = _stockNpcIds[i];
                object npcInfo;
                try { npcInfo = dic.Contains(id) ? dic[id] : null; }
                catch { npcInfo = null; }
                if (npcInfo == null) continue;
                ApplyInfiniteStockOnNpc(npcInfo);
                if (_shopFieldUnsupported)
                {
                    // 字段定位失败 → R18.8:已 toast + 关开关,后续 tick 永久 skip。
                    _stockNpcIds = null;
                    _npcCursor = 0;
                    cfg.InfiniteStock = false;
                    Ctx?.Config?.MarkDirty();
                    return;
                }
            }
            _npcCursor = end;
        }

        /// <summary>
        /// 在指定 NpcInfo 实例上扫候选 m_shopItemDic 字段,把所有 value &lt; 99 的条目补到 99。
        /// 字段缺失返回时设置 <see cref="_shopFieldUnsupported"/>。
        /// </summary>
        private void ApplyInfiniteStockOnNpc(object npcInfo)
        {
            IDictionary stockDic = ResolveShopItemDic(npcInfo);
            if (stockDic == null)
            {
                // 未找到字段 → 单个 NPC 缺失不一定代表全局缺失(版本差异),
                // 但 R12.6 / design.md §M11 假设全部 NPC 同构,这里直接判全局不支持。
                _shopFieldUnsupported = true;
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持无限商店库存",
                    ToastLevel.Warning);
                Ctx?.Log?.Warning(ModuleId + ".OnTick: " +
                    string.Join("/", ShopItemDicFieldCandidates) + " 字段全部缺失");
                return;
            }

            // 物化 keys,避免遍历期间改写 value 引发 InvalidOperationException。
            var keys = new List<object>(stockDic.Count);
            foreach (DictionaryEntry e in stockDic)
            {
                if (e.Key != null) keys.Add(e.Key);
            }
            for (int i = 0; i < keys.Count; i++)
            {
                object key = keys[i];
                object cur;
                try { cur = stockDic[key]; }
                catch { continue; }
                if (cur == null) continue;

                long curLong;
                try { curLong = Convert.ToInt64(cur); }
                catch { continue; }
                if (curLong >= StockTarget) continue;

                // 按原 value 类型回写,避免破坏字典 value 类型契约。
                object boxed = ConvertToOriginalType(cur.GetType(), StockTarget);
                if (boxed == null) continue;
                try { stockDic[key] = boxed; }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".OnTick stock[" + key + "]=99", ex);
                }
            }
        }

        // ============================================================
        // 私有辅助
        // ============================================================

        /// <summary>取当前激活 profile 的 ShopConfig;ConfigStore / Profiles 不可用时返回 null。</summary>
        private ShopConfig GetShopConfig()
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
            if (profile.Modules.Shop == null) profile.Modules.Shop = new ShopConfig();
            return profile.Modules.Shop;
        }

        /// <summary>序列化 ShopConfig 为 MiniJson 字符串（task 13.5 read-back 与 R23.6 profile 切换共用）。</summary>
        public override string Snapshot()
        {
            var cfg = GetShopConfig();
            if (cfg == null) return null;
            return MiniJson.Serialize(new Dictionary<string, object>
            {
                { "infiniteStock", cfg.InfiniteStock },
            });
        }

        /// <summary>反序列化 Snapshot 字符串到 ShopConfig；空 / 解析失败一律视为"用默认配置"。</summary>
        public override void Restore(string state)
        {
            if (string.IsNullOrEmpty(state)) return;
            object root;
            try { root = MiniJson.Deserialize(state); }
            catch { return; }
            if (!(root is IDictionary<string, object> dict)) return;
            var cfg = GetShopConfig();
            if (cfg == null) return;
            if (dict.TryGetValue("infiniteStock", out var v) && v is bool b) cfg.InfiniteStock = b;
            Ctx?.Config?.MarkDirty();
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

        /// <summary>
        /// 在 NpcInfo 类型上扫候选 RefreshShop 方法。第一个匹配的视为命中并缓存。
        /// 全部缺失返回 null,调用方按 R18.8 处理。
        /// </summary>
        private string ResolveRefreshShopMethod(object npcInfo)
        {
            if (_refreshShopResolved) return _resolvedRefreshShop;
            if (npcInfo == null) return null;

            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var t = npcInfo.GetType();
            for (int i = 0; i < RefreshShopMethodCandidates.Length; i++)
            {
                string name = RefreshShopMethodCandidates[i];
                MethodInfo mi = null;
                try
                {
                    // 优先精确匹配 0 参数重载;不存在再放宽到任意签名(避免名字冲突重载)。
                    mi = t.GetMethod(name, flags, null, Type.EmptyTypes, null);
                    if (mi == null) mi = t.GetMethod(name, flags);
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResolveRefreshShop " + name, ex);
                    continue;
                }
                if (mi != null)
                {
                    _resolvedRefreshShop = name;
                    _refreshShopResolved = true;
                    return name;
                }
            }
            _refreshShopResolved = true;
            _resolvedRefreshShop = null;
            return null;
        }

        /// <summary>
        /// 在 NpcInfo 实例上按候选名解析第一个非 null 的 IDictionary 字段。
        /// 候选都缺失或类型不匹配时返回 null。
        /// </summary>
        private IDictionary ResolveShopItemDic(object npcInfo)
        {
            if (npcInfo == null || Ctx?.Bridge == null) return null;
            for (int i = 0; i < ShopItemDicFieldCandidates.Length; i++)
            {
                string name = ShopItemDicFieldCandidates[i];
                IDictionary dic;
                try { dic = Ctx.Bridge.ReadField<IDictionary>(npcInfo, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ResolveShopItemDic " + name, ex);
                    continue;
                }
                if (dic != null) return dic;
            }
            return null;
        }

        /// <summary>把 int 目标值适配回字典 value 的原类型,失败返回 null 让调用方跳过。</summary>
        private static object ConvertToOriginalType(Type targetType, int rawValue)
        {
            if (targetType == null) return null;
            if (targetType == typeof(int)) return rawValue;
            if (targetType == typeof(long)) return (long)rawValue;
            if (targetType == typeof(short)) return (short)rawValue;
            if (targetType == typeof(byte)) return (byte)rawValue;
            if (targetType == typeof(uint)) return (uint)rawValue;
            if (targetType == typeof(ulong)) return (ulong)rawValue;
            if (targetType == typeof(ushort)) return (ushort)rawValue;
            if (targetType == typeof(sbyte)) return (sbyte)rawValue;
            if (targetType == typeof(float)) return (float)rawValue;
            if (targetType == typeof(double)) return (double)rawValue;
            try { return Convert.ChangeType(rawValue, targetType); }
            catch { return null; }
        }
    }
}
