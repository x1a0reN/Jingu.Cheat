using System;
using System.Reflection;
using JinguCheat.Overlay.Bootstrap;
using UnityEngine;

namespace JinguCheat.Overlay.Input
{
    /// <summary>
    /// 通过反射访问 <c>UnityEngine.InputSystem.Mouse.current</c>，避免编译期硬依赖
    /// <c>Unity.InputSystem.dll</c> 与 <c>UnityEngine.Input</c>（后者在 Input System
    /// 启用时直接 throw）。
    /// <para>
    /// 反射调用链：
    /// <code>
    ///   Mouse.current.position.ReadValue()       // Vector2 屏幕坐标
    ///   Mouse.current.leftButton.isPressed       // bool
    ///   Mouse.current.rightButton.isPressed
    ///   Mouse.current.middleButton.isPressed
    ///   Mouse.current.scroll.ReadValue()         // Vector2 (.y 是滚轮 ±120)
    /// </code>
    /// 任何反射失败 → <c>_disabled = true</c>，所有 read 方法返回安全默认值。
    /// </para>
    /// </summary>
    internal sealed class InputSystemMouseProbe
    {
        private static readonly TaggedLogger Log = new TaggedLogger("InputSystemMouseProbe");

        private bool _resolved;
        private bool _disabled;

        // Mouse.current
        private PropertyInfo _mouseCurrentProp;

        // Mouse.position : Vector2Control（.ReadValue() returns Vector2）
        private PropertyInfo _positionProp;
        private MethodInfo _positionReadValueMethod;

        // Mouse.leftButton / rightButton / middleButton : ButtonControl（.isPressed bool）
        private PropertyInfo _leftButtonProp;
        private PropertyInfo _rightButtonProp;
        private PropertyInfo _middleButtonProp;
        private PropertyInfo _isPressedProp;

        // Mouse.scroll : Vector2Control
        private PropertyInfo _scrollProp;

        public bool Available => !_disabled && _resolved;

        /// <summary>读当前鼠标屏幕坐标。失败返回 (NaN, NaN)。</summary>
        public Vector2 ReadPosition()
        {
            if (_disabled) return new Vector2(float.NaN, float.NaN);
            try
            {
                EnsureResolved();
                if (_disabled) return new Vector2(float.NaN, float.NaN);

                var mouse = _mouseCurrentProp.GetValue(null, null);
                if (mouse == null) return new Vector2(float.NaN, float.NaN);
                var posCtrl = _positionProp.GetValue(mouse, null);
                if (posCtrl == null) return new Vector2(float.NaN, float.NaN);
                var v = _positionReadValueMethod.Invoke(posCtrl, null);
                return v is Vector2 p ? p : new Vector2(float.NaN, float.NaN);
            }
            catch (Exception ex) { _disabled = true; Log.Exception("ReadPosition disabled", ex); return new Vector2(float.NaN, float.NaN); }
        }

        public bool IsLeftPressed()   => ReadButton(_leftButtonProp);
        public bool IsRightPressed()  => ReadButton(_rightButtonProp);
        public bool IsMiddlePressed() => ReadButton(_middleButtonProp);

        /// <summary>读滚轮当前值（每 notch ±120）。失败返回 0。</summary>
        public float ReadScrollY()
        {
            if (_disabled) return 0f;
            try
            {
                EnsureResolved();
                if (_disabled || _scrollProp == null) return 0f;
                var mouse = _mouseCurrentProp.GetValue(null, null);
                if (mouse == null) return 0f;
                var scrollCtrl = _scrollProp.GetValue(mouse, null);
                if (scrollCtrl == null) return 0f;
                var v = _positionReadValueMethod?.Invoke(scrollCtrl, null);
                return v is Vector2 p ? p.y : 0f;
            }
            catch (Exception ex) { _disabled = true; Log.Exception("ReadScrollY disabled", ex); return 0f; }
        }

