using System.Globalization;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// <c>DBLoad.Item</c> 表中单条记录的搜索快照。详见 design.md §M4 Inventory_Module。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 设计意图：把 <c>ItemData</c> 中"用得上的检索字段"抽成一个值半不可变快照，
    /// 让 <see cref="DBLoadCatalog.BuildItemSearchIndex"/> 在游戏侧静态表稳定后一次性构建，
    /// 后续 IPC 层 <c>search</c> 路径可以直接对内存中的 <see cref="System.Collections.Generic.IReadOnlyList{T}"/>
    /// 做 <see cref="string.Contains(string)"/> 线性扫描（4 位数级数据量、单次 &lt; 5ms，参见 R5.1 / R5.7）。
    /// </para>
    /// <para>
    /// <b>不可变</b>：所有属性 init-only，构造期一次性确定，后续 InventoryModule 共享同一份引用。
    /// 这样既避免外部误改，也方便后续若搬到 read-only 多线程场景使用。
    /// </para>
    /// <para>
    /// <b>大小写折叠在构造期完成</b>：把 <see cref="LowerName"/> 预先算好，
    /// 让搜索热路径只剩"用户输入小写化 + Contains"两步，不需要每条记录再算一次 ToLower。
    /// 使用 <see cref="CultureInfo.InvariantCulture"/> 而非当前线程文化，避免 Turkish-i 等本地化坑。
    /// </para>
    /// <para>
    /// <b>Type / Type2 用 int 表示</b>：游戏内这两个字段是 <c>ItemType</c> / <c>ItemType2</c> 枚举，
    /// 但 IPC 层最终也是数值化下发给 Web UI；
    /// <see cref="GameBridge.ReadField{T}"/> 通过 <see cref="GameBridge.ConvertIfNeeded"/> 自动把
    /// 枚举值转成 int，调用方无需在乎源字段是 enum 还是 int。
    /// </para>
    /// </remarks>
    public sealed class ItemSearchEntry
    {
        /// <summary>物品 ID（<c>DBLoad.Item.Dic</c> 的 key）。</summary>
        public int Id { get; }

        /// <summary>原始显示名（来自 <c>ItemData.m_name</c>）。游戏未填名时回退到空串。</summary>
        public string Name { get; }

        /// <summary>预先小写化的名字，用于不区分大小写的 <see cref="string.Contains(string)"/> 模糊搜索。</summary>
        public string LowerName { get; }

        /// <summary>品质（来自 <c>ItemData.m_quality</c>，游戏内是 0..N 的整数）。</summary>
        public int Quality { get; }

        /// <summary>主类型（来自 <c>ItemData.m_type</c>，游戏内为 <c>ItemType</c> 枚举的底层 int）。</summary>
        public int Type { get; }

        /// <summary>子类型（来自 <c>ItemData.m_type2</c>，游戏内为 <c>ItemType2</c> 枚举的底层 int）。</summary>
        public int Type2 { get; }

        /// <summary>原始描述（来自 <c>ItemData.m_description</c>）。游戏未填时回退到空串。</summary>
        public string Description { get; }

        /// <summary>
        /// 构造一条搜索快照。
        /// <paramref name="name"/> / <paramref name="description"/> 允许 null —— 内部统一回退到
        /// <see cref="string.Empty"/>，<see cref="LowerName"/> 同步派生避免下游再做 null 检查。
        /// </summary>
        public ItemSearchEntry(int id, string name, int quality, int type, int type2, string description)
        {
            Id = id;
            Name = name ?? string.Empty;
            // ToLowerInvariant 在 .NET Framework 4.7.2 也可用；统一文化避免 i18n 折叠歧义
            LowerName = Name.ToLowerInvariant();
            Quality = quality;
            Type = type;
            Type2 = type2;
            Description = description ?? string.Empty;
        }
    }
}
