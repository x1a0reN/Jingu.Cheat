using System;
using System.Collections;
using System.Collections.Generic;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// <see cref="DBLoadCatalog"/> 的 ItemSearch 索引部分。详见 design.md §M4 Inventory_Module。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 任务 3.3 的"前置准备"：在 <see cref="DBLoadCatalog"/> 上提供
    /// <see cref="BuildItemSearchIndex"/> + <see cref="ItemEntries"/>，让 InventoryModule 在
    /// <c>OnRegisterCore</c> 时一次性构建 <c>List&lt;ItemSearchEntry&gt;</c>，后续 <c>search</c>
    /// IPC 直接走内存中的 read-only 列表，避免每次 IPC 都重走反射 + 全表枚举（R5.1 / R5.7）。
    /// </para>
    /// <para>
    /// <b>语义</b>：构建是<b>显式触发</b>的——本类不在 <see cref="DBLoadCatalog.Initialize"/> 阶段
    /// 自动构建，因为 Inventory 模块可能在游戏更新后字段名漂移而被禁用，没必要为不会用的人付代价。
    /// 在 <see cref="ItemEntries"/> 被首次访问、且尚未构建时，返回空列表（不阻塞、不抛异常）。
    /// </para>
    /// <para>
    /// <b>幂等</b>：重复调用 <see cref="BuildItemSearchIndex"/> 会重新读取 <c>m_dic</c> 当前快照
    /// 并整体替换 <see cref="ItemEntries"/> 引用，旧引用自然失活。这样在游戏从 Menu 切到 Field
    /// 之后再次进入 Field 也能拿到最新表。
    /// </para>
    /// <para>
    /// <b>线程安全</b>：写 <see cref="_itemEntries"/> 字段使用 <see cref="System.Threading.Volatile.Write{T}"/>
    /// 配合读端 <see cref="System.Threading.Volatile.Read{T}"/>，
    /// 因为本属性可能在 IPC 线程读 / 主线程构建（虽然实际只会在 OnRegisterCore 调一次，但留好后路）。
    /// </para>
    /// </remarks>
    public sealed partial class DBLoadCatalog
    {
        // ---- ItemSearch 索引 ------------------------------------------------

        /// <summary>
        /// <see cref="DBLoadCatalog.BuildItemSearchIndex"/> 默认探测的物品表全名。
        /// 抽成常量是为了让单元测试可以用同名 fake 类型覆盖反射链路（也允许覆写传入）。
        /// </summary>
        public const string DefaultItemTableName = "DBLoad.Item";

        /// <summary>
        /// <c>ItemData</c> 上需要被抽出来的字段名清单。如果游戏更新改名了，
        /// 单测能够明确地通过缺失项 = 默认值 兜底，避免整张索引整体崩溃。
        /// </summary>
        private const string FieldName = "m_name";
        private const string FieldQuality = "m_quality";
        private const string FieldType = "m_type";
        private const string FieldType2 = "m_type2";
        private const string FieldDescription = "m_description";

        /// <summary>
        /// 当前索引快照。<see cref="BuildItemSearchIndex"/> 调用前为空数组（非 null），
        /// 遵循"集合属性永不为 null"约定，调用方可以裸 foreach。
        /// </summary>
        private IReadOnlyList<ItemSearchEntry> _itemEntries = Array.Empty<ItemSearchEntry>();

        /// <summary>
        /// 物品搜索索引的只读快照。InventoryModule 通过本属性进行模糊搜索 / 过滤，
        /// 不可写、不可拓展（详见类级注释）。从未调用过 <see cref="BuildItemSearchIndex"/>
        /// 时返回 <see cref="Array.Empty{T}"/>，保证 foreach 安全。
        /// </summary>
        public IReadOnlyList<ItemSearchEntry> ItemEntries
        {
            get { return System.Threading.Volatile.Read(ref _itemEntries); }
        }

        /// <summary>
        /// 遍历 <c>DBLoad.Item.Dic</c> 抽 <c>(id, lowerName, quality, type, type2, description)</c> 元组，
        /// 构建 <see cref="ItemEntries"/> 索引。详见 design.md §M4 与 R5.1 / R5.7。
        /// </summary>
        /// <param name="itemTableName">
        /// 物品表的完整类型名。生产环境固定使用 <see cref="DefaultItemTableName"/>；
        /// 留可选参数是为了让单元测试可以指向 fake 类型（fake 类型放在测试程序集，无法用 <c>"DBLoad.Item"</c> 这个名字）。
        /// 传 null / 空时回退到默认值。
        /// </param>
        /// <returns>
        /// 构建后的条目数。表缺失 / 字典为空时返回 0，
        /// 此时 <see cref="ItemEntries"/> 也会被替换为 <see cref="Array.Empty{T}"/>。
        /// </returns>
        /// <remarks>
        /// <para>
        /// <b>容错</b>：表类型缺失、字段缺失、单条数据反射失败任一情况下都不会抛异常 —— 缺失字段在
        /// 该条目上回退为 <c>null</c> / 0，整张索引继续构建。这与 design.md §M7 / R18.8 的"字段名漂移
        /// 兜底"规则一致：单点失效不影响其他记录的可用性，模块自身可在 <c>OnEnter</c> 时按
        /// <see cref="ItemEntries"/> 是否为空做更宏观的禁用决策。
        /// </para>
        /// <para>
        /// <b>不污染缓存</b>：单条目的字段反射通过 <see cref="GameBridge.ReadField{T}"/> 走的是
        /// <see cref="ReflectionCache.ResolveField"/>。同一类型的同名字段在第一条目反射成功后会被缓存，
        /// 后续条目命中 O(1)。
        /// </para>
        /// </remarks>
        public int BuildItemSearchIndex(string itemTableName = null)
        {
            string tableName = string.IsNullOrEmpty(itemTableName) ? DefaultItemTableName : itemTableName;

            IDictionary dic = Get(tableName);
            if (dic == null || dic.Count == 0)
            {
                System.Threading.Volatile.Write(ref _itemEntries, Array.Empty<ItemSearchEntry>());
                _log?.Info(string.Format(
                    "[DBLoadCatalog] BuildItemSearchIndex: 表 {0} 不存在或为空，索引清空",
                    tableName));
                return 0;
            }

            var list = new List<ItemSearchEntry>(dic.Count);
            int reflectionFailures = 0;

            foreach (DictionaryEntry kv in dic)
            {
                if (!(kv.Key is int id)) continue;
                object data = kv.Value;
                if (data == null) continue;

                ItemSearchEntry entry;
                try
                {
                    entry = new ItemSearchEntry(
                        id: id,
                        name: _b.ReadField<string>(data, FieldName),
                        quality: _b.ReadField<int>(data, FieldQuality),
                        type: _b.ReadField<int>(data, FieldType),
                        type2: _b.ReadField<int>(data, FieldType2),
                        description: _b.ReadField<string>(data, FieldDescription));
                }
                catch (Exception ex)
                {
                    // ReadField 内部已经吞了所有反射 / 类型转换异常返回 default(T)，
                    // 走到这里只能是构造期突发的 OOM 或类似严重情况。记一下日志、跳过该条。
                    reflectionFailures++;
                    _log?.Exception("[DBLoadCatalog] BuildItemSearchIndex: 构造条目异常 id=" + id, ex);
                    continue;
                }
                list.Add(entry);
            }

            // 用 ToArray 而不是 AsReadOnly：
            //   1) Array 是 IReadOnlyList<T>，foreach / for 都最快；
            //   2) 不持有底层 List 的额外容量，省点常驻内存。
            var snapshot = list.ToArray();
            System.Threading.Volatile.Write(ref _itemEntries, snapshot);

            _log?.Info(string.Format(
                "[DBLoadCatalog] BuildItemSearchIndex: 构建 {0} 条物品索引（来源 {1}，跳过异常 {2}）",
                snapshot.Length, tableName, reflectionFailures));
            return snapshot.Length;
        }
    }
}
