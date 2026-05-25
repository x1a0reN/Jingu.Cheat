using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// <c>DBLoad.*</c> 静态表只读快照。详见 design.md §8 DBLoad_Catalog。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 游戏内 50+ 张 <c>DBLoad.*</c> 静态表本质是 <c>Dictionary&lt;int, *Data&gt;</c>，
    /// Web_UI 频繁查询全量做下拉、关键字搜索、出处反查；每次 IPC 都重新走反射会爆。
    /// 本类在首次访问某张表时反射读出静态字段 <c>m_dic</c> 的引用，缓存于
    /// <see cref="_tables"/>，后续查询 O(1) 返回该引用。
    /// </para>
    /// <para>
    /// <b>只读语义</b>：本类<b>不暴露任何写 API</b>。游戏侧的 <c>m_dic</c> 是静态字段，
    /// 修改器一旦 <c>Add</c>/<c>Remove</c> 就会污染游戏静态表直到下次重启。所有写操作必须走
    /// <see cref="SaveManagerWrapper"/>（落到 <c>SaveData.*</c> 集合）。本类返回的是非泛型
    /// <see cref="IDictionary"/>，调用方只应当对其执行 <see cref="IDictionary.Contains"/> /
    /// indexer get / <see cref="IDictionary.Keys"/> 等读操作。
    /// </para>
    /// <para>
    /// <b>缺失容忍</b>：表类型解析失败 / <c>m_dic</c> 字段不存在 / 字段值非 <see cref="IDictionary"/>
    /// 任一情况下 <see cref="Get"/> 都返回 null，并把"已尝试过且失败"写入缓存避免重复反射。
    /// 调用方按 R2.9 / R3.8 等"不可用时静默"约束自行短路。
    /// </para>
    /// <para>
    /// <b>线程模型</b>：与 <see cref="ReflectionCache"/> 一致——读 <see cref="Dictionary{TKey, TValue}"/>
    /// 在 .NET Framework 4.7.2 单写多读不抛 + 写路径加 <see cref="_sync"/> 锁的最终一致策略。
    /// 极少数场景读到 stale miss 会再走一次反射，无副作用。
    /// </para>
    /// </remarks>
    public sealed partial class DBLoadCatalog
    {
        // ---- 32 张固化预探测表（design.md §8）------------------------------

        /// <summary>
        /// 启动时 <see cref="Initialize"/> 预探测的固化表清单。缺失项写日志但不阻塞，
        /// 各模块在用到时仍走 <see cref="Get"/> 的常规路径。
        /// </summary>
        public static readonly string[] DefaultTableNames = new[]
        {
            // 行 1
            "DBLoad.Item", "DBLoad.Equip", "DBLoad.WuXue", "DBLoad.Skill", "DBLoad.Passive",
            // 行 2
            "DBLoad.DanFang", "DBLoad.DaZao", "DBLoad.Recipe", "DBLoad.Buff", "DBLoad.Task",
            // 行 3
            "DBLoad.Dialog", "DBLoad.WanderDialog", "DBLoad.Book", "DBLoad.Achieve", "DBLoad.Guide",
            // 行 4
            "DBLoad.Prop", "DBLoad.Mat", "DBLoad.Fish", "DBLoad.Hunt", "DBLoad.Animal",
            // 行 5
            "DBLoad.AnimalFood", "DBLoad.Npc", "DBLoad.Monster", "DBLoad.Character", "DBLoad.Scene",
            // 行 6
            "DBLoad.Reward", "DBLoad.PointAttribute", "DBLoad.PointLv", "DBLoad.GanWu",
            // 行 7
            "DBLoad.GiftType", "DBLoad.GiftId", "DBLoad.Level", "DBLoad.BaoXiang"
        };

        /// <summary>静态表的字段名约定。</summary>
        public const string DicFieldName = "m_dic";

        // ---- 依赖与缓存 ------------------------------------------------------

        private readonly GameBridge _b;
        private readonly Bootstrap.TaggedLogger _log;

        /// <summary>
        /// tableName → m_dic 引用。命中时直接返回；
        /// 显式存入 <c>null</c> 表示"已确认缺失"，下次 <see cref="Get"/> O(1) 返回 null。
        /// </summary>
        private readonly Dictionary<string, IDictionary> _tables =
            new Dictionary<string, IDictionary>(StringComparer.Ordinal);

        private readonly object _sync = new object();

        // ---- 构造 ------------------------------------------------------------

        /// <summary>
        /// 构造只读快照。<paramref name="bridge"/> 提供 <see cref="ReflectionCache"/>
        /// 句柄；<paramref name="log"/> 用于在 <see cref="Initialize"/> 阶段记录命中/缺失情况。
        /// </summary>
        public DBLoadCatalog(GameBridge bridge, Bootstrap.TaggedLogger log = null)
        {
            _b = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _log = log;
        }

        // ---- 预探测 ----------------------------------------------------------

        /// <summary>
        /// 启动时一次性预探测 32 张固化表（<see cref="DefaultTableNames"/>）。
        /// 命中写 Info 日志，缺失写 Info 日志但<b>不</b>阻塞——许多表可能因游戏版本差异不存在，
        /// 单表缺失对修改器整体可用性无影响（参见 R24.1 兼容性自检方案）。
        /// </summary>
        /// <remarks>
        /// 探测命中数与缺失数会汇总成一条 Info 日志，便于排错时一眼定位"这张表也没有？"。
        /// 个别缺失表的名字直接列在缓存的 <see cref="_tables"/> 中（值为 null），
        /// 后续被实际查询时不再二次反射。
        /// </remarks>
        public void Initialize()
        {
            int hit = 0;
            int miss = 0;
            for (int i = 0; i < DefaultTableNames.Length; i++)
            {
                var name = DefaultTableNames[i];
                var dic = Get(name);
                if (dic != null)
                {
                    hit++;
                }
                else
                {
                    miss++;
                    _log?.Info("[DBLoadCatalog] 预探测缺失：" + name);
                }
            }
            _log?.Info(string.Format(
                "[DBLoadCatalog] 预探测完成：命中 {0}/{1}，缺失 {2}",
                hit, DefaultTableNames.Length, miss));
        }

        // ---- 查询 API（仅读，无写）------------------------------------------

        /// <summary>
        /// 返回静态表的 <c>m_dic</c> 引用。首次访问反射解析并缓存；
        /// 表类型 / 字段缺失时返回 null 并把缺失写入缓存。
        /// </summary>
        /// <param name="tableName">完整类型全名，如 <c>"DBLoad.Item"</c> / <c>"DBLoad.WuXue"</c>。</param>
        /// <returns>
        /// 该表的 <see cref="IDictionary"/> 引用；缺失时返回 null。
        /// <b>注意：返回值是游戏静态字段持有的字典引用，调用方禁止写入</b>。
        /// </returns>
        public IDictionary Get(string tableName)
        {
            if (string.IsNullOrEmpty(tableName)) return null;

            // 1) 缓存命中（含已确认缺失的 null）-> O(1) 返回
            lock (_sync)
            {
                if (_tables.TryGetValue(tableName, out var cached)) return cached;
            }

            // 2) 反射解析（在锁外，避免阻塞读路径）
            IDictionary dic = ResolveStaticDic(tableName);

            // 3) 写缓存（即使为 null 也写，避免重复反射）
            lock (_sync)
            {
                _tables[tableName] = dic;
            }
            return dic;
        }

        /// <summary>
        /// 枚举表内所有 <c>int</c> key。表缺失时返回空序列，不抛异常。
        /// </summary>
        /// <remarks>
        /// 返回的 key 序列与游戏侧字典枚举顺序一致；调用方不应假设有序。
        /// 单次调用按字典 <see cref="IDictionary.Keys"/> 枚举一次，长度为 4 位数级别，
        /// 实测 5ms 以内（参见设计文档 §8 关于 ItemSearchEntry 的吞吐说明）。
        /// </remarks>
        public IEnumerable<int> Keys(string tableName)
        {
            var d = Get(tableName);
            if (d == null) yield break;
            foreach (var k in d.Keys)
            {
                if (k is int i) yield return i;
            }
        }

        /// <summary>
        /// 按 id 查表并把结果转为 <typeparamref name="TData"/>。
        /// 表 / id 缺失或类型不匹配时返回 null。
        /// </summary>
        /// <typeparam name="TData">游戏内的 *Data 类型，如 <c>ItemData</c> / <c>WuXueData</c>。</typeparam>
        public TData Lookup<TData>(string tableName, int id) where TData : class
        {
            var d = Get(tableName);
            if (d == null) return null;
            if (!d.Contains(id)) return null;
            return d[id] as TData;
        }

        // ---- 内部反射 --------------------------------------------------------

        /// <summary>
        /// 反射读取静态 <c>m_dic</c> 字段；任一步骤失败均返回 null（不抛异常）。
        /// </summary>
        private IDictionary ResolveStaticDic(string tableName)
        {
            Type t;
            try
            {
                t = _b.Cache.ResolveType(tableName);
            }
            catch (Exception ex)
            {
                _log?.Exception("[DBLoadCatalog] ResolveType 异常 " + tableName, ex);
                return null;
            }
            if (t == null) return null;

            FieldInfo fi;
            try
            {
                fi = t.GetField(
                    DicFieldName,
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            }
            catch (Exception ex)
            {
                _log?.Exception("[DBLoadCatalog] GetField m_dic 异常 " + tableName, ex);
                return null;
            }
            if (fi == null) return null;

            object raw;
            try
            {
                raw = fi.GetValue(null);
            }
            catch (Exception ex)
            {
                _log?.Exception("[DBLoadCatalog] FieldInfo.GetValue 异常 " + tableName, ex);
                return null;
            }
            return raw as IDictionary;
        }
    }
}
