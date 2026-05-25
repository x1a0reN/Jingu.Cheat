using System;
using System.Collections;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // Fake 游戏类型 —— 让 SaveManagerWrapper 可以在 xUnit 进程内
    // 不依赖 Assembly-CSharp.dll 跑通"按类型名解析 + 单例反射 +
    // 字段读 / 写 + 方法调用"的全链路。
    //
    // 字段名一律对齐设计文档中游戏的 m_xxx 命名（m_saveData / m_hp /
    // m_itemDic / ...），这样 SaveManagerWrapper 不需要为测试加任何
    // 特殊路径 —— 只需把"类型全名"换成 fake 类型名即可。
    // ============================================================

    /// <summary>
    /// 模拟 <c>SaveManager</c> 单例。通过 <c>public static FakeSaveManager Instance</c>
    /// 暴露，与游戏内 MonoSingleton&lt;T&gt; 的 PropertyInfo 形式不同：本类用静态字段，
    /// 让 <see cref="MonoSingletonProbe"/> 走 FieldInfo 兜底分支。
    /// </summary>
    public sealed class FakeSaveManager
    {
        public static FakeSaveManager Instance;

        public FakeSaveData m_saveData;
        public FakeGlobalData m_globalData;

        public int QuickSaveCount;
        public string LastFixedName;
        public int LastFixedSlot;
        public FakeSaveEnum LastGetSavesArg;

        public void QuickSave() { QuickSaveCount++; }

        // 注意：使用游戏内的拼写错误名字 FiexedSave，验证 wrapper 的 typo fallback 路径。
        public void FiexedSave(string name, int slot)
        {
            LastFixedName = name;
            LastFixedSlot = slot;
        }

        public IList GetSaves(FakeSaveEnum saveEnum)
        {
            LastGetSavesArg = saveEnum;
            return new List<string> { "saveA", "saveB" };
        }
    }

    public sealed class FakeGlobalData
    {
        public int Token = 42;
    }

    /// <summary>
    /// 模拟 <c>SaveData</c>：覆盖全部高频字段、集合、方法。
    /// 测试通过反射拿到的字段值断言 wrapper getter / setter / Invoke 是否生效。
    /// </summary>
    public sealed class FakeSaveData
    {
        // 高频值类型
        public float m_hp = 100f;
        public float m_mp = 50f;
        public float m_jingLi = 30f;
        public int m_tiLi = 999;
        public int m_turn = 1;
        public int m_gameTime = 0;
        public int m_realTime = 0;
        public int m_leaderId = 7;

        // 高频集合
        public Dictionary<int, int> m_itemDic = new Dictionary<int, int>();
        public Dictionary<int, FakeNpcInfo> m_npcDic = new Dictionary<int, FakeNpcInfo>();
        public Dictionary<int, FakeCharacterInfo> m_characterDic = new Dictionary<int, FakeCharacterInfo>();
        public Dictionary<int, int> m_wuXueExpDic = new Dictionary<int, int>();
        public HashSet<int> m_campHash = new HashSet<int>();

        // —— 方法调用记录（方便单测断言形参传递正确）——
        public List<(int id, int delta, bool show)> ChangeItemCalls = new List<(int, int, bool)>();
        public List<(FakeRecoverType t, int p)> RecoverPercentCalls = new List<(FakeRecoverType, int)>();
        public List<(FakeEffectId id, float v, bool relative)> AddEffectValueCalls = new List<(FakeEffectId, float, bool)>();
        public List<int> EquipCalls = new List<int>();
        public List<int> UnloadCalls = new List<int>();
        public List<(int id, bool show)> ReceiveTaskCalls = new List<(int, bool)>();
        public List<(int id, bool show)> CompleteTaskCalls = new List<(int, bool)>();
        public List<(int id, bool show)> FailTaskCalls = new List<(int, bool)>();
        public List<int> OpenTreasureCalls = new List<int>();
        public List<int> AddHourCalls = new List<int>();
        public List<int> RefreshTurnCalls = new List<int>();
        public List<(int id, float hpPer, float mpPer)> SetCharacterInfoCalls = new List<(int, float, float)>();
        public List<(int npcId, int lv)> SetFriendLvCalls = new List<(int, int)>();

        public void ChangeItem(int id, int delta, bool show)
        {
            ChangeItemCalls.Add((id, delta, show));
            if (m_itemDic.TryGetValue(id, out int cur)) m_itemDic[id] = cur + delta;
            else m_itemDic[id] = delta;
        }

        public void RecoverPercent(FakeRecoverType t, int percent)
        {
            RecoverPercentCalls.Add((t, percent));
        }

        public void AddEffectValue(FakeEffectId id, float delta, bool relative)
        {
            AddEffectValueCalls.Add((id, delta, relative));
        }

        public void Equip(int id) => EquipCalls.Add(id);
        public void Unload(int id) => UnloadCalls.Add(id);
        public void ReceiveTask(int id, bool show) => ReceiveTaskCalls.Add((id, show));
        public void CompleteTask(int id, bool show) => CompleteTaskCalls.Add((id, show));
        public void FailTask(int id, bool show) => FailTaskCalls.Add((id, show));
        public void OpenTreasure(int id) => OpenTreasureCalls.Add(id);
        public void AddHour(int hours) => AddHourCalls.Add(hours);
        public void RefreshTurn(int delta) => RefreshTurnCalls.Add(delta);
        public void SetCharacterInfo(int id, float hpPer, float mpPer)
            => SetCharacterInfoCalls.Add((id, hpPer, mpPer));
        public void SetFriendLv(int npcId, int lv) => SetFriendLvCalls.Add((npcId, lv));
    }

    public sealed class FakeNpcInfo { public int FriendLv; public bool Deaded; }
    public sealed class FakeCharacterInfo { public int Hp; public int Mp; }

    public enum FakeRecoverType { Hp, Mp, JingLi }
    public enum FakeEffectId { Atk, Def, Crt, Eva, Move, Speed, HitRate, Damage, HealPer }
    public enum FakeSaveEnum { Slot1, Slot2, Slot3, AutoSave }

    // ============================================================
    // SaveManagerWrapper 单元测试
    // ============================================================

    /// <summary>
    /// 验证任务 3.1 的 SaveManagerWrapper：
    /// <list type="bullet">
    /// <item><description>IsReady / SaveDataObj / GlobalDataObj 的 null 容忍；</description></item>
    /// <item><description>高频值类型 getter / setter；</description></item>
    /// <item><description>高频集合直访（IDictionary / ICollection）；</description></item>
    /// <item><description>高频方法（含 enum 字符串化）走 SaveData 的对应方法；</description></item>
    /// <item><description>SaveManager 自身的 QuickSave / FixedSave (typo fallback) / GetSaves。</description></item>
    /// </list>
    /// </summary>
    public class SaveManagerWrapperTests
    {
        // 生产 wrapper：用 fake 类型名替换游戏类型名，scheduler 内联同步执行
        private static SaveManagerWrapper MakeWrapper(GameBridge bridge = null)
        {
            bridge ??= new GameBridge(action => action(), null);
            return new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSaveManager).FullName,
                recoverTypeName: typeof(FakeRecoverType).FullName,
                effectIdTypeName: typeof(FakeEffectId).FullName,
                saveEnumTypeName: typeof(FakeSaveEnum).FullName);
        }

        private static FakeSaveData ArmFakeSaveData()
        {
            var sd = new FakeSaveData();
            FakeSaveManager.Instance = new FakeSaveManager
            {
                m_saveData = sd,
                m_globalData = new FakeGlobalData()
            };
            return sd;
        }

        private static void DisarmFakeSaveData()
        {
            FakeSaveManager.Instance = null;
        }

        // ---- 顶层对象 / IsReady ---------------------------------------------

        [Fact]
        public void IsReady_FalseWhenSingletonNull()
        {
            FakeSaveManager.Instance = null;
            var w = MakeWrapper();

            Assert.False(w.IsReady);
            Assert.Null(w.SaveManagerObj);
            Assert.Null(w.SaveDataObj);
            Assert.Null(w.GlobalDataObj);
        }

        [Fact]
        public void IsReady_FalseWhenSaveDataNull()
        {
            FakeSaveManager.Instance = new FakeSaveManager(); // m_saveData 默认 null
            try
            {
                var w = MakeWrapper();

                Assert.False(w.IsReady);
                Assert.NotNull(w.SaveManagerObj);
                Assert.Null(w.SaveDataObj);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void IsReady_TrueWhenAllResolved()
        {
            ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();

                Assert.True(w.IsReady);
                Assert.NotNull(w.SaveDataObj);
                Assert.NotNull(w.GlobalDataObj);
            }
            finally { DisarmFakeSaveData(); }
        }

        // ---- 值类型属性 ------------------------------------------------------

        [Fact]
        public void HighFrequencyProperties_ReadAndWrite()
        {
            var sd = ArmFakeSaveData();
            try
            {
                sd.m_hp = 123f;
                sd.m_mp = 45.5f;
                sd.m_jingLi = 67f;
                sd.m_tiLi = 888;
                sd.m_turn = 12;
                sd.m_gameTime = 100;
                sd.m_realTime = 200;
                sd.m_leaderId = 9;

                var w = MakeWrapper();

                // —— getter
                Assert.Equal(123f, w.Hp);
                Assert.Equal(45.5f, w.Mp);
                Assert.Equal(67f, w.JingLi);
                Assert.Equal(888, w.TiLi);
                Assert.Equal(12, w.Turn);
                Assert.Equal(100, w.GameTime);
                Assert.Equal(200, w.RealTime);
                Assert.Equal(9, w.LeaderId);

                // —— setter
                w.Hp = 999f;
                w.Mp = 50f;
                w.JingLi = 80f;
                w.TiLi = 7777;
                w.Turn = 33;
                w.GameTime = 400;
                w.RealTime = 500;

                Assert.Equal(999f, sd.m_hp);
                Assert.Equal(50f, sd.m_mp);
                Assert.Equal(80f, sd.m_jingLi);
                Assert.Equal(7777, sd.m_tiLi);
                Assert.Equal(33, sd.m_turn);
                Assert.Equal(400, sd.m_gameTime);
                Assert.Equal(500, sd.m_realTime);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void Properties_TolerateNullSaveData()
        {
            FakeSaveManager.Instance = null;
            var w = MakeWrapper();

            // 全部 getter 均返回 default(T)，且 setter 不抛异常
            Assert.Equal(0f, w.Hp);
            Assert.Equal(0f, w.Mp);
            Assert.Equal(0, w.TiLi);
            Assert.Equal(0, w.LeaderId);
            w.Hp = 1f;
            w.TiLi = 1;
            // 没有抛异常即通过
        }

        [Fact]
        public void IntToFloatConversion_AppliedToMpSetter()
        {
            var sd = ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                // 通过非泛型路径用整数赋给 float 字段：仍应正确转换
                w.Mp = 88; // 编译期已经是 float，但走 ConvertIfNeeded 也应 ok
                Assert.Equal(88f, sd.m_mp);
            }
            finally { DisarmFakeSaveData(); }
        }

        // ---- 集合直访 --------------------------------------------------------

        [Fact]
        public void Collections_AreSameReferenceAsSaveDataFields()
        {
            var sd = ArmFakeSaveData();
            try
            {
                sd.m_itemDic[1001] = 5;
                sd.m_npcDic[1] = new FakeNpcInfo { FriendLv = 50 };
                sd.m_characterDic[2] = new FakeCharacterInfo { Hp = 70 };
                sd.m_wuXueExpDic[300] = 9999;
                sd.m_campHash.Add(1);
                sd.m_campHash.Add(2);

                var w = MakeWrapper();

                // 引用相等：wrapper 不应做拷贝
                Assert.Same(sd.m_itemDic, w.ItemDic);
                Assert.Same(sd.m_npcDic, w.NpcDic);
                Assert.Same(sd.m_characterDic, w.CharacterDic);
                Assert.Same(sd.m_wuXueExpDic, w.WuXueExpDic);
                Assert.Same(sd.m_campHash, w.CampHash);

                // 通过非泛型 IDictionary 读取
                Assert.Equal(5, w.ItemDic[1001]);
                // CampHash 暴露为 IEnumerable（HashSet<T> 不实现非泛型 ICollection），用 LINQ Count
                int campCount = 0;
                foreach (var _ in w.CampHash) campCount++;
                Assert.Equal(2, campCount);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void Collections_NullWhenSaveDataMissing()
        {
            FakeSaveManager.Instance = null;
            var w = MakeWrapper();

            Assert.Null(w.ItemDic);
            Assert.Null(w.NpcDic);
            Assert.Null(w.CharacterDic);
            Assert.Null(w.WuXueExpDic);
            Assert.Null(w.CampHash);
        }

        // ---- 高频方法 -------------------------------------------------------

        [Fact]
        public void ChangeItem_DispatchesToSaveData()
        {
            var sd = ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.ChangeItem(2001, 3, show: true);
                w.ChangeItem(2001, -1, show: false);

                Assert.Equal(2, sd.ChangeItemCalls.Count);
                Assert.Equal((2001, 3, true), sd.ChangeItemCalls[0]);
                Assert.Equal((2001, -1, false), sd.ChangeItemCalls[1]);
                Assert.Equal(2, sd.m_itemDic[2001]);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void RecoverPercent_BoxesEnumFromString()
        {
            var sd = ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.RecoverPercent("Hp", 50);
                w.RecoverPercent("mp", 30); // 大小写不敏感
                w.RecoverPercent("JingLi", 100);

                Assert.Equal(3, sd.RecoverPercentCalls.Count);
                Assert.Equal((FakeRecoverType.Hp, 50), sd.RecoverPercentCalls[0]);
                Assert.Equal((FakeRecoverType.Mp, 30), sd.RecoverPercentCalls[1]);
                Assert.Equal((FakeRecoverType.JingLi, 100), sd.RecoverPercentCalls[2]);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void RecoverPercent_UnknownEnumName_SilentlySkipped()
        {
            var sd = ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.RecoverPercent("DoesNotExist", 99);

                Assert.Empty(sd.RecoverPercentCalls);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void AddEffectValue_BoxesEffectIdEnum()
        {
            var sd = ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.AddEffectValue("Crt", 12.5f, relative: true);
                w.AddEffectValue("HealPer", 33f, relative: false);

                Assert.Equal(2, sd.AddEffectValueCalls.Count);
                Assert.Equal((FakeEffectId.Crt, 12.5f, true), sd.AddEffectValueCalls[0]);
                Assert.Equal((FakeEffectId.HealPer, 33f, false), sd.AddEffectValueCalls[1]);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void EquipUnload_DispatchesById()
        {
            var sd = ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.Equip(1);
                w.Equip(2);
                w.Unload(3);

                Assert.Equal(new[] { 1, 2 }, sd.EquipCalls);
                Assert.Equal(new[] { 3 }, sd.UnloadCalls);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void TaskMethods_DispatchWithShowFlag()
        {
            var sd = ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.ReceiveTask(100);          // 默认 show=true
                w.CompleteTask(100, false);
                w.FailTask(101);

                Assert.Equal((100, true), sd.ReceiveTaskCalls[0]);
                Assert.Equal((100, false), sd.CompleteTaskCalls[0]);
                Assert.Equal((101, true), sd.FailTaskCalls[0]);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void TimeAndTurn_AddHourRefreshTurn()
        {
            var sd = ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.OpenTreasure(7);
                w.AddHour(8);
                w.RefreshTurn(2);

                Assert.Equal(7, sd.OpenTreasureCalls[0]);
                Assert.Equal(8, sd.AddHourCalls[0]);
                Assert.Equal(2, sd.RefreshTurnCalls[0]);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void SetCharacterInfo_AndSetFriendLv_DispatchedCorrectly()
        {
            var sd = ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.SetCharacterInfo(5, 0.8f, 0.5f);
                w.SetFriendLv(5, 100);

                Assert.Equal((5, 0.8f, 0.5f), sd.SetCharacterInfoCalls[0]);
                Assert.Equal((5, 100), sd.SetFriendLvCalls[0]);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void Methods_TolerateNullSaveData()
        {
            FakeSaveManager.Instance = null;
            var w = MakeWrapper();

            // 全部方法在 SaveData 不可用时静默跳过（不抛异常）
            w.ChangeItem(1, 1, true);
            w.RecoverPercent("Hp", 50);
            w.AddEffectValue("Crt", 1f, false);
            w.Equip(1);
            w.Unload(1);
            w.ReceiveTask(1);
            w.CompleteTask(1);
            w.FailTask(1);
            w.OpenTreasure(1);
            w.AddHour(1);
            w.RefreshTurn(1);
            w.SetCharacterInfo(1, 0f, 0f);
            w.SetFriendLv(1, 1);
            w.QuickSave();
            w.FixedSave("name", 0);
            Assert.Null(w.GetSaves("Slot1"));
        }

        // ---- SaveManager 自身方法 -------------------------------------------

        [Fact]
        public void QuickSave_DispatchesOnSaveManager()
        {
            ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.QuickSave();
                w.QuickSave();

                Assert.Equal(2, FakeSaveManager.Instance.QuickSaveCount);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void FixedSave_FallsBackToTypoMethodName()
        {
            // 游戏内方法名为 FiexedSave（拼写错误），fake 也用同名
            ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                w.FixedSave("MySave", 3);

                Assert.Equal("MySave", FakeSaveManager.Instance.LastFixedName);
                Assert.Equal(3, FakeSaveManager.Instance.LastFixedSlot);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void GetSaves_ResolvesEnumAndReturnsList()
        {
            ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                IList saves = w.GetSaves("AutoSave");

                Assert.NotNull(saves);
                Assert.Equal(2, saves.Count);
                Assert.Equal("saveA", saves[0]);
                Assert.Equal(FakeSaveEnum.AutoSave, FakeSaveManager.Instance.LastGetSavesArg);
            }
            finally { DisarmFakeSaveData(); }
        }

        [Fact]
        public void GetSaves_UnknownEnumName_ReturnsNull()
        {
            ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                IList saves = w.GetSaves("Bogus");

                Assert.Null(saves);
            }
            finally { DisarmFakeSaveData(); }
        }

        // ---- 类型解析失败的鲁棒性 -----------------------------------------

        [Fact]
        public void UnresolvableSaveManagerType_AllAccessorsReturnNullOrDefault()
        {
            var bridge = new GameBridge(action => action(), null);
            // 有意指向不存在的类型名
            var w = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: "Definitely.Not.Exists.SaveManager",
                recoverTypeName: typeof(FakeRecoverType).FullName,
                effectIdTypeName: typeof(FakeEffectId).FullName,
                saveEnumTypeName: typeof(FakeSaveEnum).FullName);

            Assert.False(w.IsReady);
            Assert.Null(w.SaveManagerObj);
            Assert.Null(w.SaveDataObj);
            Assert.Null(w.ItemDic);
            Assert.Equal(0f, w.Hp);
            Assert.Equal(0, w.LeaderId);
            // 不抛异常
            w.Hp = 1f;
            w.QuickSave();
            w.FixedSave("a", 0);
            Assert.Null(w.GetSaves("Slot1"));
        }

        [Fact]
        public void SaveManagerObj_IsCachedAcrossCalls()
        {
            ArmFakeSaveData();
            try
            {
                var w = MakeWrapper();
                object first = w.SaveManagerObj;
                object second = w.SaveManagerObj;

                Assert.Same(first, second);
                Assert.Same(FakeSaveManager.Instance, first);
            }
            finally { DisarmFakeSaveData(); }
        }
    }
}
