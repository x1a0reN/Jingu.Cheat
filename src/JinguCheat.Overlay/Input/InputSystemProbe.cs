using System;
using System.Reflection;
using JinguCheat.Overlay.Bootstrap;
using UnityEngine;

namespace JinguCheat.Overlay.Input
{
    /// <summary>
    /// 通过反射调用 <c>UnityEngine.InputSystem.Keyboard</c>，避免编译期硬依赖
    /// <c>Unity.InputSystem.dll</c>。
    /// <para>
    /// 游戏启用了 new input system，<c>UnityEngine.Input.GetKeyDown</c> 在精简
    /// mscorlib 中又被 strip。因此唯一可靠的键盘事件源就是 InputSystem。
    /// </para>
    /// <para>
    /// 反射调用链：
    /// <code>
    ///   Keyboard.current     // static property
    ///     [keyControl]       // indexer by Key enum，或调用具体属性如 homeKey
    ///       .wasPressedThisFrame
    /// </code>
    /// 这里取一个简化策略：通过 KeyCode → Key 名称映射，调用同名属性
    /// （Keyboard.homeKey、Keyboard.escapeKey 等），它们均为 <c>KeyControl</c>，
    /// <c>KeyControl</c> 继承 <c>ButtonControl</c>，<c>ButtonControl.wasPressedThisFrame</c>
    /// 返回 bool。
    /// </para>
    /// </summary>
    internal sealed class InputSystemProbe
    {
        private static readonly TaggedLogger Log = new TaggedLogger("InputSystemProbe");

        private readonly KeyCode _key;
        private bool _resolved;
        private PropertyInfo _keyboardCurrentProp;     // Keyboard.current
        private PropertyInfo _keyControlProp;          // Keyboard.<homeKey>
        private PropertyInfo _wasPressedThisFrameProp; // ButtonControl.wasPressedThisFrame
        private bool _disabled;

        public InputSystemProbe(KeyCode key) { _key = key; }

        /// <summary>当前帧是否产生了一次按下事件。</summary>
        public bool WasPressedThisFrame()
        {
            if (_disabled) return false;
            try
            {
                EnsureResolved();
                if (_keyboardCurrentProp == null || _keyControlProp == null || _wasPressedThisFrameProp == null)
                    return false;

                var keyboard = _keyboardCurrentProp.GetValue(null, null);
                if (keyboard == null) return false;

                var keyControl = _keyControlProp.GetValue(keyboard, null);
                if (keyControl == null) return false;

                var v = _wasPressedThisFrameProp.GetValue(keyControl, null);
                return v is bool b && b;
            }
            catch (Exception ex)
            {
                _disabled = true;
                Log.Exception("InputSystemProbe disabled after exception", ex);
                return false;
            }
        }

        private void EnsureResolved()
        {
            if (_resolved) return;
            _resolved = true;

            var keyboardType = Type.GetType("UnityEngine.InputSystem.Keyboard, Unity.InputSystem", false);
            if (keyboardType == null)
            {
                Log.Warning("UnityEngine.InputSystem.Keyboard type not found; new input system likely not loaded.");
                _disabled = true;
                return;
            }

            _keyboardCurrentProp = keyboardType.GetProperty("current",
                BindingFlags.Public | BindingFlags.Static);
            if (_keyboardCurrentProp == null)
            {
                Log.Warning("Keyboard.current property not found.");
                _disabled = true;
                return;
            }

            // 把 KeyCode.Home 映射成 "homeKey" 属性名
            var propName = MapKeyCodeToKeyboardProperty(_key);
            if (propName == null)
            {
                Log.Warning("KeyCode " + _key + " has no Keyboard.* mapping; InputSystem path skipped.");
                _disabled = true;
                return;
            }

            _keyControlProp = keyboardType.GetProperty(propName,
                BindingFlags.Public | BindingFlags.Instance);
            if (_keyControlProp == null)
            {
                Log.Warning("Keyboard." + propName + " property not found.");
                _disabled = true;
                return;
            }

            // wasPressedThisFrame 在 ButtonControl 上声明，KeyControl 继承之
            var buttonControlType = Type.GetType("UnityEngine.InputSystem.Controls.ButtonControl, Unity.InputSystem", false);
            if (buttonControlType == null)
            {
                Log.Warning("ButtonControl type not found.");
                _disabled = true;
                return;
            }

            _wasPressedThisFrameProp = buttonControlType.GetProperty("wasPressedThisFrame",
                BindingFlags.Public | BindingFlags.Instance);
            if (_wasPressedThisFrameProp == null)
            {
                Log.Warning("ButtonControl.wasPressedThisFrame property not found.");
                _disabled = true;
                return;
            }

            Log.Info("InputSystem probe armed: KeyCode " + _key + " -> Keyboard." + propName);
        }

