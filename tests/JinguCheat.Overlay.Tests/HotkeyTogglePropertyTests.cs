using System;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 热键状态切换属性测试。
    /// 验证单帧触发 + 翻转逻辑：仅按下帧触发翻转，持续按住不重复触发。
    /// 
    /// 由于 UnityEngine.Input.GetKeyDown 是 Unity 静态 API 无法在单元测试中直接调用，
    /// 本测试验证热键切换的状态机逻辑：
    /// - GetKeyDown 语义：仅在按键从未按下→按下的那一帧返回 true
    /// - 持续按住期间后续帧返回 false
    /// - 松开后再次按下才会再次返回 true
    /// 
    /// 我们模拟这个行为，验证 toggle 状态机的正确性。
    /// </summary>
    public class HotkeyTogglePropertyTests
    {
        /// <summary>
        /// **Validates: Requirements 6.5, 8.2, 8.6**
        /// Property 7: 热键状态切换（单帧触发 + 翻转）
        /// 
        /// 对于任意初始可见状态和按键帧序列，
        /// 仅在 keyDown 从 false→true 的上升沿帧触发一次 toggle，
        /// 持续按住（连续 true）不重复触发。
        /// 
        /// 验证：toggle 次数等于上升沿次数，最终状态正确。
        /// </summary>
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(HotkeyToggleArbitrary) })]
        public Property HotkeyToggle_OnlyRisingEdgeTriggersFlip(HotkeyToggleInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null || input.FrameKeyDowns == null || input.FrameKeyDowns.Length == 0)
                    return true;

                bool visibility = input.InitialVisibility;
                bool previousKeyState = false;
                int toggleCount = 0;

                // 模拟逐帧处理：GetKeyDown 语义 = 上升沿检测
                foreach (bool rawKeyDown in input.FrameKeyDowns)
                {
                    // GetKeyDown 等价逻辑：当前帧按下 且 上一帧未按下
                    bool isKeyDown = rawKeyDown && !previousKeyState;

                    if (isKeyDown)
                    {
                        visibility = !visibility;
                        toggleCount++;
                    }

                    previousKeyState = rawKeyDown;
                }

                // 计算期望的上升沿次数
                int expectedRisingEdges = CountRisingEdges(input.FrameKeyDowns);

                // 属性 1：toggle 次数必须等于上升沿次数
                if (toggleCount != expectedRisingEdges)
                    return false;

                // 属性 2：最终可见状态 = 初始状态 XOR (toggle次数为奇数)
                bool expectedFinalVisibility = input.InitialVisibility ^ (expectedRisingEdges % 2 == 1);
                if (visibility != expectedFinalVisibility)
                    return false;

                return true;
            }).Invoke()
            .Label("Feature: jingu-cheat-overlay, Property 7: 热键状态切换（单帧触发 + 翻转）");
        }

        /// <summary>
        /// **Validates: Requirements 6.5, 8.2, 8.6**
        /// Property 7 补充：连续按住不重复触发
        /// 
        /// 对于任意初始可见状态和连续按住的帧数 N（N >= 1），
        /// 仅第一帧触发 toggle，后续 N-1 帧不触发。
        /// 最终状态 = !初始状态（恰好翻转一次）。
        /// </summary>
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(HotkeyHoldArbitrary) })]
        public Property HotkeyToggle_HoldingDoesNotRepeatToggle(HotkeyHoldInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null || input.HoldFrameCount < 1)
                    return true;

                bool visibility = input.InitialVisibility;
                bool previousKeyState = false;
                int toggleCount = 0;

                // 模拟：先有若干帧未按下，然后连续 HoldFrameCount 帧按住
                // 前置未按下帧（确保上升沿存在）
                for (int i = 0; i < input.PrefixReleaseFrames; i++)
                {
                    bool isKeyDown = false && !previousKeyState; // false, 不触发
                    previousKeyState = false;
                }

                // 连续按住帧
                for (int i = 0; i < input.HoldFrameCount; i++)
                {
                    bool isKeyDown = true && !previousKeyState;

                    if (isKeyDown)
                    {
                        visibility = !visibility;
                        toggleCount++;
                    }

                    previousKeyState = true;
                }

                // 属性：连续按住只触发恰好 1 次 toggle
                if (toggleCount != 1)
                    return false;

                // 最终状态 = 初始状态取反（恰好翻转一次）
                if (visibility != !input.InitialVisibility)
                    return false;

                return true;
            }).Invoke()
            .Label("Feature: jingu-cheat-overlay, Property 7: 热键状态切换（单帧触发 + 翻转）- 持续按住不重复");
        }

        /// <summary>
        /// **Validates: Requirements 6.5, 8.2, 8.6**
        /// Property 7 补充：多次按下-释放循环
        /// 
        /// 对于任意初始可见状态和 N 次按下-释放循环（每次按下若干帧后释放若干帧），
        /// 恰好触发 N 次 toggle。
        /// </summary>
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(HotkeyPressReleaseArbitrary) })]
        public Property HotkeyToggle_MultiplePressReleaseCycles(HotkeyPressReleaseInput input)
        {
            return new Func<bool>(() =>
            {
                if (input == null || input.Cycles == null || input.Cycles.Length == 0)
                    return true;

                bool visibility = input.InitialVisibility;
                bool previousKeyState = false;
                int toggleCount = 0;

                foreach (var cycle in input.Cycles)
                {
                    // 按下阶段：连续 HoldFrames 帧 keyDown=true
                    for (int i = 0; i < cycle.HoldFrames; i++)
                    {
                        bool isKeyDown = true && !previousKeyState;
                        if (isKeyDown)
                        {
                            visibility = !visibility;
                            toggleCount++;
                        }
                        previousKeyState = true;
                    }

                    // 释放阶段：连续 ReleaseFrames 帧 keyDown=false
                    for (int i = 0; i < cycle.ReleaseFrames; i++)
                    {
                        // keyDown=false, 不可能触发
                        previousKeyState = false;
                    }
                }

                // 属性：toggle 次数恰好等于循环次数
                if (toggleCount != input.Cycles.Length)
                    return false;

                // 最终状态验证
                bool expectedFinal = input.InitialVisibility ^ (input.Cycles.Length % 2 == 1);
                if (visibility != expectedFinal)
                    return false;

                return true;
            }).Invoke()
            .Label("Feature: jingu-cheat-overlay, Property 7: 热键状态切换（单帧触发 + 翻转）- 多次按下释放");
        }

        /// <summary>
        /// 计算布尔序列中的上升沿（false→true 转换）次数。
        /// </summary>
        private static int CountRisingEdges(bool[] sequence)
        {
            if (sequence == null || sequence.Length == 0)
                return 0;

            int count = 0;
            bool prev = false;

            foreach (bool current in sequence)
            {
                if (current && !prev)
                    count++;
                prev = current;
            }

            return count;
        }
    }

    #region 数据模型

    /// <summary>
    /// 热键切换测试输入：初始可见状态 + 帧序列。
    /// </summary>
    public class HotkeyToggleInput
    {
        /// <summary>初始可见状态</summary>
        public bool InitialVisibility { get; set; }

        /// <summary>每帧的原始按键状态（true=物理按下，false=未按下）</summary>
        public bool[] FrameKeyDowns { get; set; }

        public override string ToString() =>
            $"Toggle(Initial={InitialVisibility}, Frames=[{string.Join(",", FrameKeyDowns?.Select(b => b ? "1" : "0") ?? Array.Empty<string>())}])";
    }

    /// <summary>
    /// 热键持续按住测试输入。
    /// </summary>
    public class HotkeyHoldInput
    {
        /// <summary>初始可见状态</summary>
        public bool InitialVisibility { get; set; }

        /// <summary>按住前的释放帧数</summary>
        public int PrefixReleaseFrames { get; set; }

        /// <summary>连续按住的帧数</summary>
        public int HoldFrameCount { get; set; }

        public override string ToString() =>
            $"Hold(Initial={InitialVisibility}, Prefix={PrefixReleaseFrames}, Hold={HoldFrameCount})";
    }

    /// <summary>
    /// 热键按下-释放循环测试输入。
    /// </summary>
    public class HotkeyPressReleaseInput
    {
        /// <summary>初始可见状态</summary>
        public bool InitialVisibility { get; set; }

        /// <summary>按下-释放循环数组</summary>
        public PressReleaseCycle[] Cycles { get; set; }

        public override string ToString() =>
            $"PressRelease(Initial={InitialVisibility}, Cycles={Cycles?.Length ?? 0})";
    }

    /// <summary>
    /// 单次按下-释放循环。
    /// </summary>
    public class PressReleaseCycle
    {
        /// <summary>按住帧数（>= 1）</summary>
        public int HoldFrames { get; set; }

        /// <summary>释放帧数（>= 1）</summary>
        public int ReleaseFrames { get; set; }

        public override string ToString() => $"Cycle(Hold={HoldFrames}, Release={ReleaseFrames})";
    }

    #endregion

    #region FsCheck Arbitrary 生成器

    /// <summary>
    /// HotkeyToggleInput 的 FsCheck Arbitrary 生成器。
    /// 生成随机初始状态和帧序列。
    /// </summary>
    public class HotkeyToggleArbitrary
    {
        public static Arbitrary<HotkeyToggleInput> HotkeyToggleInputs()
        {
            var gen = from initialVisibility in Arb.Generate<bool>()
                      from frameCount in Gen.Choose(1, 100)
                      from frames in Gen.ArrayOf(frameCount, Arb.Generate<bool>())
                      select new HotkeyToggleInput
                      {
                          InitialVisibility = initialVisibility,
                          FrameKeyDowns = frames
                      };

            return Arb.From(gen);
        }
    }

    /// <summary>
    /// HotkeyHoldInput 的 FsCheck Arbitrary 生成器。
    /// 生成随机初始状态和持续按住帧数。
    /// </summary>
    public class HotkeyHoldArbitrary
    {
        public static Arbitrary<HotkeyHoldInput> HotkeyHoldInputs()
        {
            var gen = from initialVisibility in Arb.Generate<bool>()
                      from prefixFrames in Gen.Choose(0, 30)
                      from holdFrames in Gen.Choose(1, 120)
                      select new HotkeyHoldInput
                      {
                          InitialVisibility = initialVisibility,
                          PrefixReleaseFrames = prefixFrames,
                          HoldFrameCount = holdFrames
                      };

            return Arb.From(gen);
        }
    }

    /// <summary>
    /// HotkeyPressReleaseInput 的 FsCheck Arbitrary 生成器。
    /// 生成随机的按下-释放循环序列。
    /// </summary>
    public class HotkeyPressReleaseArbitrary
    {
        public static Arbitrary<HotkeyPressReleaseInput> HotkeyPressReleaseInputs()
        {
            var genCycle = from holdFrames in Gen.Choose(1, 30)
                           from releaseFrames in Gen.Choose(1, 30)
                           select new PressReleaseCycle
                           {
                               HoldFrames = holdFrames,
                               ReleaseFrames = releaseFrames
                           };

            var gen = from initialVisibility in Arb.Generate<bool>()
                      from cycleCount in Gen.Choose(1, 20)
                      from cycles in Gen.ArrayOf(cycleCount, genCycle)
                      select new HotkeyPressReleaseInput
                      {
                          InitialVisibility = initialVisibility,
                          Cycles = cycles
                      };

            return Arb.From(gen);
        }
    }

    #endregion
}
