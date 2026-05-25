using System;
using JinguCheat.Overlay.Bootstrap;
using JinguCheat.Overlay.Core;
using UnityEngine;

namespace JinguCheat.Overlay.Input
{
    /// <summary>
    /// 热键系统实现。
    /// <para>
    /// <b>不使用 <c>UnityEngine.Input.GetKeyDown</c></b>：该 API 在 Unity China
    /// 精简运行时被 strip。
    /// </para>
    /// <para>
    /// 双通道实现（任一命中即触发）：
    /// </para>
    /// <list type="number">
    ///   <item>主通道 — <see cref="InputSystemProbe"/>：反射调用
    ///         <c>UnityEngine.InputSystem.Keyboard.current.&lt;keyName&gt;.wasPressedThisFrame</c>。
    ///         游戏启用 new input system，这是最权威的键盘信号源。</item>
    ///   <item>兜底通道 — IMGUI <see cref="UnityEngine.Event"/>：
    ///         <see cref="JinguCheatComponent.OnGUI"/> 调用 <see cref="FeedEvent"/>。</item>
    /// </list>
    /// <para>
    /// 触发用 pending 标志。<see cref="Poll"/> 由 <see cref="JinguCheatComponent.Update"/>
    /// 每帧调用一次，刷新 InputSystem 状态。
    /// </para>
    /// </summary>
    public class HotkeySystem : IHotkeySystem
    {
        private static readonly TaggedLogger Logger = new TaggedLogger("HotkeySystem");

        public KeyCode ToggleKey { get; private set; }

        private bool _initialized;
        private volatile bool _pendingTrigger;
        private InputSystemProbe _probe;

        public HotkeySystem(KeyCode toggleKey)
        {
            ToggleKey = toggleKey;
        }

        public bool Initialize()
        {
            try
            {
                _probe = new InputSystemProbe(ToggleKey);
                _initialized = true;
                Logger.Info("热键系统初始化完成，切换键: " + ToggleKey);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Exception("热键系统初始化失败", ex);
                ToggleKey = KeyCode.Home;
                _initialized = true;
                return false;
            }
        }

        /// <summary>每帧由 Component.Update 调用：拉一次 InputSystem 主通道。</summary>
        public void Poll()
        {
            if (!_initialized || _probe == null) return;
            try
            {
                if (_probe.WasPressedThisFrame())
                {
                    if (!_pendingTrigger)
                        Logger.Info("Toggle key '" + ToggleKey + "' captured via InputSystem; pending=true.");
                    _pendingTrigger = true;
                }
            }
            catch (Exception ex)
            {
                Logger.Exception("InputSystem poll threw", ex);
            }
        }

        /// <summary>保留接口：当前实现无需帧号信息。</summary>
        public void AdvanceFrame(int frame) { }

        /// <summary>
        /// 由 <see cref="JinguCheatComponent.OnGUI"/> 喂入。IMGUI 兜底通道。
        /// </summary>
        public bool FeedEvent(Event e)
        {
            if (!_initialized || e == null) return false;
            if (e.type != EventType.KeyDown) return false;
            if (e.keyCode != ToggleKey) return false;
            if (!_pendingTrigger)
                Logger.Info("Toggle key '" + ToggleKey + "' captured via OnGUI; pending=true.");
            _pendingTrigger = true;
            return true;
        }

        /// <summary>检查并消费 pending 触发。</summary>
        public bool IsTogglePressed()
        {
            if (!_initialized) return false;
            if (!_pendingTrigger) return false;
            _pendingTrigger = false;
            return true;
        }

        public static KeyCode ParseKeyCode(string keyName)
        {
            var result = EnumParser.Parse<KeyCode>(keyName, KeyCode.Home);
            if (!string.IsNullOrEmpty(keyName) && result == KeyCode.Home &&
                !string.Equals(keyName, "Home", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Warning("无法解析热键配置 \"" + keyName + "\"，回退使用默认键 Home");
            }
            else if (string.IsNullOrEmpty(keyName))
            {
                Logger.Warning("热键配置为空，回退使用默认键 Home");
            }
            return result;
        }

        public static T ParseEnum<T>(string name, T defaultValue) where T : struct, Enum
        {
            return EnumParser.Parse<T>(name, defaultValue);
        }
    }
}
