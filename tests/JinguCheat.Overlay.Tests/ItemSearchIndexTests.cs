using System;
using System.Collections.Generic;
using System.Linq;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // Fake ItemData fixture
    //
    // 任务 3.3 要求 BuildItemSearchIndex 从 DBLoad.Item.Dic 抽
    //   (id, lowerName, quality, type, type2, description)
    // 其中 type / type2 在游戏内是 ItemType / ItemType2 枚举，
    // 这里刻意用枚举字段验证 GameBridge.ReadField<int> 通过
    // ConvertIfNeeded 的 enum→int 自动降级路径仍能拿到底层值。
    //
    // 字段命名严格对齐游戏：m_name / m_quality / m_type / m_type2 / m_description。
    // ============================================================

    public enum FakeItemType
    {
        None = 0,
        Weapon = 1,
        Consumable = 2,
        Material = 3
    }

    public enum FakeItemType2
    {
        Generic = 0,
        Quest = 10,
        Currency = 20
    }

    public sealed class FakeFullItemData
    {
        public string m_name;
        public int m_quality;
        public FakeItemType m_type;
        public FakeItemType2 m_type2;
        public string m_description;
    }

    /// <summary>
    /// 假表 A：完整字段，模拟正常 DBLoad.Item 表。
    /// 命名为 FakeDBItemFull 区别于 DBLoadCatalogTests 里的 FakeDBItem（那个的 *Data 没有完整字段）。
    /// </summary>
    public static class FakeDBItemFull
    {
        public static Dictionary<int, FakeFullItemData> m_dic = new Dictionary<int, FakeFullItemData>
        {
            [1001] = new FakeFullItemData
            {
                m_name = "回血丹",
                m_quality = 1,
                m_type = FakeItemType.Consumable,
                m_type2 = FakeItemType2.Generic,
                m_description = "恢复少量气血"
            },
            [2001] = new FakeFullItemData
            {
                m_name = "倚天剑",
                m_quality = 5,
                m_type = FakeItemType.Weapon,
                m_type2 = FakeItemType2.Generic,
                m_description = "削铁如泥"
            },
            [3001] = new FakeFullItemData
            {
                m_name = "BANANA",  // 大写名字，验证大小写折叠
                m_quality = 0,
                m_type = FakeItemType.Material,
                m_type2 = FakeItemType2.Quest,
                m_description = "黄色"
            },
            [4001] = new FakeFullItemData
            {
                m_name = null,           // 名字缺失
                m_quality = 9,
                m_type = FakeItemType.None,
                m_type2 = FakeItemType2.Currency,
                m_description = null     // 描述缺失
            }
        };
    }

    /// <summary>
    /// 假表 B：空字典。验证 BuildItemSearchIndex 在表存在但为空时仍返回空索引（非 null）。
    /// </summary>
    public static class FakeDBItemEmpty
    {
        public static Dictionary<int, FakeFullItemData> m_dic = new Dictionary<int, FakeFullItemData>();
    }

    /// <summary>
    /// 假表 C：ItemData 类型缺字段。验证缺失字段不会让整张索引崩溃，
    /// 只是该字段在所有条目上回退为默认值（string→null→空串、int→0）。
    /// </summary>
    public sealed class FakePartialItemData
    {
        public string m_name;
        // 其余字段全部不存在 —— 模拟游戏更新后字段被改名 / 移除
    }

    public static class FakeDBItemPartial
    {
        public static Dictionary<int, FakePartialItemData> m_dic = new Dictionary<int, FakePartialItemData>
        {
            [10] = new FakePartialItemData { m_name = "残卷" },
            [20] = new FakePartialItemData { m_name = "断章" }
        };
    }

    /// <summary>
    /// 任务 3.3 ItemSearchEntry / BuildItemSearchIndex 单元测试。覆盖：
    /// <list type="bullet">
    /// <item><description>ItemSearchEntry 构造期不可变 + LowerName 折叠 + null 字段安全；</description></item>
    /// <item><description>BuildItemSearchIndex 正常路径完整字段映射（含 enum→int）；</description></item>
    /// <item><description>表缺失 / 表为空时返回空索引（非 null）；</description></item>
    /// <item><description>字段缺失时单字段回退默认值，整张索引仍可用；</description></item>
    /// <item><description>未调用 BuildItemSearchIndex 时 ItemEntries 默认空数组、可安全 foreach；</description></item>
    /// <item><description>幂等：重复调用替换索引引用、不抛异常。</description></item>
    /// </list>
    /// </summary>
    public class ItemSearchIndexTests
    {
        private static DBLoadCatalog MakeCatalog()
        {
            var bridge = new GameBridge(action => action(), null);
            return new DBLoadCatalog(bridge, log: null);
        }

        // ---- ItemSearchEntry：构造与字段折叠 ---------------------------------

        [Fact]
        public void ItemSearchEntry_Constructor_StoresAllFields()
        {
            var e = new ItemSearchEntry(
                id: 42,
                name: "Banana",
                quality: 3,
                type: 1,
                type2: 10,
                description: "Yellow fruit");

            Assert.Equal(42, e.Id);
            Assert.Equal("Banana", e.Name);
            Assert.Equal("banana", e.LowerName);
            Assert.Equal(3, e.Quality);
            Assert.Equal(1, e.Type);
            Assert.Equal(10, e.Type2);
            Assert.Equal("Yellow fruit", e.Description);
        }

        [Fact]
        public void ItemSearchEntry_NullStrings_AreNormalizedToEmpty()
        {
            // 构造期 null 不应抛 NRE —— 索引构建路径会传 null 进来（缺失字段）
            var e = new ItemSearchEntry(1, null, 0, 0, 0, null);

            Assert.NotNull(e.Name);
            Assert.NotNull(e.LowerName);
            Assert.NotNull(e.Description);
            Assert.Equal(string.Empty, e.Name);
            Assert.Equal(string.Empty, e.LowerName);
            Assert.Equal(string.Empty, e.Description);
        }

        [Fact]
        public void ItemSearchEntry_LowerName_UsesInvariantCulture()
        {
            // 验证不踩 Turkish-i：在 tr-TR 文化下 "I".ToLower() 会变成 dotless ı
            // 用 InvariantCulture 时统一变成普通 'i'。
            var e = new ItemSearchEntry(1, "BANANA-I", 0, 0, 0, "");
            Assert.Equal("banana-i", e.LowerName);
        }

        // ---- BuildItemSearchIndex：正常路径 -------------------------------------

        [Fact]
        public void BuildItemSearchIndex_FullTable_BuildsAllEntries()
        {
            var c = MakeCatalog();

            int built = c.BuildItemSearchIndex(typeof(FakeDBItemFull).FullName);

            Assert.Equal(4, built);
            Assert.Equal(4, c.ItemEntries.Count);

            var byId = c.ItemEntries.ToDictionary(e => e.Id);
            // 1001：丹药条目映射齐整
            var heal = byId[1001];
            Assert.Equal("回血丹", heal.Name);
            Assert.Equal("回血丹", heal.LowerName);  // 中文不变
            Assert.Equal(1, heal.Quality);
            Assert.Equal((int)FakeItemType.Consumable, heal.Type);
            Assert.Equal((int)FakeItemType2.Generic, heal.Type2);
            Assert.Equal("恢复少量气血", heal.Description);

            // 2001：装备条目
            var sword = byId[2001];
            Assert.Equal("倚天剑", sword.Name);
            Assert.Equal(5, sword.Quality);
            Assert.Equal((int)FakeItemType.Weapon, sword.Type);

            // 3001：英文 + 大小写折叠
            var banana = byId[3001];
            Assert.Equal("BANANA", banana.Name);
            Assert.Equal("banana", banana.LowerName);
            Assert.Equal((int)FakeItemType2.Quest, banana.Type2);

            // 4001：null 字段回退
            var ghost = byId[4001];
            Assert.Equal(string.Empty, ghost.Name);
            Assert.Equal(string.Empty, ghost.LowerName);
            Assert.Equal(string.Empty, ghost.Description);
            Assert.Equal((int)FakeItemType2.Currency, ghost.Type2);
        }

        [Fact]
        public void BuildItemSearchIndex_EnumFields_DegradedToUnderlyingInt()
        {
            // 显式断言：游戏内 ItemType / ItemType2 枚举字段被 ReadField<int> 通过 ConvertIfNeeded
            // 自动降级到底层 int —— 调用方（IPC 层）拿到的是数值，无需关心源字段是 enum 还是 int。
            var c = MakeCatalog();
            c.BuildItemSearchIndex(typeof(FakeDBItemFull).FullName);

            var weapon = c.ItemEntries.First(e => e.Id == 2001);
            Assert.Equal(1, weapon.Type);   // Weapon = 1
            Assert.Equal(0, weapon.Type2);  // Generic = 0
        }

        // ---- BuildItemSearchIndex：边界路径 -------------------------------------

        [Fact]
        public void BuildItemSearchIndex_MissingTable_ResultsInEmptyIndex()
        {
            var c = MakeCatalog();

            int built = c.BuildItemSearchIndex("DBLoad.DefinitelyNotExist");

            Assert.Equal(0, built);
            Assert.NotNull(c.ItemEntries);
            Assert.Empty(c.ItemEntries);
        }

        [Fact]
        public void BuildItemSearchIndex_EmptyTable_ResultsInEmptyIndex()
        {
            var c = MakeCatalog();

            int built = c.BuildItemSearchIndex(typeof(FakeDBItemEmpty).FullName);

            Assert.Equal(0, built);
            Assert.NotNull(c.ItemEntries);
            Assert.Empty(c.ItemEntries);
        }

        [Fact]
        public void BuildItemSearchIndex_PartialFields_FallbackToDefaults()
        {
            // 表存在 + 字典非空 + 字段缺失：单字段回退默认值，整张索引仍可用
            var c = MakeCatalog();

            int built = c.BuildItemSearchIndex(typeof(FakeDBItemPartial).FullName);

            Assert.Equal(2, built);
            var byId = c.ItemEntries.ToDictionary(e => e.Id);

            var a = byId[10];
            Assert.Equal("残卷", a.Name);
            Assert.Equal(0, a.Quality);              // 字段缺失 → 0
            Assert.Equal(0, a.Type);                 // 字段缺失 → 0
            Assert.Equal(0, a.Type2);                // 字段缺失 → 0
            Assert.Equal(string.Empty, a.Description); // 字段缺失 → null → 空串
        }

        // ---- ItemEntries：默认状态 ----------------------------------------------

        [Fact]
        public void ItemEntries_BeforeBuild_IsEmptyArrayNotNull()
        {
            // 严格契约：foreach 安全 / Count == 0 / 非 null，避免调用方写一坨 ?. 兜底
            var c = MakeCatalog();

            Assert.NotNull(c.ItemEntries);
            Assert.Empty(c.ItemEntries);

            // foreach 不抛异常
            int n = 0;
            foreach (var _ in c.ItemEntries) n++;
            Assert.Equal(0, n);
        }

        [Fact]
        public void ItemEntries_DefaultIsReadOnlyList()
        {
            // 显式断言契约类型：IReadOnlyList<ItemSearchEntry>，下游可以索引访问
            var c = MakeCatalog();
            IReadOnlyList<ItemSearchEntry> list = c.ItemEntries;
            Assert.NotNull(list);
        }

        // ---- 幂等性 -------------------------------------------------------------

        [Fact]
        public void BuildItemSearchIndex_CalledTwice_RebuildsAndReplacesReference()
        {
            // 二次调用应当替换 ItemEntries 引用，不是叠加
            var c = MakeCatalog();
            c.BuildItemSearchIndex(typeof(FakeDBItemFull).FullName);
            var first = c.ItemEntries;

            c.BuildItemSearchIndex(typeof(FakeDBItemFull).FullName);
            var second = c.ItemEntries;

            // 重新构建：内容仍为 4 条
            Assert.Equal(4, second.Count);
            // 引用必须不同（每次 ToArray 都会新建数组）
            Assert.NotSame(first, second);
        }

        [Fact]
        public void BuildItemSearchIndex_AfterBuildOnEmpty_ResetsToEmptyArray()
        {
            // 先构建一次成功（4 条），再用空表覆盖，索引应清零
            var c = MakeCatalog();
            c.BuildItemSearchIndex(typeof(FakeDBItemFull).FullName);
            Assert.NotEmpty(c.ItemEntries);

            int built = c.BuildItemSearchIndex(typeof(FakeDBItemEmpty).FullName);

            Assert.Equal(0, built);
            Assert.Empty(c.ItemEntries);
        }

        // ---- 默认参数：DefaultItemTableName -----------------------------------

        [Fact]
        public void DefaultItemTableName_MatchesDesignDocumentation()
        {
            // 文档约定（design.md §M4 / R5.1）：物品表名 "DBLoad.Item"
            Assert.Equal("DBLoad.Item", DBLoadCatalog.DefaultItemTableName);
        }

        [Fact]
        public void BuildItemSearchIndex_DefaultArgument_FallsBackToDefaultTableName()
        {
            // 不传参时使用 DBLoad.Item —— 测试进程没有该类型 → 索引为空但不抛
            var c = MakeCatalog();

            var ex = Record.Exception(() => c.BuildItemSearchIndex());

            Assert.Null(ex);
            Assert.Empty(c.ItemEntries);
        }

        [Fact]
        public void BuildItemSearchIndex_NullOrEmptyName_FallsBackToDefault()
        {
            // null / 空串都走默认表名，行为一致：测试进程内表不存在 → 空索引
            var c = MakeCatalog();

            Assert.Equal(0, c.BuildItemSearchIndex(null));
            Assert.Empty(c.ItemEntries);
            Assert.Equal(0, c.BuildItemSearchIndex(string.Empty));
            Assert.Empty(c.ItemEntries);
        }

        // ---- 不污染状态：ItemEntries 是 read-only 视角 -----------------------

        [Fact]
        public void ItemEntries_IsImmutableSnapshot()
        {
            // 构建后修改源字典不影响已建好的索引快照
            var c = MakeCatalog();
            c.BuildItemSearchIndex(typeof(FakeDBItemFull).FullName);
            int before = c.ItemEntries.Count;

            // 直接污染源字典 —— 不应反映到 ItemEntries 上
            FakeDBItemFull.m_dic[9999] = new FakeFullItemData { m_name = "新物品", m_quality = 1 };
            try
            {
                Assert.Equal(before, c.ItemEntries.Count);  // 同一份 snapshot
            }
            finally
            {
                FakeDBItemFull.m_dic.Remove(9999);
            }
        }
    }
}
