using System;
using FsCheck;
using FsCheck.Xunit;
using Xunit;
using JinguCheat.Overlay.Core;
using JinguCheat.Overlay.Input;
using PropertyAttribute = FsCheck.Xunit.PropertyAttribute;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// InputRouter 键盘事件路由决策属性测试。
    /// 使用 FsCheck 验证所有状态组合下的路由决策正确性。
    ///
    /// **Validates: Requirements 7.6, 8.7**
    /// </summary>
    public class InputRouterKeyRoutingPropertyTests
    {
        /// <summary>
        /// **Validates: Requirements 7.6, 8.7**
        /// Property 6: 键盘事件路由决策
        /// 验证当 keyCode == toggleKey 时，无论 isVisible 和 hasFocus 状态如何，
        /// 路由结果始终为 Captured（不传递给游戏或 Web）。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(KeyRoutingArbitrary) })]
        public FsCheck.Property ToggleKey_AlwaysCaptured(KeyRoutingInput input)
        {
            // 使用 toggleKey 作为 keyCode，确保 keyCode == toggleKey
            var router = CreateRouter(input.ToggleKey);
            router.IsVisible = input.IsVisible;
            router.SetFocus(input.HasFocus);

            var result = router.ProcessKeyEvent(KeyEventType.KeyDown, input.ToggleKey);

            return (result == KeyRouteResult.Captured)
                .Label("Feature: jingu-cheat-overlay, Property 6: 键盘事件路由决策 - ToggleKey 始终 Captured")
                .Label($"toggleKey={input.ToggleKey}, isVisible={input.IsVisible}, hasFocus={input.HasFocus}, result={result}");
        }

        /// <summary>
        /// **Validates: Requirements 7.6, 8.7**
        /// Property 6: 键盘事件路由决策
        /// 验证当 !isVisible 且 keyCode != toggleKey 时，路由结果为 PassToGame。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(KeyRoutingArbitrary) })]
        public FsCheck.Property NotVisible_PassToGame(KeyRoutingInput input)
        {
            // 确保 keyCode != toggleKey
            var keyCode = input.KeyCode == input.ToggleKey ? input.KeyCode + 1 : input.KeyCode;

            var router = CreateRouter(input.ToggleKey);
            router.IsVisible = false;
            router.SetFocus(input.HasFocus);

            var result = router.ProcessKeyEvent(KeyEventType.KeyDown, keyCode);

            return (result == KeyRouteResult.PassToGame)
                .Label("Feature: jingu-cheat-overlay, Property 6: 键盘事件路由决策 - 不可见时 PassToGame")
                .Label($"keyCode={keyCode}, toggleKey={input.ToggleKey}, hasFocus={input.HasFocus}, result={result}");
        }

        /// <summary>
        /// **Validates: Requirements 7.6, 8.7**
        /// Property 6: 键盘事件路由决策
        /// 验证当 isVisible && hasFocus && keyCode != toggleKey 时，路由结果为 ForwardToWeb。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(KeyRoutingArbitrary) })]
        public FsCheck.Property VisibleWithFocus_ForwardToWeb(KeyRoutingInput input)
        {
            // 确保 keyCode != toggleKey
            var keyCode = input.KeyCode == input.ToggleKey ? input.KeyCode + 1 : input.KeyCode;

            var router = CreateRouter(input.ToggleKey);
            router.IsVisible = true;
            router.SetFocus(true);

            var result = router.ProcessKeyEvent(KeyEventType.KeyDown, keyCode);

            return (result == KeyRouteResult.ForwardToWeb)
                .Label("Feature: jingu-cheat-overlay, Property 6: 键盘事件路由决策 - 可见有焦点时 ForwardToWeb")
                .Label($"keyCode={keyCode}, toggleKey={input.ToggleKey}, result={result}");
        }

        /// <summary>
        /// **Validates: Requirements 7.6, 8.7**
        /// Property 6: 键盘事件路由决策
        /// 验证当 isVisible && !hasFocus && keyCode != toggleKey 时，路由结果为 PassToGame。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(KeyRoutingArbitrary) })]
        public FsCheck.Property VisibleWithoutFocus_PassToGame(KeyRoutingInput input)
        {
            // 确保 keyCode != toggleKey
            var keyCode = input.KeyCode == input.ToggleKey ? input.KeyCode + 1 : input.KeyCode;

            var router = CreateRouter(input.ToggleKey);
            router.IsVisible = true;
            router.SetFocus(false);

            var result = router.ProcessKeyEvent(KeyEventType.KeyDown, keyCode);

            return (result == KeyRouteResult.PassToGame)
                .Label("Feature: jingu-cheat-overlay, Property 6: 键盘事件路由决策 - 可见无焦点时 PassToGame")
                .Label($"keyCode={keyCode}, toggleKey={input.ToggleKey}, result={result}");
        }

        /// <summary>
        /// **Validates: Requirements 7.6, 8.7**
        /// Property 6: 键盘事件路由决策
        /// 综合验证：对任意 (keyCode, isVisible, hasFocus, toggleKey) 组合，
        /// 路由决策与规范定义的优先级规则完全一致。
        /// </summary>
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(KeyRoutingArbitrary) })]
        public FsCheck.Property AllCombinations_MatchSpec(KeyRoutingInput input)
        {
            var router = CreateRouter(input.ToggleKey);
            router.IsVisible = input.IsVisible;
            router.SetFocus(input.HasFocus);

            var result = router.ProcessKeyEvent(KeyEventType.KeyDown, input.KeyCode);

            // 按规范优先级计算期望结果
            KeyRouteResult expected;
            if (input.KeyCode == input.ToggleKey)
            {
                expected = KeyRouteResult.Captured;
            }
            else if (!input.IsVisible)
            {
                expected = KeyRouteResult.PassToGame;
            }
            else if (input.HasFocus)
            {
                expected = KeyRouteResult.ForwardToWeb;
            }
            else
            {
                expected = KeyRouteResult.PassToGame;
            }

            return (result == expected)
                .Label("Feature: jingu-cheat-overlay, Property 6: 键盘事件路由决策 - 综合验证")
                .Label($"keyCode={input.KeyCode}, toggleKey={input.ToggleKey}, isVisible={input.IsVisible}, hasFocus={input.HasFocus}")
                .Label($"expected={expected}, actual={result}");
        }

        /// <summary>
        /// 创建 InputRouter 实例，使用 null webEngine（测试路由决策不需要实际转发）。
        /// </summary>
        private static InputRouter CreateRouter(int toggleKey)
        {
            return new InputRouter(null, toggleKey);
        }
    }

    /// <summary>
    /// 键盘事件路由测试输入数据模型。
    /// </summary>
    public class KeyRoutingInput
    {
        public int KeyCode { get; set; }
        public int ToggleKey { get; set; }
        public bool IsVisible { get; set; }
        public bool HasFocus { get; set; }

        public override string ToString()
        {
            return $"KeyRoutingInput(keyCode={KeyCode}, toggleKey={ToggleKey}, isVisible={IsVisible}, hasFocus={HasFocus})";
        }
    }

    /// <summary>
    /// KeyRoutingInput 的 FsCheck Arbitrary 生成器。
    /// 生成随机的 (keyCode, toggleKey, isVisible, hasFocus) 组合，
    /// 其中 keyCode 和 toggleKey 在合理的键码范围内（0-255）。
    /// </summary>
    public class KeyRoutingArbitrary
    {
        public static Arbitrary<KeyRoutingInput> KeyRoutingInput()
        {
            var gen = from keyCode in Gen.Choose(0, 255)
                      from toggleKey in Gen.Choose(0, 255)
                      from isVisible in Arb.Generate<bool>()
                      from hasFocus in Arb.Generate<bool>()
                      select new KeyRoutingInput
                      {
                          KeyCode = keyCode,
                          ToggleKey = toggleKey,
                          IsVisible = isVisible,
                          HasFocus = hasFocus
                      };

            return Arb.From(gen);
        }
    }
}