        private bool ReadButton(PropertyInfo prop)
        {
            if (_disabled) return false;
            try
            {
                EnsureResolved();
                if (_disabled || prop == null || _isPressedProp == null) return false;
                var mouse = _mouseCurrentProp.GetValue(null, null);
                if (mouse == null) return false;
                var btn = prop.GetValue(mouse, null);
                if (btn == null) return false;
                var v = _isPressedProp.GetValue(btn, null);
                return v is bool b && b;
            }
            catch (Exception ex) { _disabled = true; Log.Exception("ReadButton disabled", ex); return false; }
        }

        private void EnsureResolved()
        {
            if (_resolved) return;
            _resolved = true;

            var mouseType = Type.GetType("UnityEngine.InputSystem.Mouse, Unity.InputSystem", false);
            if (mouseType == null)
            {
                Log.Warning("UnityEngine.InputSystem.Mouse type not found; new input system likely not loaded.");
                _disabled = true;
                return;
            }

            _mouseCurrentProp = mouseType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
            _positionProp = mouseType.GetProperty("position", BindingFlags.Public | BindingFlags.Instance);
            _scrollProp = mouseType.GetProperty("scroll", BindingFlags.Public | BindingFlags.Instance);
            _leftButtonProp = mouseType.GetProperty("leftButton", BindingFlags.Public | BindingFlags.Instance);
            _rightButtonProp = mouseType.GetProperty("rightButton", BindingFlags.Public | BindingFlags.Instance);
            _middleButtonProp = mouseType.GetProperty("middleButton", BindingFlags.Public | BindingFlags.Instance);

            if (_mouseCurrentProp == null || _positionProp == null || _leftButtonProp == null)
            {
                Log.Warning("Mouse.current / Mouse.position / Mouse.leftButton 不全。");
                _disabled = true;
                return;
            }

            // ReadValue() 在 InputControl<TValue> 上是泛型方法,但 Vector2Control 直接实现 InputControl<Vector2>,
            // 它有非泛型 object ReadValueAsObject() 重载;用 Vector2Control.ReadValue 也可以。
            // 这里取 InputControl<Vector2>.ReadValue()(GetMethod 返回的 generic 实参已具化为 Vector2)。
            var inputCtrlGeneric = Type.GetType("UnityEngine.InputSystem.InputControl`1, Unity.InputSystem", false);
            if (inputCtrlGeneric != null)
            {
                var inputCtrlVec2 = inputCtrlGeneric.MakeGenericType(typeof(Vector2));
                _positionReadValueMethod = inputCtrlVec2.GetMethod("ReadValue", BindingFlags.Public | BindingFlags.Instance);
            }
            // 兜底:从具体的 Vector2Control 类型上找 ReadValue
            if (_positionReadValueMethod == null)
            {
                var vec2CtrlType = Type.GetType("UnityEngine.InputSystem.Controls.Vector2Control, Unity.InputSystem", false);
                if (vec2CtrlType != null)
                {
                    _positionReadValueMethod = vec2CtrlType.GetMethod("ReadValue", BindingFlags.Public | BindingFlags.Instance);
                }
            }
            if (_positionReadValueMethod == null)
            {
                Log.Warning("Vector2Control.ReadValue 未解析,鼠标位置读取不可用。");
                _disabled = true;
                return;
            }

            // ButtonControl.isPressed
            var buttonControlType = Type.GetType("UnityEngine.InputSystem.Controls.ButtonControl, Unity.InputSystem", false);
            if (buttonControlType != null)
            {
                _isPressedProp = buttonControlType.GetProperty("isPressed", BindingFlags.Public | BindingFlags.Instance);
            }
            if (_isPressedProp == null)
            {
                Log.Warning("ButtonControl.isPressed 未解析,鼠标按键读取不可用。");
                _disabled = true;
                return;
            }

            Log.Info("InputSystem mouse probe armed.");
        }
    }
}
