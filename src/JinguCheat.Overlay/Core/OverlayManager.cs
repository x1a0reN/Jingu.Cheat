using System;
using System.IO;
using JinguCheat.Overlay.Bootstrap;
using JinguCheat.Overlay.Bridge;
using JinguCheat.Overlay.Input;
using JinguCheat.Overlay.Rendering;

namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// Overlay 系统协调器。
    /// 负责协调 Web 渲染、共享内存、Native DLL 交互。
    /// 初始化顺序：SharedMemoryBridge → Native DLL → WebRenderEngine → InputRouter → HotkeySystem
    /// 释放顺序（逆序）：HotkeySystem → InputRouter → WebRenderEngine → Native DLL → SharedMemoryBridge
    /// </summary>
    public class OverlayManager : IOverlayManager
    {
        private static readonly TaggedLogger Logger = new TaggedLogger("OverlayManager");

        // 子系统实例
        private SharedMemoryBridge _sharedMemory;
        private WebRenderEngine _webEngine;
        private InputRouter _inputRouter;
        private HotkeySystem _hotkeySystem;
        private InputMmfWriter _inputWriter;
        private GameInputHook _inputHook;
        private KeyboardMmfWriter _keyboardWriter;
        private GameKeyboardHook _keyboardHook;

        // 状态标志
        private bool _initialized;
        private bool _disposed;
        private bool _nativeLoaded;

        /// <summary>Overlay 当前是否可见</summary>
        public bool IsVisible { get; private set; }

        /// <summary>
        /// 初始化所有子系统。
        /// 按顺序：SharedMemoryBridge → Native DLL → WebRenderEngine → InputRouter → HotkeySystem
        /// </summary>
        /// <param name="pluginDirectory">插件所在目录路径</param>
        /// <returns>初始化是否成功</returns>
        public bool Initialize(string pluginDirectory)
        {
            if (_initialized)
                return true;

            if (string.IsNullOrEmpty(pluginDirectory))
            {
                Logger?.LogError("[OverlayManager] pluginDirectory 为空，无法初始化。");
                return false;
            }

            try
            {
                // 1. 初始化 SharedMemoryBridge — 分配双缓冲共享内存
                _sharedMemory = new SharedMemoryBridge();
                if (!_sharedMemory.Initialize(1920, 1080))
                {
                    Logger?.LogError("[OverlayManager] SharedMemoryBridge 初始化失败，共享内存分配失败。");
                    return false;
                }
                Logger?.LogInfo("[OverlayManager] SharedMemoryBridge 初始化成功。");

                // 2. 加载 Native DLL — 通过 P/Invoke 调用 JinguOverlay_Init
                if (!NativeOverlay.TryInit(_sharedMemory.GetPointer(), _sharedMemory.TotalSize, out int errorCode))
                {
                    Logger?.LogError($"[OverlayManager] Native DLL 初始化失败，错误码: {errorCode}");
                    // 降级运行：无 Native 渲染，但不阻止其他子系统初始化
                    _nativeLoaded = false;
                }
                else
                {
                    _nativeLoaded = true;
                    Logger?.LogInfo("[OverlayManager] Native DLL 初始化成功。");
                }

                // 3. 初始化 WebRenderEngine — 加载 HTML 并设置离屏渲染。
                //    用 try/catch 包住整段：CefSharp 拉了一坨依赖（System.Drawing.Common 等），
                //    在 Unity China 精简运行时上类型加载有概率失败。失败时丢弃 Web 引擎，
                //    其它子系统继续可用。
                try
                {
                    _webEngine = new WebRenderEngine();
                    var htmlPath = Path.Combine(pluginDirectory, "WebUI", "Overlay.html");
                    if (!_webEngine.Initialize(htmlPath, 1920, 1080))
                    {
                        Logger?.LogError("[OverlayManager] WebRenderEngine 初始化失败。");
                    }
                    else
                    {
                        Logger?.LogInfo("[OverlayManager] WebRenderEngine 初始化成功。");
                    }
                }
                catch (Exception webEx)
                {
                    Logger?.LogError("[OverlayManager] WebRenderEngine 加载异常（CefSharp 依赖可能缺失），降级运行: ["
                        + webEx.GetType().Name + "] " + webEx.Message);
                    _webEngine = null;
                }

                // 4. 初始化 InputRouter — 创建输入路由器
                int toggleKeyCode = (int)GetToggleKeyCode();
                _inputRouter = new InputRouter(_webEngine, toggleKeyCode);
                // 设置面板矩形：右侧 30% 宽度，全屏高度
                float panelWidth = 1920 * 0.3f;
                _inputRouter.SetOverlayRect(1920 - panelWidth, 0, 1920, 1080);
                Logger?.LogInfo("[OverlayManager] InputRouter 初始化成功。");

                // 5. 跨进程鼠标 IPC（写端） —— LowLevelMouseHook 已禁用
                //
                // 历史背景：曾用 SetWindowsHookEx(WH_MOUSE_LL) 在游戏进程内拦截鼠标，
                // 命中 panel 矩形时把事件喂给 InputMmf。该方案在某些场景下会导致：
                //   - Alt+Tab 切屏时整个系统输入队列冻结（hook 回调超过 LowLevelHooksTimeout 默认 300ms）
                //   - 全屏游戏 / Raw Input 路径下根本拿不到事件
                //
                // 现改用：JinguCheatComponent.PollUnityMouse 在 Unity 主线程 poll
                // UnityEngine.Input.mousePosition / GetMouseButton，写入同一 InputMmfWriter。
                // 这条链路完全不动 Win32 钩子，没有 Alt+Tab 死锁风险。
                try
                {
                    _inputWriter = new InputMmfWriter();
                    if (_inputWriter.Open())
                    {
                        Logger?.LogInfo("[OverlayManager] 鼠标 IPC 写端就绪（Unity polling 喂事件,无 Win32 hook）。");
                    }
                    else
                    {
                        Logger?.LogWarning("[OverlayManager] 鼠标 IPC MMF 创建失败，鼠标交互不可用。");
                    }
                }
                catch (Exception inputEx)
                {
                    Logger?.LogError("[OverlayManager] 鼠标 IPC 初始化失败: ["
                        + inputEx.GetType().Name + "] " + inputEx.Message);
                }

                // 5.b 跨进程键盘 IPC —— LowLevelKeyboardHook 同样禁用
                // 改由 JinguCheatComponent.OnGUI 通过 IMGUI Event.current 拿键盘事件后
                // 喂到 KeyboardMmfWriter（PollUnityKeyboard 路径）。
                try
                {
                    _keyboardWriter = new KeyboardMmfWriter();
                    if (_keyboardWriter.Open())
                    {
                        Logger?.LogInfo("[OverlayManager] 键盘 IPC 写端就绪（IMGUI Event 喂事件,无 Win32 hook）。");
                    }
                    else
                    {
                        Logger?.LogWarning("[OverlayManager] 键盘 IPC MMF 创建失败，键盘输入不可用。");
                    }
                }
                catch (Exception kbEx)
                {
                    Logger?.LogError("[OverlayManager] 键盘 IPC 初始化失败: ["
                        + kbEx.GetType().Name + "] " + kbEx.Message);
                }

                // 6. HotkeySystem 由外部 Component 注入
                Logger?.LogInfo("[OverlayManager] 所有子系统初始化完成。");

                _initialized = true;
                return true;
            }
            catch (Exception ex)
            {
                Logger?.LogError($"[OverlayManager] 初始化过程中发生异常: [{ex.GetType().Name}] {ex.Message}");
                Logger?.LogError(ex.StackTrace);
                return false;
            }
        }

        /// <summary>
        /// 设置热键系统实例（由 JinguCheatPlugin 注入）。
        /// </summary>
        /// <param name="hotkeySystem">已初始化的热键系统</param>
        public void SetHotkeySystem(HotkeySystem hotkeySystem)
        {
            _hotkeySystem = hotkeySystem;
        }

        /// <summary>
        /// 切换 Overlay 显示/隐藏状态。
        /// 发送 Show/Hide 命令到共享内存，并通知 Web 引擎。
        /// </summary>
        /// <param name="visible">是否可见</param>
        public void SetVisible(bool visible)
        {
            if (IsVisible == visible)
                return;

            IsVisible = visible;

            // 发送 Show/Hide 命令到 Native 端
            if (_sharedMemory != null)
            {
                _sharedMemory.SetCommand(visible ? OverlayCommand.Show : OverlayCommand.Hide);
            }

            // 更新 InputRouter 的可见状态
            if (_inputRouter != null)
            {
                _inputRouter.IsVisible = visible;
            }

            Logger?.LogInfo($"[OverlayManager] Overlay 可见性切换为: {(visible ? "显示" : "隐藏")}");
        }

        /// <summary>
        /// 每帧更新，由 Unity Update 驱动。
        /// 流程：检查热键 → 更新 Web 引擎 → 写入共享内存
        /// </summary>
        public void UpdateFrame()
        {
            if (!_initialized || _disposed)
                return;

            try
            {
                // 1. 检查热键：通过 HotkeySystem 检测 Toggle 按键
                if (_hotkeySystem != null && _hotkeySystem.IsTogglePressed())
                {
                    SetVisible(!IsVisible);
                }

                // 2. 如果可见且 Web 引擎有新帧需要更新
                if (IsVisible && _webEngine != null && _webEngine.ShouldUpdateFrame())
                {
                    // 获取帧缓冲区
                    IntPtr frameBuffer = _webEngine.GetFrameBuffer();

                    if (frameBuffer != IntPtr.Zero && _sharedMemory != null)
                    {
                        // 写入共享内存
                        int stride = _webEngine.Width * 4;
                        _sharedMemory.WriteFrame(frameBuffer, _webEngine.Width, _webEngine.Height, stride);

                        // 标记帧已消费
                        _webEngine.MarkFrameConsumed();
                    }
                }

                // 3. 同步 InputRouter 的可见状态
                if (_inputRouter != null)
                {
                    _inputRouter.IsVisible = IsVisible;
                }
            }
            catch (Exception ex)
            {
                Logger?.LogError($"[OverlayManager] UpdateFrame 异常: [{ex.GetType().Name}] {ex.Message}");
            }
        }

        /// <summary>
        /// 获取 InputRouter 实例（供外部进行输入事件处理）。
        /// </summary>
        public InputRouter GetInputRouter() => _inputRouter;

        /// <summary>
        /// 获取跨进程鼠标 IPC 写端（供 JinguCheatComponent 的 Unity 鼠标 polling 兜底使用）。
        /// LowLevelMouseHook 在 Raw Input / 独占全屏游戏中可能不工作，
        /// 由调用方在 Unity Update 内 poll Input.mousePosition 喂事件。
        /// </summary>
        internal InputMmfWriter GetInputMmfWriter() => _inputWriter;

        /// <summary>
        /// 获取跨进程键盘 IPC 写端（供 JinguCheatComponent 的 IMGUI 键盘事件兜底使用）。
        /// LowLevelKeyboardHook 在某些游戏环境下不工作时，由 OnGUI 的 Event.current 喂事件。
        /// </summary>
        internal KeyboardMmfWriter GetKeyboardMmfWriter() => _keyboardWriter;

        /// <summary>
        /// 释放所有子系统资源（逆序）。
        /// 顺序：HotkeySystem → InputRouter → WebRenderEngine → Native DLL → SharedMemoryBridge
        /// 单个资源释放失败不阻塞后续资源释放。
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            Logger?.LogInfo("[OverlayManager] 开始释放子系统资源...");

            // 1. HotkeySystem — 无需特殊释放
            _hotkeySystem = null;

            // 1.5 鼠标 + 键盘钩子 + IPC 写端
            try { _inputHook?.Dispose(); } catch (Exception ex) { Logger?.LogWarning("[OverlayManager] InputHook Dispose 异常: " + ex.Message); }
            _inputHook = null;
            try { _keyboardHook?.Dispose(); } catch (Exception ex) { Logger?.LogWarning("[OverlayManager] KeyboardHook Dispose 异常: " + ex.Message); }
            _keyboardHook = null;
            try { _inputWriter?.Dispose(); } catch (Exception ex) { Logger?.LogWarning("[OverlayManager] InputWriter Dispose 异常: " + ex.Message); }
            _inputWriter = null;
            try { _keyboardWriter?.Dispose(); } catch (Exception ex) { Logger?.LogWarning("[OverlayManager] KeyboardWriter Dispose 异常: " + ex.Message); }
            _keyboardWriter = null;

            // 2. InputRouter — 清除焦点
            try
            {
                _inputRouter?.ClearFocus();
                _inputRouter = null;
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"[OverlayManager] InputRouter 清理异常: {ex.Message}");
            }

            // 3. WebRenderEngine — 释放 CEF 资源
            try
            {
                _webEngine?.Dispose();
                _webEngine = null;
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"[OverlayManager] WebRenderEngine 释放异常: {ex.Message}");
            }

            // 4. Native DLL — 关闭 Hook 和渲染系统
            try
            {
                if (_nativeLoaded)
                {
                    NativeOverlay.Shutdown();
                    _nativeLoaded = false;
                }
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"[OverlayManager] Native DLL 关闭异常: {ex.Message}");
            }

            // 5. SharedMemoryBridge — 释放非托管内存
            try
            {
                _sharedMemory?.Dispose();
                _sharedMemory = null;
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"[OverlayManager] SharedMemoryBridge 释放异常: {ex.Message}");
            }

            Logger?.LogInfo("[OverlayManager] 所有子系统资源释放完成。");
        }

        #region Private Helpers

        /// <summary>
        /// 获取 Toggle 热键的 KeyCode 整数值。
        /// 从 HotkeySystem 获取，若未设置则使用默认 Home 键。
        /// </summary>
        private UnityEngine.KeyCode GetToggleKeyCode()
        {
            if (_hotkeySystem != null)
                return _hotkeySystem.ToggleKey;

            return UnityEngine.KeyCode.Home;
        }

        #endregion
    }
}
