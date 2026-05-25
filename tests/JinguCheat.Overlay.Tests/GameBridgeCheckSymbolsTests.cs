using System;
using System.Linq;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // 反射目标 fixture：覆盖任务 2.4 的四种符号语法。
    // 与 ReflectionCacheOuter 区分开命名，避免方法/字段名互相干扰。
    // ============================================================

    /// <summary>
    /// CheckSymbols 测试目标。命名空间 = JinguCheat.Overlay.Tests，
    /// 嵌套类型 <see cref="Probe"/> 借此覆盖 "Type" 形式与"Type.field"形式中
    /// last-dot 误把命名空间末段当 field 拆分的回退场景。
    /// </summary>
    public class CheckSymbolsFixture
    {
        public int Hp = 1;
        public string Title = "x";

#pragma warning disable CS0414
        private float _mp = 0.5f;
#pragma warning restore CS0414

        public static int StaticCounter = 0;

        // 多重载，覆盖按 arity 与按精确签名两条路径
        public int Recover(int percent) => percent;
        public int Recover(int percent, bool show) => show ? percent : 0;
        public string Recover() => "noop";

        // 仅一种 arity 的方法：用于校验"按 arity 唯一命中"
        public void Reset(int seed) { Hp = seed; }

        public class Probe
        {
            public int Inner = 7;
        }
    }

    public class GameBridgeCheckSymbolsTests
    {
        // 内联 scheduler：本测试不触发任何写操作，仅用兼容签名
        private static GameBridge MakeBridge() => new GameBridge(action => action(), null);

        private static string FxName => typeof(CheckSymbolsFixture).FullName;

        // ---- 基础协议 ------------------------------------------------------

        [Fact]
        public void NullSymbols_ReturnsEmptyReport()
        {
            var br = MakeBridge();

            var report = br.CheckSymbols("mod", null);

            Assert.Equal("mod", report.ModuleId);
            Assert.Equal(0, report.Total);
            Assert.Equal(0, report.Available);
            Assert.Empty(report.Missing);
            Assert.Equal(1.0, report.Rate);
        }

        [Fact]
        public void NullModuleId_Throws()
        {
            var br = MakeBridge();
            Assert.Throws<ArgumentNullException>(() => br.CheckSymbols(null, new[] { FxName }));
        }

        // ---- 形式 1：Type --------------------------------------------------

        [Fact]
        public void Form1_TypeOnly_Hit()
        {
            var br = MakeBridge();

            var report = br.CheckSymbols("mod", new[] { FxName });

            Assert.Equal(1, report.Total);
            Assert.Equal(1, report.Available);
            Assert.Empty(report.Missing);
        }

        [Fact]
        public void Form1_TypeOnly_NestedType_HitViaFallback()
        {
            // 通过 last-dot → '+' 的 ReflectionCache fallback 命中嵌套类
            var br = MakeBridge();
            string nested = FxName + ".Probe";

            var report = br.CheckSymbols("mod", new[] { nested });

            Assert.Equal(1, report.Available);
            Assert.Empty(report.Missing);
        }

        [Fact]
        public void Form1_TypeOnly_Miss_AddedToMissing()
        {
            var br = MakeBridge();
            const string ghost = "Definitely.Not.Real.GhostType";

            var report = br.CheckSymbols("mod", new[] { ghost });

            Assert.Equal(0, report.Available);
            Assert.Single(report.Missing);
            Assert.Equal(ghost, report.Missing[0]);
        }

        // ---- 形式 2：Type.field --------------------------------------------

        [Fact]
        public void Form2_TypeField_PublicHit()
        {
            var br = MakeBridge();

            var report = br.CheckSymbols("mod", new[] { FxName + ".Hp" });

            Assert.Equal(1, report.Available);
            Assert.Empty(report.Missing);
        }

        [Fact]
        public void Form2_TypeField_PrivateHit()
        {
            var br = MakeBridge();

            var report = br.CheckSymbols("mod", new[] { FxName + "._mp" });

            Assert.Equal(1, report.Available);
        }

        [Fact]
        public void Form2_TypeField_StaticHit()
        {
            var br = MakeBridge();

            var report = br.CheckSymbols("mod", new[] { FxName + ".StaticCounter" });

            Assert.Equal(1, report.Available);
        }

        [Fact]
        public void Form2_TypeField_NestedTypeAsOwner_Hit()
        {
            // owner 是嵌套类型 CheckSymbolsFixture.Probe；field = Inner
            var br = MakeBridge();
            string symbol = FxName + ".Probe.Inner";

            var report = br.CheckSymbols("mod", new[] { symbol });

            Assert.Equal(1, report.Available);
        }

        [Fact]
        public void Form2_TypeField_FieldMissing_AddedToMissing()
        {
            var br = MakeBridge();
            string symbol = FxName + ".NoSuchField";

            var report = br.CheckSymbols("mod", new[] { symbol });

            Assert.Equal(0, report.Available);
            Assert.Equal(symbol, report.Missing.Single());
        }

        // ---- 形式 3：Type.method(arity) ------------------------------------

        [Fact]
        public void Form3_MethodArity_HitWithCorrectCount()
        {
            var br = MakeBridge();

            var report = br.CheckSymbols("mod", new[] { FxName + ".Recover(2)" });

            Assert.Equal(1, report.Available);
            Assert.Empty(report.Missing);
        }

        [Fact]
        public void Form3_MethodArity_HitWithSingleOverloadCount()
        {
            // Recover() 是无参重载，arity = 0
            var br = MakeBridge();

            var report = br.CheckSymbols("mod", new[] { FxName + ".Recover(0)" });

            Assert.Equal(1, report.Available);
        }

        [Fact]
        public void Form3_MethodArity_NonMatchingArity_AddedToMissing()
        {
            var br = MakeBridge();
            string symbol = FxName + ".Recover(7)";

            var report = br.CheckSymbols("mod", new[] { symbol });

            Assert.Equal(symbol, report.Missing.Single());
        }

        [Fact]
        public void Form3_MethodArity_TypeMissing_AddedToMissing()
        {
            var br = MakeBridge();
            string symbol = "Ghost.Type.Foo(0)";

            var report = br.CheckSymbols("mod", new[] { symbol });

            Assert.Equal(symbol, report.Missing.Single());
        }

        // ---- 形式 4：Type.method(T1,T2,...) --------------------------------

        [Fact]
        public void Form4_MethodSignature_PrimitiveAliases_Hit()
        {
            var br = MakeBridge();
            string symbol = FxName + ".Recover(int,bool)";

            var report = br.CheckSymbols("mod", new[] { symbol });

            Assert.Equal(1, report.Available);
        }

        [Fact]
        public void Form4_MethodSignature_FullTypeNames_Hit()
        {
            var br = MakeBridge();
            string symbol = FxName + ".Recover(System.Int32,System.Boolean)";

            var report = br.CheckSymbols("mod", new[] { symbol });

            Assert.Equal(1, report.Available);
        }

        [Fact]
        public void Form4_MethodSignature_WithSpaces_Trimmed()
        {
            var br = MakeBridge();
            string symbol = FxName + ".Recover( int , bool )";

            var report = br.CheckSymbols("mod", new[] { symbol });

            Assert.Equal(1, report.Available);
        }

        [Fact]
        public void Form4_MethodSignature_MismatchSignature_AddedToMissing()
        {
            var br = MakeBridge();
            string symbol = FxName + ".Recover(string,string)";

            var report = br.CheckSymbols("mod", new[] { symbol });

            Assert.Equal(symbol, report.Missing.Single());
        }

        [Fact]
        public void Form4_MethodSignature_UnknownParamType_AddedToMissing()
        {
            var br = MakeBridge();
            string symbol = FxName + ".Recover(int,Ghost.Type)";

            var report = br.CheckSymbols("mod", new[] { symbol });

            Assert.Equal(symbol, report.Missing.Single());
        }

        // ---- 综合：混合命中率 ---------------------------------------------

        [Fact]
        public void Mixed_PartialHit_RateMatchesAvailableOverTotal()
        {
            var br = MakeBridge();
            var symbols = new[]
            {
                FxName,                                // 命中（Type）
                FxName + ".Hp",                        // 命中（Field）
                FxName + ".Recover(2)",                // 命中（MethodArity）
                FxName + ".Recover(int,bool)",         // 命中（MethodSignature）
                FxName + ".Ghost",                     // 缺失
                "Some.Bogus.Type.Foo(0)",              // 缺失
            };

            var report = br.CheckSymbols("mod", symbols);

            Assert.Equal(6, report.Total);
            Assert.Equal(4, report.Available);
            Assert.Equal(2, report.Missing.Count);
            Assert.Contains(FxName + ".Ghost", report.Missing);
            Assert.Contains("Some.Bogus.Type.Foo(0)", report.Missing);
            Assert.InRange(report.Rate, 4.0 / 6.0 - 1e-9, 4.0 / 6.0 + 1e-9);
        }

        // ---- 缺失符号原样写入 _knownMissing 短路 ---------------------------

        [Fact]
        public void MissingSymbol_OriginalStringMarkedUnavailableInCache()
        {
            var br = MakeBridge();
            string symbol = FxName + ".Recover(string,string)"; // 形式 4，签名不匹配

            br.CheckSymbols("mod", new[] { symbol });

            // 第二次 CheckSymbols 应当通过短路立即返回缺失，无需再走 ResolveMethod
            Assert.False(br.Cache.IsAvailable(symbol));

            var second = br.CheckSymbols("mod", new[] { symbol });
            Assert.Equal(symbol, second.Missing.Single());
        }

        // ---- 非法语法直接计入 missing -------------------------------------

        [Theory]
        [InlineData("Foo.Bar(")]                         // 缺右括号
        [InlineData("Foo.Bar(int")]                      // 缺右括号
        [InlineData("(int)")]                            // 缺 head
        [InlineData(".Bar(0)")]                          // typeName 为空
        [InlineData("Foo.(0)")]                          // methodName 为空
        public void InvalidSyntax_AlwaysCountedAsMissing(string raw)
        {
            var br = MakeBridge();

            var report = br.CheckSymbols("mod", new[] { raw });

            Assert.Equal(0, report.Available);
            Assert.Equal(raw, report.Missing.Single());
        }
    }
}
