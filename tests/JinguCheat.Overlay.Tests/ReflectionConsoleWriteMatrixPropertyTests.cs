using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;
using JinguCheat.Overlay.Cheat.Modules;
using Xunit;

// 命名空间 GameBridge 与类型 GameBridge 同名,用别名避免 CS0426
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    // =========================================================================
    // 反射控制台写入类型转换矩阵的属性测试
    //   tasks.md 9.6 / Property 13 / design.md §M20 写入矩阵 / R20.3
    //
    // 矩阵以 ReflectionConsoleModule.ConvertForWrite 的<b>实现语义</b>为准。
    // 与 design.md 写入矩阵表一致:
    //
    //   | 目标类型 (T)        | 输入                                          | 期望      |
    //   |---------------------|-----------------------------------------------|-----------|
    //   | Int32/Int64         | long / int / double / 数字字符串 / bool       | 成功      |
    //   | Int32/Int64         | null / 非数字字符串                            | BAD_REQUEST |
    //   | Single/Double       | (同 Int32/Int64)                              | (同上)    |
    //   | Boolean             | bool / long / int / double / "true"/"false"   | 成功      |
    //   | Boolean             | "1"/"0"/1/0                                   | 成功      |
    //   | Boolean             | 任意其他字符串 ("yes"/"no" 等) / null         | BAD_REQUEST |
    //   | Enum                | 成员名 (任意大小写)                           | 成功      |
    //   | Enum                | 不存在的成员名 / null / 空                    | BAD_REQUEST |
    //   | String              | string / null                                  | 成功      |
    //   | String              | long / bool / double                          | BAD_REQUEST |
    //   | 自定义对象类型      | 任意                                           | UNSUPPORTED_TYPE |
    //
    // 注:任务说明里写"Int32 + bool → BAD_REQUEST"与 design.md 矩阵中
    // "Int32/Int64/Single/Double → Convert.ChangeType"以及实际代码 (Convert.ChangeType
    // 对 IConvertible 的 bool 会产出 1/0) 不一致,这里以 design.md 与实现为准。
    //
    // 设计要点:
    //   1) 用 FakeWriteTargetHost(顶层 fake 类型)做反射目标,Instance 是 public static
    //      字段,字段集合覆盖六种基础类型 + 一种自定义对象引用。
    //   2) 与 ReflectionConsoleModuleTests 同模式,fixture 内建一份共享段 + 临时配置文件,
    //      让 BuildModule 能拼出完整 CheatContext。
    //   3) 因属性测试串行执行,fixture ctor 创建 module 一次,每次 [Property] 调用内
    //      在 lambda 头重置 FakeWriteTargetHost.Instance,保证用例隔离。
    //   4) 每条 [Property] 至少 100 轮(MaxTest = 100~200),按目标类型拆分多个 Property
    //      方法以减少 FsCheck shrink 复杂度。
    //
    // **Validates: Requirements 20.3**
    // =========================================================================

    /// <summary>fake 目标类型:覆盖完整写入转换矩阵的全部目标字段。</summary>
    public sealed class FakeWriteTargetHost
    {
        /// <summary>静态实例:作为路径首段(<c>...FakeWriteTargetHost.Instance.M_*</c>)。</summary>
        public static FakeWriteTargetHost Instance = new FakeWriteTargetHost();

        public int M_Int32;
        public long M_Int64;
        public float M_Single;
        public double M_Double;
        public bool M_Bool;
        public FakeWriteEnum M_Enum;
        public string M_String;

        /// <summary>自定义对象引用:写入路径终点为 FakeWriteTargetHost 类型 → UNSUPPORTED_TYPE。</summary>
        public FakeWriteTargetHost M_Self;

        /// <summary>用例间复位,保证测试隔离。</summary>
        public static void Reset() { Instance = new FakeWriteTargetHost(); }
    }

    /// <summary>fake 枚举:用于 Enum 路径的写入测试。</summary>
    public enum FakeWriteEnum { Alpha, Beta, Gamma }

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class ReflectionConsoleWriteMatrixPropertyTests : IDisposable
    {
        // ---- 共享 ring 段 + tmp config(参照 ReflectionConsoleModuleTests)-----

        private const long EventRingOffset = 0;
        private const uint EventCapacity = 32 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;
        private readonly string _tmpConfigPath;

        private readonly ReflectionConsoleModule _module;

        // 路径模板:<full-name>.Instance.<field>
        private static readonly string HostPrefix =
            typeof(FakeWriteTargetHost).FullName + ".Instance.";

        public ReflectionConsoleWriteMatrixPropertyTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpConfigPath = Path.Combine(
                Path.GetTempPath(),
                "JinguCheatTest_RCWM_" + Guid.NewGuid().ToString("N") + ".json");

            FakeWriteTargetHost.Reset();
            _module = BuildModule();
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tmpConfigPath)) File.Delete(_tmpConfigPath); } catch { /* ignore */ }
        }

        private ReflectionConsoleModule BuildModule()
        {
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(bridge);
            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            config.Load();
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("ReflectionConsoleWriteMatrixPropertyTests");
            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            var module = new ReflectionConsoleModule();
            module.OnRegister(ctx);
            return module;
        }

        /// <summary>调一次 write op 并返回响应。在调用前会复位 fake host,避免脏状态影响。</summary>
        private CheatResponse Write(string fieldName, object rawValue)
        {
            FakeWriteTargetHost.Reset();
            return _module.Handle(new CheatRequest(
                "reflection-console", "write",
                new Dictionary<string, object>
                {
                    { "path", HostPrefix + fieldName },
                    { "value", rawValue },
                }, 1));
        }

        // ============================================================
        // Numeric (Int32/Int64/Single/Double): 合法输入
        //   long / int / double / bool / 数字字符串 → Convert.ChangeType 成功
        // ============================================================

        [Property(MaxTest = 200, Arbitrary = new[] { typeof(NumericLegalArbitrary) })]
        public Property Int32_LegalInputs_Succeed(NumericLegalInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null) return true;
                var resp = Write("M_Int32", input.Raw);
                if (!resp.IsOk) return false;
                // 写入后断言字段值与 Convert.ChangeType 的"标准答案"一致
                int expected = Convert.ToInt32(input.Raw, CultureInfo.InvariantCulture);
                return FakeWriteTargetHost.Instance.M_Int32 == expected;
            }).Invoke()
              .Label("Property 13: Int32 合法输入应成功且数值一致");
        }

        [Property(MaxTest = 200, Arbitrary = new[] { typeof(NumericLegalArbitrary) })]
        public Property Int64_LegalInputs_Succeed(NumericLegalInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null) return true;
                var resp = Write("M_Int64", input.Raw);
                if (!resp.IsOk) return false;
                long expected = Convert.ToInt64(input.Raw, CultureInfo.InvariantCulture);
                return FakeWriteTargetHost.Instance.M_Int64 == expected;
            }).Invoke()
              .Label("Property 13: Int64 合法输入应成功且数值一致");
        }

        [Property(MaxTest = 200, Arbitrary = new[] { typeof(FloatingLegalArbitrary) })]
        public Property Single_LegalInputs_Succeed(FloatingLegalInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null) return true;
                var resp = Write("M_Single", input.Raw);
                if (!resp.IsOk) return false;
                float expected = Convert.ToSingle(input.Raw, CultureInfo.InvariantCulture);
                float actual = FakeWriteTargetHost.Instance.M_Single;
                // 严格相等(同一 Convert.ChangeType 路径,二进制位级一致)
                return actual.Equals(expected);
            }).Invoke()
              .Label("Property 13: Single 合法输入应成功且数值一致");
        }

        [Property(MaxTest = 200, Arbitrary = new[] { typeof(FloatingLegalArbitrary) })]
        public Property Double_LegalInputs_Succeed(FloatingLegalInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null) return true;
                var resp = Write("M_Double", input.Raw);
                if (!resp.IsOk) return false;
                double expected = Convert.ToDouble(input.Raw, CultureInfo.InvariantCulture);
                double actual = FakeWriteTargetHost.Instance.M_Double;
                return actual.Equals(expected);
            }).Invoke()
              .Label("Property 13: Double 合法输入应成功且数值一致");
        }

        // ============================================================
        // Numeric: 非法输入 → BAD_REQUEST
        //   null / 非数字字符串(纯字母 / 含特殊符号)
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(NonNumericStringArbitrary) })]
        public Property Int32_NonNumericString_RejectsAsBadRequest(string raw)
        {
            return new Func<bool>(() =>
            {
                if (raw == null) return true; // null 由专门的 _NullInput 测试覆盖
                var resp = Write("M_Int32", raw);
                return !resp.IsOk
                    && string.Equals(resp.ErrorCode, CheatIpcServer.ErrorBadRequest, StringComparison.Ordinal);
            }).Invoke()
              .Label("Property 13: Int32 非数字字符串应返回 BAD_REQUEST");
        }

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(NonNumericStringArbitrary) })]
        public Property Int64_NonNumericString_RejectsAsBadRequest(string raw)
        {
            return new Func<bool>(() =>
            {
                if (raw == null) return true;
                var resp = Write("M_Int64", raw);
                return !resp.IsOk
                    && string.Equals(resp.ErrorCode, CheatIpcServer.ErrorBadRequest, StringComparison.Ordinal);
            }).Invoke()
              .Label("Property 13: Int64 非数字字符串应返回 BAD_REQUEST");
        }

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(NonNumericStringArbitrary) })]
        public Property Single_NonNumericString_RejectsAsBadRequest(string raw)
        {
            return new Func<bool>(() =>
            {
                if (raw == null) return true;
                var resp = Write("M_Single", raw);
                return !resp.IsOk
                    && string.Equals(resp.ErrorCode, CheatIpcServer.ErrorBadRequest, StringComparison.Ordinal);
            }).Invoke()
              .Label("Property 13: Single 非数字字符串应返回 BAD_REQUEST");
        }

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(NonNumericStringArbitrary) })]
        public Property Double_NonNumericString_RejectsAsBadRequest(string raw)
        {
            return new Func<bool>(() =>
            {
                if (raw == null) return true;
                var resp = Write("M_Double", raw);
                return !resp.IsOk
                    && string.Equals(resp.ErrorCode, CheatIpcServer.ErrorBadRequest, StringComparison.Ordinal);
            }).Invoke()
              .Label("Property 13: Double 非数字字符串应返回 BAD_REQUEST");
        }

        [Fact]
        public void Numeric_NullInput_RejectsAsBadRequest()
        {
            // null 不需要随机化,examples 即可
            foreach (var field in new[] { "M_Int32", "M_Int64", "M_Single", "M_Double" })
            {
                var resp = Write(field, null);
                Assert.False(resp.IsOk, $"{field} + null 应被拒绝");
                Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            }
        }

        // ============================================================
        // Boolean: 合法输入 → 成功
        //   bool / long / int / double / "true" / "false" / "1" / "0"
        // ============================================================

        [Property(MaxTest = 200, Arbitrary = new[] { typeof(BoolLegalArbitrary) })]
        public Property Boolean_LegalInputs_Succeed(BoolLegalInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null) return true;
                var resp = Write("M_Bool", input.Raw);
                if (!resp.IsOk) return false;
                return FakeWriteTargetHost.Instance.M_Bool == input.Expected;
            }).Invoke()
              .Label("Property 13: Boolean 合法输入应成功且值一致");
        }

        // ============================================================
        // Boolean: 非法输入 → BAD_REQUEST
        //   非 "true"/"false"/"1"/"0" 的随机字符串 / null
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(InvalidBoolStringArbitrary) })]
        public Property Boolean_InvalidString_RejectsAsBadRequest(string raw)
        {
            return new Func<bool>(() =>
            {
                if (raw == null) return true;
                var resp = Write("M_Bool", raw);
                return !resp.IsOk
                    && string.Equals(resp.ErrorCode, CheatIpcServer.ErrorBadRequest, StringComparison.Ordinal);
            }).Invoke()
              .Label("Property 13: Boolean 非合法字符串应返回 BAD_REQUEST");
        }

        [Fact]
        public void Boolean_NullInput_RejectsAsBadRequest()
        {
            // ConvertForWrite Boolean 分支: null 不命中任何 if,fall-through 到底部错误
            // (代码里 raw=null 时 rawText=null,if(raw is bool) 等全部不命中 → 返回 BAD_REQUEST)
            var resp = Write("M_Bool", null);
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // Enum: 合法成员名(忽略大小写)→ 成功
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(EnumMemberCaseArbitrary) })]
        public Property Enum_MemberName_AnyCase_Succeed(EnumMemberInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null) return true;
                var resp = Write("M_Enum", input.Raw);
                if (!resp.IsOk) return false;
                return FakeWriteTargetHost.Instance.M_Enum == input.Expected;
            }).Invoke()
              .Label("Property 13: Enum 任意大小写成员名应成功");
        }

        // ============================================================
        // Enum: 非法成员名 / 空 / null → BAD_REQUEST
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(NonEnumMemberStringArbitrary) })]
        public Property Enum_UnknownMember_RejectsAsBadRequest(string raw)
        {
            return new Func<bool>(() =>
            {
                if (raw == null) return true;
                var resp = Write("M_Enum", raw);
                return !resp.IsOk
                    && string.Equals(resp.ErrorCode, CheatIpcServer.ErrorBadRequest, StringComparison.Ordinal);
            }).Invoke()
              .Label("Property 13: Enum 不存在的成员名应返回 BAD_REQUEST");
        }

        [Fact]
        public void Enum_NullOrEmpty_RejectsAsBadRequest()
        {
            // 空字符串 / null 都按"成员名为空"拒绝
            foreach (object raw in new object[] { null, "" })
            {
                var resp = Write("M_Enum", raw);
                Assert.False(resp.IsOk);
                Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            }
        }

        // ============================================================
        // String: 合法输入(string / null)→ 成功
        // ============================================================

        [Property(MaxTest = 200, Arbitrary = new[] { typeof(ArbitraryStringArbitrary) })]
        public Property String_StringInput_Succeeds(string raw)
        {
            return new Func<bool>(() =>
            {
                var resp = Write("M_String", raw);
                if (!resp.IsOk) return false;
                // null 透传, 非 null 原样写入
                return string.Equals(FakeWriteTargetHost.Instance.M_String, raw, StringComparison.Ordinal);
            }).Invoke()
              .Label("Property 13: String 合法输入(string / null)应成功");
        }

        // ============================================================
        // String: 非 string 输入(long / bool / double)→ BAD_REQUEST
        // ============================================================

        [Property(MaxTest = 200, Arbitrary = new[] { typeof(NonStringPrimitiveArbitrary) })]
        public Property String_NonStringPrimitive_RejectsAsBadRequest(NonStringPrimitiveInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null || input.Raw == null) return true;
                var resp = Write("M_String", input.Raw);
                return !resp.IsOk
                    && string.Equals(resp.ErrorCode, CheatIpcServer.ErrorBadRequest, StringComparison.Ordinal);
            }).Invoke()
              .Label("Property 13: String 非 string 输入应返回 BAD_REQUEST");
        }

        // ============================================================
        // 自定义对象类型 → UNSUPPORTED_TYPE
        // ============================================================

        [Property(MaxTest = 100, Arbitrary = new[] { typeof(AnyValueArbitrary) })]
        public Property CustomType_AnyInput_ReturnsUnsupportedType(AnyValueInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null) return true;
                var resp = Write("M_Self", input.Raw);
                return !resp.IsOk
                    && string.Equals(resp.ErrorCode, CheatIpcServer.ErrorUnsupportedType, StringComparison.Ordinal);
            }).Invoke()
              .Label("Property 13: 自定义对象类型应返回 UNSUPPORTED_TYPE");
        }
    }

    // =========================================================================
    // 输入数据模型
    // =========================================================================

    public sealed class NumericLegalInput
    {
        public object Raw { get; set; }
        public override string ToString() => "Numeric[" + (Raw?.GetType().Name ?? "null") + "=" + Raw + "]";
    }

    public sealed class FloatingLegalInput
    {
        public object Raw { get; set; }
        public override string ToString() => "Floating[" + (Raw?.GetType().Name ?? "null") + "=" + Raw + "]";
    }

    public sealed class BoolLegalInput
    {
        public object Raw { get; set; }
        public bool Expected { get; set; }
        public override string ToString() => "Bool[" + (Raw?.GetType().Name ?? "null") + "=" + Raw + " → " + Expected + "]";
    }

    public sealed class EnumMemberInput
    {
        public string Raw { get; set; }
        public FakeWriteEnum Expected { get; set; }
        public override string ToString() => "Enum[" + Raw + " → " + Expected + "]";
    }

    public sealed class NonStringPrimitiveInput
    {
        public object Raw { get; set; }
        public override string ToString() => "NonString[" + (Raw?.GetType().Name ?? "null") + "=" + Raw + "]";
    }

    public sealed class AnyValueInput
    {
        public object Raw { get; set; }
        public override string ToString() => "Any[" + (Raw?.GetType().Name ?? "null") + "=" + Raw + "]";
    }

    // =========================================================================
    // FsCheck Arbitrary 生成器
    // =========================================================================

    /// <summary>
    /// 数值合法输入:long / int / double / bool / 数字字符串 — Convert.ChangeType 全部成功。
    /// 数值范围避开极端值,确保 long↔int↔float↔double 互转不丢精度,以便等值断言通过。
    /// </summary>
    public class NumericLegalArbitrary
    {
        public static Arbitrary<NumericLegalInput> Inputs()
        {
            // 控制范围在 int 安全区,这样 Convert 到 int/long/single/double 都不溢出
            var smallInt = Gen.Choose(-100000, 100000);

            var asLong = from i in smallInt select (object)(long)i;
            var asInt = from i in smallInt select (object)i;
            var asDouble = from i in smallInt select (object)((double)i);
            var asBool = Gen.Elements<object>(true, false);
            var asNumStr = from i in smallInt select (object)i.ToString(CultureInfo.InvariantCulture);

            var combined = Gen.OneOf(asLong, asInt, asDouble, asBool, asNumStr);
            return Arb.From(from raw in combined select new NumericLegalInput { Raw = raw });
        }
    }

    /// <summary>
    /// 浮点合法输入:与 NumericLegal 相同来源 + 浮点字符串。
    /// 用同一份生成器即可,Convert.ChangeType(int → float) 不会丢精度(int → single 在 -16M..16M 内严格)。
    /// </summary>
    public class FloatingLegalArbitrary
    {
        public static Arbitrary<FloatingLegalInput> Inputs()
        {
            var smallInt = Gen.Choose(-100000, 100000);

            var asLong = from i in smallInt select (object)(long)i;
            var asInt = from i in smallInt select (object)i;
            var asDouble = from i in smallInt select (object)((double)i);
            var asBool = Gen.Elements<object>(true, false);
            var asNumStr = from i in smallInt select (object)i.ToString(CultureInfo.InvariantCulture);

            var combined = Gen.OneOf(asLong, asInt, asDouble, asBool, asNumStr);
            return Arb.From(from raw in combined select new FloatingLegalInput { Raw = raw });
        }
    }

    /// <summary>
    /// 非数字字符串(肯定让 Convert.ChangeType 抛 FormatException 的字面)。
    /// 用 "__bogus_" 前缀 + 字母确保不会被解读为数字。
    /// </summary>
    public class NonNumericStringArbitrary
    {
        private static readonly char[] Letters =
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz".ToCharArray();

        public static Arbitrary<string> Strings()
        {
            var seg = from n in Gen.Choose(3, 12)
                      from cs in Gen.ArrayOf(n, Gen.Elements(Letters))
                      select new string(cs);
            return Arb.From(from s in seg select "abc_" + s);
        }
    }

    /// <summary>
    /// Boolean 合法输入:bool / 数值类(long/int/double)/ "true" / "false" / "1" / "0"。
    /// </summary>
    public class BoolLegalArbitrary
    {
        public static Arbitrary<BoolLegalInput> Inputs()
        {
            // 1) bool 直传
            var boolDirect = from b in Gen.Elements(true, false)
                             select new BoolLegalInput { Raw = (object)b, Expected = b };

            // 2) long / int:0 → false,非 0 → true
            var longGen = from l in Gen.Choose(-100, 100)
                          select new BoolLegalInput { Raw = (object)(long)l, Expected = l != 0 };
            var intGen = from i in Gen.Choose(-100, 100)
                         select new BoolLegalInput { Raw = (object)i, Expected = i != 0 };

            // 3) double:|d| > epsilon → true
            var doubleGen = from i in Gen.Choose(-100, 100)
                            select new BoolLegalInput { Raw = (object)(double)i, Expected = i != 0 };

            // 4) "true" / "false" / "1" / "0"(允许大小写变体)
            var strGen = Gen.Elements(
                new BoolLegalInput { Raw = "true", Expected = true },
                new BoolLegalInput { Raw = "True", Expected = true },
                new BoolLegalInput { Raw = "TRUE", Expected = true },
                new BoolLegalInput { Raw = "false", Expected = false },
                new BoolLegalInput { Raw = "False", Expected = false },
                new BoolLegalInput { Raw = "FALSE", Expected = false },
                new BoolLegalInput { Raw = "1", Expected = true },
                new BoolLegalInput { Raw = "0", Expected = false });

            return Arb.From(Gen.OneOf(boolDirect, longGen, intGen, doubleGen, strGen));
        }
    }

    /// <summary>
    /// Boolean 非法字符串:任意不是 "true"/"false"/"1"/"0"(大小写无关)的串。
    /// </summary>
    public class InvalidBoolStringArbitrary
    {
        private static readonly char[] Letters =
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz".ToCharArray();

        public static Arbitrary<string> Strings()
        {
            var seg = from n in Gen.Choose(2, 10)
                      from cs in Gen.ArrayOf(n, Gen.Elements(Letters))
                      select new string(cs);
            // 加 "yes_" 前缀确保不会撞上 true / false / 1 / 0(任意大小写)
            return Arb.From(from s in seg select "yes_" + s);
        }
    }

    /// <summary>
    /// Enum 合法成员名:三个成员之一,大小写随机化。
    /// </summary>
    public class EnumMemberCaseArbitrary
    {
        public static Arbitrary<EnumMemberInput> Inputs()
        {
            var members = new (string name, FakeWriteEnum value)[]
            {
                ("Alpha", FakeWriteEnum.Alpha),
                ("Beta", FakeWriteEnum.Beta),
                ("Gamma", FakeWriteEnum.Gamma),
            };

            var nameGen = Gen.Elements(members);
            var caseGen = Gen.Elements<Func<string, string>>(
                s => s,
                s => s.ToUpperInvariant(),
                s => s.ToLowerInvariant(),
                s => MixCase(s));

            var gen = from m in nameGen
                      from f in caseGen
                      select new EnumMemberInput { Raw = f(m.name), Expected = m.value };
            return Arb.From(gen);
        }

        private static string MixCase(string s)
        {
            var arr = s.ToCharArray();
            for (int i = 0; i < arr.Length; i++)
            {
                arr[i] = (i % 2 == 0) ? char.ToUpperInvariant(arr[i]) : char.ToLowerInvariant(arr[i]);
            }
            return new string(arr);
        }
    }

    /// <summary>
    /// Enum 非法成员名:任意不在 Alpha/Beta/Gamma(忽略大小写)的字符串。
    /// 用 "__bogus_" 前缀避免撞上合法成员。
    /// </summary>
    public class NonEnumMemberStringArbitrary
    {
        private static readonly char[] Letters =
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz".ToCharArray();

        public static Arbitrary<string> Strings()
        {
            var seg = from n in Gen.Choose(3, 12)
                      from cs in Gen.ArrayOf(n, Gen.Elements(Letters))
                      select new string(cs);
            return Arb.From(from s in seg select "__bogus_" + s);
        }
    }

    /// <summary>
    /// 任意字符串(含 null 和空):用于 String 合法输入测试。
    /// </summary>
    public class ArbitraryStringArbitrary
    {
        public static Arbitrary<string> Strings()
        {
            // FsCheck 默认 string 生成器即可:涵盖 null / 空 / 各种 ASCII / Unicode
            return Arb.Default.String();
        }
    }

    /// <summary>
    /// 非 string 的基础类型输入:long / bool / double / int — String 路径必失败。
    /// </summary>
    public class NonStringPrimitiveArbitrary
    {
        public static Arbitrary<NonStringPrimitiveInput> Inputs()
        {
            var asLong = from i in Gen.Choose(-100000, 100000) select (object)(long)i;
            var asInt = from i in Gen.Choose(-100000, 100000) select (object)i;
            var asDouble = from i in Gen.Choose(-100000, 100000) select (object)((double)i);
            var asBool = Gen.Elements<object>(true, false);

            var combined = Gen.OneOf(asLong, asInt, asDouble, asBool);
            return Arb.From(from raw in combined select new NonStringPrimitiveInput { Raw = raw });
        }
    }

    /// <summary>
    /// 任意基础类型输入(包含 string 字面):用于自定义对象类型路径(M_Self),
    /// 任何 raw 值都应在转换层被识别为 UNSUPPORTED_TYPE。
    /// </summary>
    public class AnyValueArbitrary
    {
        private static readonly char[] Letters =
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789".ToCharArray();

        public static Arbitrary<AnyValueInput> Inputs()
        {
            var asLong = from i in Gen.Choose(-100000, 100000) select (object)(long)i;
            var asDouble = from i in Gen.Choose(-100000, 100000) select (object)((double)i);
            var asBool = Gen.Elements<object>(true, false);
            var asStr = from n in Gen.Choose(0, 10)
                        from cs in Gen.ArrayOf(n, Gen.Elements(Letters))
                        select (object)new string(cs);

            var combined = Gen.OneOf(asLong, asDouble, asBool, asStr);
            return Arb.From(from raw in combined select new AnyValueInput { Raw = raw });
        }
    }
}
