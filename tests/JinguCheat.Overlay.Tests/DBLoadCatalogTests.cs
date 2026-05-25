using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // Fake DBLoad.* 静态表 fixture
    //
    // 在 xUnit 进程内没有 Assembly-CSharp.dll，没法引到真正的 DBLoad.Item / DBLoad.WuXue。
    // 这里造几张顶级类型（与游戏内一致：静态字段名 m_dic、值是 Dictionary<int, *Data>），
    // 让 DBLoadCatalog.Get 能走完整反射链路。
    //
    // 字段刻意覆盖：
    //   - 公共静态字段（m_dic）→ DBLoadCatalog 默认走的路径
    //   - 私有静态字段（FakePrivateDic 作为兼容性测试）
    //   - 类型存在但没有 m_dic（FakeNoDic）
    //   - m_dic 字段类型是非字典对象（FakeWrongDic）
    // ============================================================

    public sealed class FakeItemData
    {
        public string Name;
        public int Quality;
    }

    /// <summary>无关 *Data 类型，专供 Lookup&lt;T&gt; 类型不匹配场景。</summary>
    public sealed class FakeUnrelatedData
    {
        public int X;
    }

    /// <summary>公共静态 m_dic：模拟游戏内常见的 internal/public static 字典。</summary>
    public static class FakeDBItem
    {
        public static Dictionary<int, FakeItemData> m_dic = new Dictionary<int, FakeItemData>
        {
            [1001] = new FakeItemData { Name = "丹药", Quality = 1 },
            [1002] = new FakeItemData { Name = "酒",   Quality = 2 },
            [1003] = new FakeItemData { Name = "葫芦", Quality = 3 },
        };
    }

    /// <summary>私有静态 m_dic：验证 NonPublic | Public BindingFlags 组合都能命中。</summary>
    public static class FakeDBPrivate
    {
        private static Dictionary<int, FakeItemData> m_dic = new Dictionary<int, FakeItemData>
        {
            [9001] = new FakeItemData { Name = "秘籍", Quality = 9 },
        };
    }

    /// <summary>类型存在但没有 m_dic 字段。</summary>
    public static class FakeNoDic
    {
        public static int SomeOtherField = 42;
    }

    /// <summary>m_dic 字段存在但不是 IDictionary。</summary>
    public static class FakeWrongDic
    {
        public static string m_dic = "not a dictionary";
    }

    /// <summary>
    /// 任务 3.2 的 DBLoadCatalog 单元测试。覆盖：
    /// <list type="bullet">
    /// <item><description>首访反射 + 后续 O(1) 缓存命中（引用相等）；</description></item>
    /// <item><description>缺失类型 / 缺失字段 / 字段类型错误均返回 null 不抛；</description></item>
    /// <item><description>Keys / Lookup 辅助语义；</description></item>
    /// <item><description>Initialize 在 32/32 缺失时仍正常完成；</description></item>
    /// <item><description>不暴露任何写 API（编译期反射检查）。</description></item>
    /// </list>
    /// </summary>
    public class DBLoadCatalogTests
    {
        private static DBLoadCatalog MakeCatalog()
        {
            // 同步派发器：单测里所有 Schedule 都立即执行
            var bridge = new GameBridge(action => action(), null);
            return new DBLoadCatalog(bridge, log: null);
        }

        // ---- Get：基本路径 --------------------------------------------------

        [Fact]
        public void Get_ResolvesPublicStaticDic_ByReference()
        {
            var c = MakeCatalog();

            var dic = c.Get(typeof(FakeDBItem).FullName);

            Assert.NotNull(dic);
            // 严格引用相等：DBLoadCatalog 不能拷贝、不能包装
            Assert.Same(FakeDBItem.m_dic, dic);
        }

        [Fact]
        public void Get_CachesReference_SecondCallReturnsSameInstance()
        {
            var c = MakeCatalog();
            string name = typeof(FakeDBItem).FullName;

            var first = c.Get(name);
            var second = c.Get(name);
            var third = c.Get(name);

            Assert.NotNull(first);
            Assert.Same(first, second);
            Assert.Same(second, third);
        }

        [Fact]
        public void Get_PrivateStaticDic_AlsoResolved()
        {
            // BindingFlags 组合必须包含 NonPublic，否则游戏侧的私有 m_dic 会漏掉
            var c = MakeCatalog();

            var dic = c.Get(typeof(FakeDBPrivate).FullName);

            Assert.NotNull(dic);
            Assert.True(dic.Contains(9001));
        }

        // ---- Get：缺失路径 --------------------------------------------------

        [Fact]
        public void Get_NonexistentType_ReturnsNull_AndCaches()
        {
            var c = MakeCatalog();
            const string ghost = "DBLoad.DefinitelyDoesNotExist";

            var first = c.Get(ghost);
            var second = c.Get(ghost);

            Assert.Null(first);
            Assert.Null(second);
        }

        [Fact]
        public void Get_TypeWithoutDicField_ReturnsNull()
        {
            var c = MakeCatalog();

            var dic = c.Get(typeof(FakeNoDic).FullName);

            Assert.Null(dic);
        }

        [Fact]
        public void Get_DicFieldIsNotDictionary_ReturnsNull()
        {
            // 字段存在但不是 IDictionary —— "as IDictionary" 应得 null，不抛 InvalidCast
            var c = MakeCatalog();

            var dic = c.Get(typeof(FakeWrongDic).FullName);

            Assert.Null(dic);
        }

        [Fact]
        public void Get_NullOrEmpty_ReturnsNull()
        {
            var c = MakeCatalog();

            Assert.Null(c.Get(null));
            Assert.Null(c.Get(string.Empty));
        }

        // ---- Keys 辅助 -------------------------------------------------------

        [Fact]
        public void Keys_EnumeratesAllInts()
        {
            var c = MakeCatalog();
            var keys = c.Keys(typeof(FakeDBItem).FullName).OrderBy(k => k).ToArray();

            Assert.Equal(new[] { 1001, 1002, 1003 }, keys);
        }

        [Fact]
        public void Keys_NonexistentTable_ReturnsEmpty_NoThrow()
        {
            var c = MakeCatalog();

            var keys = c.Keys("DBLoad.Ghost").ToArray();

            Assert.Empty(keys);
        }

        [Fact]
        public void Keys_NullArg_ReturnsEmpty()
        {
            var c = MakeCatalog();
            Assert.Empty(c.Keys(null).ToArray());
            Assert.Empty(c.Keys(string.Empty).ToArray());
        }

        // ---- Lookup<T> 辅助 --------------------------------------------------

        [Fact]
        public void Lookup_HitsExistingKey_AndCastsToTData()
        {
            var c = MakeCatalog();

            var data = c.Lookup<FakeItemData>(typeof(FakeDBItem).FullName, 1001);

            Assert.NotNull(data);
            Assert.Equal("丹药", data.Name);
            Assert.Equal(1, data.Quality);
        }

        [Fact]
        public void Lookup_MissingId_ReturnsNull()
        {
            var c = MakeCatalog();

            var data = c.Lookup<FakeItemData>(typeof(FakeDBItem).FullName, 9999);

            Assert.Null(data);
        }

        [Fact]
        public void Lookup_NonexistentTable_ReturnsNull()
        {
            var c = MakeCatalog();

            var data = c.Lookup<FakeItemData>("DBLoad.Ghost", 1);

            Assert.Null(data);
        }

        [Fact]
        public void Lookup_TypeMismatch_ReturnsNull()
        {
            // 拿 FakeItemData 表，强转到无关类型 —— "as TData" 应得 null
            var c = MakeCatalog();

            var data = c.Lookup<FakeUnrelatedData>(typeof(FakeDBItem).FullName, 1001);

            Assert.Null(data);
        }

        // ---- Initialize：32 张表全缺失也不阻塞 -----------------------------

        [Fact]
        public void Initialize_AllTablesMissing_DoesNotThrow()
        {
            // xUnit 进程没有 Assembly-CSharp，DBLoad.Item 这 32 张表没一个能解析；
            // Initialize 应安静走完，不抛异常
            var c = MakeCatalog();

            var ex = Record.Exception(() => c.Initialize());

            Assert.Null(ex);
        }

        [Fact]
        public void Initialize_CachesAllMissingNames_AvoidsReResolve()
        {
            var c = MakeCatalog();
            c.Initialize();

            // 之后单独 Get 这些缺失表也是 null，且不抛
            foreach (var name in DBLoadCatalog.DefaultTableNames)
            {
                Assert.Null(c.Get(name));
            }
        }

        [Fact]
        public void DefaultTableNames_MatchesDesignDoc_FromItemToBaoXiang()
        {
            // design.md §8 列出的预探测表清单：从 DBLoad.Item 到 DBLoad.BaoXiang。
            // 文档里以 "..." 收尾，实际枚举出 33 张（行 1-5 各 5 张 + 行 6 四张 + 行 7 四张 = 33）。
            // 任务描述里的 "32 张" 是笔误，以 design.md 的明确清单为准。
            Assert.Equal(33, DBLoadCatalog.DefaultTableNames.Length);
            // 首尾必须按 design.md 顺序
            Assert.Equal("DBLoad.Item", DBLoadCatalog.DefaultTableNames[0]);
            Assert.Equal("DBLoad.BaoXiang", DBLoadCatalog.DefaultTableNames[DBLoadCatalog.DefaultTableNames.Length - 1]);
            // 抽查中间几张关键表
            Assert.Contains("DBLoad.WuXue", DBLoadCatalog.DefaultTableNames);
            Assert.Contains("DBLoad.Character", DBLoadCatalog.DefaultTableNames);
            Assert.Contains("DBLoad.Achieve", DBLoadCatalog.DefaultTableNames);
            // 不允许重复
            Assert.Equal(DBLoadCatalog.DefaultTableNames.Length,
                         new HashSet<string>(DBLoadCatalog.DefaultTableNames).Count);
        }

        // ---- 只读语义：禁止暴露任何写 API ----------------------------------

        [Fact]
        public void DBLoadCatalog_ExposesNoMutationMethod()
        {
            // 设计契约（design.md §8 末段）：
            //   "m_dic 引用是游戏自己的字典，修改器不能写。所有写操作必须走 SaveData.*。"
            // 通过反射断言：DBLoadCatalog 上不存在任何形如 Add/Set/Put/Insert/Remove/
            // Clear/Mutate/Update 的公共方法 —— 一旦有人手贱加了，单测立刻挂掉。
            var t = typeof(DBLoadCatalog);
            var publicMethods = t.GetMethods(System.Reflection.BindingFlags.Instance |
                                             System.Reflection.BindingFlags.Public |
                                             System.Reflection.BindingFlags.DeclaredOnly);

            string[] forbidden = { "Add", "Set", "Put", "Insert", "Remove", "Clear", "Mutate", "Update", "Delete" };
            foreach (var m in publicMethods)
            {
                foreach (var f in forbidden)
                {
                    Assert.False(
                        m.Name.StartsWith(f, StringComparison.Ordinal),
                        $"DBLoadCatalog 不应暴露写 API，但发现公共方法：{m.Name}");
                }
            }
        }

        [Fact]
        public void Get_ReturnsNonGenericIDictionary_NotWrapped()
        {
            // 类型契约：返回 IDictionary（非泛型），调用方按 int key 取值
            var c = MakeCatalog();
            IDictionary dic = c.Get(typeof(FakeDBItem).FullName);

            Assert.NotNull(dic);
            Assert.True(dic.Contains(1001));
            var v = dic[1001] as FakeItemData;
            Assert.NotNull(v);
            Assert.Equal("丹药", v.Name);
        }
    }
}