        /// <summary>
        /// KeyCode → Keyboard 属性名映射。
        /// new input system 没有提供索引器接受 KeyCode，但每个键都有命名属性。
        /// 仅枚举常用键；返回 null 表示不支持。
        /// </summary>
        internal static string MapKeyCodeToKeyboardProperty(KeyCode k)
        {
            switch (k)
            {
                case KeyCode.A: return "aKey";
                case KeyCode.B: return "bKey";
                case KeyCode.C: return "cKey";
                case KeyCode.D: return "dKey";
                case KeyCode.E: return "eKey";
                case KeyCode.F: return "fKey";
                case KeyCode.G: return "gKey";
                case KeyCode.H: return "hKey";
                case KeyCode.I: return "iKey";
                case KeyCode.J: return "jKey";
                case KeyCode.K: return "kKey";
                case KeyCode.L: return "lKey";
                case KeyCode.M: return "mKey";
                case KeyCode.N: return "nKey";
                case KeyCode.O: return "oKey";
                case KeyCode.P: return "pKey";
                case KeyCode.Q: return "qKey";
                case KeyCode.R: return "rKey";
                case KeyCode.S: return "sKey";
                case KeyCode.T: return "tKey";
                case KeyCode.U: return "uKey";
                case KeyCode.V: return "vKey";
                case KeyCode.W: return "wKey";
                case KeyCode.X: return "xKey";
                case KeyCode.Y: return "yKey";
                case KeyCode.Z: return "zKey";

                case KeyCode.Alpha0: return "digit0Key";
                case KeyCode.Alpha1: return "digit1Key";
                case KeyCode.Alpha2: return "digit2Key";
                case KeyCode.Alpha3: return "digit3Key";
                case KeyCode.Alpha4: return "digit4Key";
                case KeyCode.Alpha5: return "digit5Key";
                case KeyCode.Alpha6: return "digit6Key";
                case KeyCode.Alpha7: return "digit7Key";
                case KeyCode.Alpha8: return "digit8Key";
                case KeyCode.Alpha9: return "digit9Key";

                case KeyCode.F1:  return "f1Key";
                case KeyCode.F2:  return "f2Key";
                case KeyCode.F3:  return "f3Key";
                case KeyCode.F4:  return "f4Key";
                case KeyCode.F5:  return "f5Key";
                case KeyCode.F6:  return "f6Key";
                case KeyCode.F7:  return "f7Key";
                case KeyCode.F8:  return "f8Key";
                case KeyCode.F9:  return "f9Key";
                case KeyCode.F10: return "f10Key";
                case KeyCode.F11: return "f11Key";
                case KeyCode.F12: return "f12Key";

                case KeyCode.Escape:        return "escapeKey";
                case KeyCode.Tab:           return "tabKey";
                case KeyCode.LeftShift:     return "leftShiftKey";
                case KeyCode.RightShift:    return "rightShiftKey";
                case KeyCode.LeftControl:   return "leftCtrlKey";
                case KeyCode.RightControl:  return "rightCtrlKey";
                case KeyCode.LeftAlt:       return "leftAltKey";
                case KeyCode.RightAlt:      return "rightAltKey";
                case KeyCode.Space:         return "spaceKey";
                case KeyCode.Return:        return "enterKey";
                case KeyCode.Backspace:     return "backspaceKey";
                case KeyCode.CapsLock:      return "capsLockKey";

                case KeyCode.Home:          return "homeKey";
                case KeyCode.End:           return "endKey";
                case KeyCode.PageUp:        return "pageUpKey";
                case KeyCode.PageDown:      return "pageDownKey";
                case KeyCode.Insert:        return "insertKey";
                case KeyCode.Delete:        return "deleteKey";

                case KeyCode.UpArrow:       return "upArrowKey";
                case KeyCode.DownArrow:     return "downArrowKey";
                case KeyCode.LeftArrow:     return "leftArrowKey";
                case KeyCode.RightArrow:    return "rightArrowKey";

                case KeyCode.BackQuote:     return "backquoteKey";

                default: return null;
            }
        }
    }
}
