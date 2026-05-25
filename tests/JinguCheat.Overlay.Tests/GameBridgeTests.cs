using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // 测试 fixtures —— 全部用纯 C# 类，不引入任何 Unity 类型，
    // 这样 GameBridge 的读 / 写 / Invoke / Enum / ConvertIfNeeded 都能在 xUnit
    // 进程里直接走通，不依赖游戏运行时。
    // ============================================================

    /// <summary>覆盖 enum / int / float / string / 嵌套 enum 字段，作为反射目标。</summary>
    public sealed class GameBridgeFixture
    {
        public int Hp = 100;
        public float Mp = 50.5f;
        public double Tili = 2.5d;
        public string Title = "default";
        public DamageKind Kind = DamageKind.None;
        public long BigNum = 0L;

#pragma warning disable CS0414
        private int _hidden = 7;
#pragma warning restore CS0414

        public static int StaticCounter = 0;

        public int Add(int a, int b) => a + b;
        public int Add(int a) => a + 1;
        public void Reset() { Hp = 100; Mp = 50.5f; Tili = 2.5d; Title = "default"; Kind = DamageKind.None; BigNum = 0L; }
        public string Greet(string name) => "hi-" + name;
        public int CountKind(DamageKind kind) => (int)kind * 10;
        public static int NegateStatic(int v) => -v;
    }

    /// <summary>测试 enum 转换，含底层为 short 的非默认 underlying 类型。</summary>
    public enum DamageKind
    {
        None = 0,
        Fire = 1,
        Ice = 2,
        Lightning = 3,
    }

    /// <summary>底层为 long 的 enum，验证 Enum.ToObject 在不同 underlying 类型下都正确。</summary>
    public enum BigEnum : long
    {
        Zero = 0L,
        Big = 1234567890123L,
    }

    /// <summary>
    /// GameBridge 强类型读 / 写 / Invoke / EnumValue / ConvertIfNeeded 单元测试。
    /// 详见 design.md §6.2 与任务 2.3。所有"异步写"测试都通过 inline scheduler 立即执行。
    /// </summary>
    public class GameBridgeTests
    {
        // 内联 scheduler：让"异步写" API 在调用线程同步执行，便于断言
        private static GameBridge MakeBridge() => new GameBridge(action => action(), null);

        // ---- 读 API --------------------------------------------------------

        [Fact]
        public void ReadField_Public_ReturnsValue()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture { Hp = 999 };

            int hp = br.ReadField<int>(fx, "Hp");

            Assert.Equal(999, hp);
        }

        [Fact]
        public void ReadField_Private_ReturnsValue()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture();

            int hidden = br.ReadField<int>(fx, "_hidden");

            Assert.Equal(7, hidden);
        }

        [Fact]
        public void ReadField_NullInstance_ReturnsDefault()
        {
            var br = MakeBridge();

            int result = br.ReadField<int>(null, "Hp");

            Assert.Equal(0, result);
        }

        [Fact]
        public void ReadField_MissingField_ReturnsDefault()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture();

            int result = br.ReadField<int>(fx, "DoesNotExist");

            Assert.Equal(0, result);
        }

        [Fact]
        public void ReadStaticField_Resolves()
        {
            var br = MakeBridge();
            GameBridgeFixture.StaticCounter = 42;

            int v = br.ReadStaticField<int>(typeof(GameBridgeFixture).FullName, "StaticCounter");

            Assert.Equal(42, v);
        }

        [Fact]
        public void ReadStaticField_UnknownType_ReturnsDefault()
        {
            var br = MakeBridge();

            int v = br.ReadStaticField<int>("Definitely.Not.Real.Type", "StaticCounter");

            Assert.Equal(0, v);
        }

        // ---- 写 API（Sync）-----------------------------------------------

        [Fact]
        public void WriteFieldSync_Updates()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture { Hp = 1 };

            br.WriteFieldSync(fx, "Hp", 12345);

            Assert.Equal(12345, fx.Hp);
        }

        [Fact]
        public void WriteFieldSync_IntToFloat_Converted()
        {
            // ConvertIfNeeded：int 写到 float 字段
            var br = MakeBridge();
            var fx = new GameBridgeFixture { Mp = 0f };

            br.WriteFieldSync(fx, "Mp", 88);

            Assert.Equal(88f, fx.Mp);
        }

        [Fact]
        public void WriteFieldSync_StringToEnum_Converted()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture { Kind = DamageKind.None };

            br.WriteFieldSync(fx, "Kind", "fire"); // 大小写不敏感

            Assert.Equal(DamageKind.Fire, fx.Kind);
        }

        [Fact]
        public void WriteFieldSync_IntToEnum_Converted()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture { Kind = DamageKind.None };

            br.WriteFieldSync(fx, "Kind", 2);

            Assert.Equal(DamageKind.Ice, fx.Kind);
        }

        [Fact]
        public void WriteFieldSync_NullToValueType_FallsBackToDefault()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture { Hp = 99 };

            br.WriteFieldSync(fx, "Hp", null);

            Assert.Equal(0, fx.Hp);
        }

        // ---- 写 API（Async via inline scheduler）-------------------------

        [Fact]
        public void WriteField_Async_RunsThroughScheduler()
        {
            int hits = 0;
            var br = new GameBridge(a => { hits++; a(); }, null);
            var fx = new GameBridgeFixture { Hp = 1 };

            br.WriteField(fx, "Hp", 7);

            Assert.Equal(1, hits);
            Assert.Equal(7, fx.Hp);
        }

        [Fact]
        public void WriteField_NullInstance_DoesNotInvokeScheduler()
        {
            int hits = 0;
            var br = new GameBridge(a => { hits++; a(); }, null);

            br.WriteField(null, "Hp", 7);

            Assert.Equal(0, hits);
        }

        [Fact]
        public void WriteField_MissingField_DoesNotInvokeScheduler()
        {
            int hits = 0;
            var br = new GameBridge(a => { hits++; a(); }, null);
            var fx = new GameBridgeFixture();

            br.WriteField(fx, "Ghost", 1);

            Assert.Equal(0, hits);
        }

        [Fact]
        public void WriteStaticField_Async_Updates()
        {
            var br = MakeBridge();
            GameBridgeFixture.StaticCounter = 0;

            br.WriteStaticField(typeof(GameBridgeFixture).FullName, "StaticCounter", 99);

            Assert.Equal(99, GameBridgeFixture.StaticCounter);
        }

        // ---- Invoke / InvokeStatic ---------------------------------------

        [Fact]
        public void Invoke_ResolvesOverloadByArity()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture { Hp = 0 };

            // 走 inline scheduler 同步执行 + 同 Sync 路径返回
            int result = br.InvokeSync<int>(fx, "Add", 3, 4);
            Assert.Equal(7, result);

            int incremented = br.InvokeSync<int>(fx, "Add", 10);
            Assert.Equal(11, incremented);
        }

        [Fact]
        public void Invoke_AsyncRunsViaScheduler()
        {
            int hits = 0;
            var br = new GameBridge(a => { hits++; a(); }, null);
            var fx = new GameBridgeFixture();
            GameBridgeFixture.StaticCounter = 0;

            br.Invoke(fx, "Greet", "world"); // 没有副作用，但应该走 scheduler

            Assert.Equal(1, hits);
        }

        [Fact]
        public void InvokeSync_ReturnsResult()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture();

            string greeting = br.InvokeSync<string>(fx, "Greet", "kiro");

            Assert.Equal("hi-kiro", greeting);
        }

        [Fact]
        public void InvokeSync_WithEnumArg_AppliesConversion()
        {
            var br = MakeBridge();
            var fx = new GameBridgeFixture();

            // 传 string 给 enum 形参，ConvertArgs 应转成 DamageKind.Fire = 1
            int result = br.InvokeSync<int>(fx, "CountKind", "fire");

            Assert.Equal(10, result);
        }

        [Fact]
        public void InvokeSync_NullInstance_ReturnsDefault()
        {
            var br = MakeBridge();

            int result = br.InvokeSync<int>(null, "Add", 1, 2);

            Assert.Equal(0, result);
        }

        [Fact]
        public void InvokeStatic_Async_Runs()
        {
            int hits = 0;
            var br = new GameBridge(a => { hits++; a(); }, null);

            br.InvokeStatic(typeof(GameBridgeFixture).FullName, "NegateStatic", 5);

            Assert.Equal(1, hits);
        }

        // ---- ConvertIfNeeded -----------------------------------------------

        [Fact]
        public void ConvertIfNeeded_NullToValueType_ReturnsDefault()
        {
            object result = GameBridge.ConvertIfNeeded(null, typeof(int));
            Assert.Equal(0, result);
        }

        [Fact]
        public void ConvertIfNeeded_NullToReferenceType_ReturnsNull()
        {
            object result = GameBridge.ConvertIfNeeded(null, typeof(string));
            Assert.Null(result);
        }

        [Fact]
        public void ConvertIfNeeded_AssignableSource_ReturnsAsIs()
        {
            object src = "hello";
            object result = GameBridge.ConvertIfNeeded(src, typeof(string));
            Assert.Same(src, result);
        }

        [Fact]
        public void ConvertIfNeeded_IntToFloat_Converts()
        {
            object result = GameBridge.ConvertIfNeeded(7, typeof(float));
            Assert.IsType<float>(result);
            Assert.Equal(7f, (float)result);
        }

        [Fact]
        public void ConvertIfNeeded_LongToShort_Converts()
        {
            object result = GameBridge.ConvertIfNeeded(123L, typeof(short));
            Assert.IsType<short>(result);
            Assert.Equal((short)123, (short)result);
        }

        [Fact]
        public void ConvertIfNeeded_StringToEnum_IgnoresCase()
        {
            object result = GameBridge.ConvertIfNeeded("ICE", typeof(DamageKind));
            Assert.Equal(DamageKind.Ice, (DamageKind)result);
        }

        [Fact]
        public void ConvertIfNeeded_IntToEnumLongUnderlying_Converts()
        {
            object result = GameBridge.ConvertIfNeeded(0, typeof(BigEnum));
            Assert.Equal(BigEnum.Zero, (BigEnum)result);
        }

        [Fact]
        public void ConvertIfNeeded_BoxedEnumToInt_Converts()
        {
            // 装箱 enum → int：IConvertible 路径走 Convert.ChangeType
            object boxed = DamageKind.Lightning;
            object result = GameBridge.ConvertIfNeeded(boxed, typeof(int));
            Assert.Equal(3, result);
        }

        [Fact]
        public void ConvertIfNeeded_StringNumeric_Converts()
        {
            object result = GameBridge.ConvertIfNeeded("42", typeof(int));
            Assert.Equal(42, result);
        }

        // ---- EnumValue -----------------------------------------------------

        [Fact]
        public void EnumValue_Resolves_BoxedEnum()
        {
            var br = MakeBridge();

            object v = br.EnumValue(typeof(DamageKind).FullName, "Fire");

            Assert.NotNull(v);
            Assert.Equal(DamageKind.Fire, (DamageKind)v);
        }

        [Fact]
        public void EnumValue_IsCached_ReturnsSameBoxedReference()
        {
            // 缓存命中后零开销：第二次调用应返回与第一次完全相同的装箱引用
            var br = MakeBridge();

            object first = br.EnumValue(typeof(DamageKind).FullName, "Ice");
            object second = br.EnumValue(typeof(DamageKind).FullName, "Ice");

            Assert.Same(first, second);
        }

        [Fact]
        public void EnumValue_IgnoresCase()
        {
            var br = MakeBridge();

            object lower = br.EnumValue(typeof(DamageKind).FullName, "lightning");

            Assert.Equal(DamageKind.Lightning, (DamageKind)lower);
        }

        [Fact]
        public void EnumValue_UnknownType_ReturnsNull()
        {
            var br = MakeBridge();

            object v = br.EnumValue("Some.Bogus.Enum", "Fire");

            Assert.Null(v);
        }

        [Fact]
        public void EnumValue_UnknownMember_ReturnsNull()
        {
            var br = MakeBridge();

            object v = br.EnumValue(typeof(DamageKind).FullName, "DoesNotExist");

            Assert.Null(v);
        }

        [Fact]
        public void EnumValue_NonEnumType_ReturnsNull()
        {
            var br = MakeBridge();

            // 把一个非 enum 类型当 enum 解析，必须返回 null
            object v = br.EnumValue(typeof(GameBridgeFixture).FullName, "Hp");

            Assert.Null(v);
        }
    }
}
