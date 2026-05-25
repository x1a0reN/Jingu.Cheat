using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Xunit;
using JinguCheat.Overlay.Core;
using PropertyAttribute = FsCheck.Xunit.PropertyAttribute;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// HotkeySystem 热键配置解析属性测试。
    /// 使用 FsCheck 验证 EnumParser.Parse 的正确性属性。
    /// 
    /// 由于 UnityEngine.CoreModule 在测试运行时不可用（NuGet 包仅提供编译时引用），
    /// 本测试通过 EnumParser.Parse&lt;T&gt; 使用自定义枚举 TestKeyCode 验证解析逻辑，
    /// 该逻辑与 HotkeySystem.ParseKeyCode 完全等价（ParseKeyCode 内部调用 EnumParser.Parse）。
    /// 
    /// **Validates: Requirements 8.4, 8.5**
    /// </summary>
    public class HotkeySystemPropertyTests
    {
        /// <summary>
        /// **Validates: Requirements 8.4, 8.5**
        /// Property 8: 热键配置解析
        /// 验证有效枚举名称解析正确：对于有效的枚举名称，
        /// EnumParser.Parse 应返回对应的枚举值。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ValidKeyCodeArbitrary) })]
        public FsCheck.Property ValidKeyCodeNamesParsedCorrectly(string validKeyName)
        {
            var result = EnumParser.Parse<TestKeyCode>(validKeyName, TestKeyCode.Home);
            var expected = (TestKeyCode)Enum.Parse(typeof(TestKeyCode), validKeyName, true);

            return (result == expected)
                .Label("Feature: jingu-cheat-overlay, Property 8: 热键配置解析 - 有效名称解析正确")
                .Label($"input=\"{validKeyName}\", expected={expected}, actual={result}");
        }

        /// <summary>
        /// **Validates: Requirements 8.4, 8.5**
        /// Property 8: 热键配置解析
        /// 验证无效枚举名称回退默认值：对于不是有效枚举名称的字符串，
        /// EnumParser.Parse 应返回默认值（Home）。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(InvalidKeyCodeArbitrary) })]
        public FsCheck.Property InvalidKeyCodeNamesFallbackToHome(string invalidKeyName)
        {
            var result = EnumParser.Parse<TestKeyCode>(invalidKeyName, TestKeyCode.Home);

            return (result == TestKeyCode.Home)
                .Label("Feature: jingu-cheat-overlay, Property 8: 热键配置解析 - 无效名称回退Home")
                .Label($"input=\"{invalidKeyName}\", actual={result}");
        }

        /// <summary>
        /// **Validates: Requirements 8.4, 8.5**
        /// Property 8: 热键配置解析
        /// 验证边界情况：空字符串和 null 应返回默认值（Home）。
        /// </summary>
        [Fact]
        public void EdgeCases_NullAndEmpty_ReturnHome()
        {
            Assert.Equal(TestKeyCode.Home, EnumParser.Parse<TestKeyCode>(null, TestKeyCode.Home));
            Assert.Equal(TestKeyCode.Home, EnumParser.Parse<TestKeyCode>("", TestKeyCode.Home));
        }

        /// <summary>
        /// **Validates: Requirements 8.4, 8.5**
        /// Property 8: 热键配置解析
        /// 验证大小写不敏感：枚举名称的大小写变体应解析为相同值。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ValidKeyCodeArbitrary) })]
        public FsCheck.Property ParseIsCaseInsensitive(string validKeyName)
        {
            var lower = EnumParser.Parse<TestKeyCode>(validKeyName.ToLowerInvariant(), TestKeyCode.Home);
            var upper = EnumParser.Parse<TestKeyCode>(validKeyName.ToUpperInvariant(), TestKeyCode.Home);
            var expected = (TestKeyCode)Enum.Parse(typeof(TestKeyCode), validKeyName, true);

            return (lower == expected && upper == expected)
                .Label("Feature: jingu-cheat-overlay, Property 8: 热键配置解析 - 大小写不敏感")
                .Label($"input=\"{validKeyName}\", lower={lower}, upper={upper}, expected={expected}");
        }
    }

    /// <summary>
    /// 模拟 UnityEngine.KeyCode 的测试枚举。
    /// 包含与 Unity KeyCode 相同名称的子集，用于验证解析逻辑。
    /// </summary>
    public enum TestKeyCode
    {
        None = 0,
        Home = 1,
        Space = 2,
        A = 3,
        B = 4,
        C = 5,
        D = 6,
        E = 7,
        F = 8,
        G = 9,
        Alpha0 = 10,
        Alpha1 = 11,
        Alpha2 = 12,
        Alpha3 = 13,
        F1 = 14,
        F2 = 15,
        F3 = 16,
        F4 = 17,
        F5 = 18,
        F6 = 19,
        F7 = 20,
        F8 = 21,
        F9 = 22,
        F10 = 23,
        F11 = 24,
        F12 = 25,
        Escape = 26,
        Return = 27,
        Tab = 28,
        LeftShift = 29,
        RightShift = 30,
        LeftControl = 31,
        RightControl = 32,
        LeftAlt = 33,
        RightAlt = 34,
        Backspace = 35,
        Delete = 36,
        Insert = 37,
        End = 38,
        PageUp = 39,
        PageDown = 40,
        UpArrow = 41,
        DownArrow = 42,
        LeftArrow = 43,
        RightArrow = 44,
        Mouse0 = 45,
        Mouse1 = 46,
        Mouse2 = 47
    }

    /// <summary>
    /// 有效 TestKeyCode 名称的 FsCheck Arbitrary 生成器。
    /// 从 TestKeyCode 枚举的所有名称中随机选取。
    /// </summary>
    public class ValidKeyCodeArbitrary
    {
        private static readonly string[] ValidNames = Enum.GetNames(typeof(TestKeyCode));

        public static Arbitrary<string> String()
        {
            var gen = Gen.Elements(ValidNames);
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 无效 TestKeyCode 名称的 FsCheck Arbitrary 生成器。
    /// 生成随机字符串并过滤掉恰好是有效 TestKeyCode 名称的情况。
    /// </summary>
    public class InvalidKeyCodeArbitrary
    {
        private static readonly HashSet<string> AllValidNames =
            new HashSet<string>(Enum.GetNames(typeof(TestKeyCode)), StringComparer.OrdinalIgnoreCase);

        public static Arbitrary<string> String()
        {
            var gen = Arb.Generate<NonEmptyString>()
                .Select(s => s.Get)
                .Where(s => !string.IsNullOrWhiteSpace(s) && !AllValidNames.Contains(s));

            return Arb.From(gen);
        }
    }
}
