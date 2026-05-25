using System;
using System.Runtime.InteropServices;
using JinguCheat.Overlay.Bootstrap;

namespace JinguCheat.Overlay.Bridge
{
    /// <summary>
    /// JinguOverlay.Native.dll 的 P/Invoke 声明与安全包装。
    /// <para>
    /// 所有导出函数使用 C ABI (CallingConvention.Cdecl)。
    /// 包装方法捕获 DllNotFoundException 和 EntryPointNotFoundException，
    /// 记录错误日志并返回安全默认值，避免异常传播到游戏进程。
    /// </para>
    /// </summary>
    internal static class NativeOverlay
    {
        private const string DllName = "JinguOverlay.Native.dll";

        private static readonly TaggedLogger Logger = new TaggedLogger("NativeOverlay");

        /// <summary>
        /// 指示 Native DLL 是否已成功加载且可用。
        /// 首次调用 TryInit 后根据结果设置，一旦为 false 则不再尝试调用 Native 函数。
        /// </summary>
        public static bool IsAvailable { get; private set; } = true;

        #region P/Invoke 声明

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "JinguOverlay_Init")]
        private static extern int Native_Init(IntPtr sharedMemPtr, uint sharedMemSize);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "JinguOverlay_Shutdown")]
        private static extern void Native_Shutdown();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "JinguOverlay_GetState")]
        private static extern uint Native_GetState();

        #endregion

        #region 安全包装方法

        /// <summary>
        /// 尝试初始化 Overlay 渲染系统。
        /// 捕获 DLL 加载失败和入口点缺失异常，返回 false 而非抛出异常。
        /// </summary>
        /// <param name="sharedMemPtr">共享内存块指针（由 C# 端分配）</param>
        /// <param name="sharedMemSize">共享内存块总大小（字节）</param>
        /// <param name="errorCode">输出错误码，0 表示成功，-1 表示 DLL 不可用</param>
        /// <returns>true 表示初始化成功，false 表示失败</returns>
        public static bool TryInit(IntPtr sharedMemPtr, uint sharedMemSize, out int errorCode)
        {
            errorCode = -1;

            if (!IsAvailable)
            {
                Logger?.LogWarning("[NativeOverlay] DLL 已标记为不可用，跳过 Init 调用。");
                return false;
            }

            try
            {
                errorCode = Native_Init(sharedMemPtr, sharedMemSize);
                return errorCode == 0;
            }
            catch (DllNotFoundException ex)
            {
                IsAvailable = false;
                Logger?.LogError($"[NativeOverlay] DLL 加载失败: {DllName} 未找到。{ex.Message}");
                return false;
            }
            catch (EntryPointNotFoundException ex)
            {
                IsAvailable = false;
                Logger?.LogError($"[NativeOverlay] 入口点 JinguOverlay_Init 未找到: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 安全关闭 Overlay 渲染系统。
        /// DLL 不可用时静默跳过。
        /// </summary>
        public static void Shutdown()
        {
            if (!IsAvailable)
            {
                return;
            }

            try
            {
                Native_Shutdown();
            }
            catch (DllNotFoundException ex)
            {
                IsAvailable = false;
                Logger?.LogError($"[NativeOverlay] DLL 加载失败: {DllName} 未找到。{ex.Message}");
            }
            catch (EntryPointNotFoundException ex)
            {
                IsAvailable = false;
                Logger?.LogError($"[NativeOverlay] 入口点 JinguOverlay_Shutdown 未找到: {ex.Message}");
            }
        }

        /// <summary>
        /// 安全获取当前渲染状态。
        /// DLL 不可用时返回 <see cref="RenderState.Uninitialized"/>。
        /// </summary>
        /// <returns>当前 RenderState 枚举值</returns>
        public static RenderState GetState()
        {
            if (!IsAvailable)
            {
                return RenderState.Uninitialized;
            }

            try
            {
                uint state = Native_GetState();
                return (RenderState)state;
            }
            catch (DllNotFoundException ex)
            {
                IsAvailable = false;
                Logger?.LogError($"[NativeOverlay] DLL 加载失败: {DllName} 未找到。{ex.Message}");
                return RenderState.Uninitialized;
            }
            catch (EntryPointNotFoundException ex)
            {
                IsAvailable = false;
                Logger?.LogError($"[NativeOverlay] 入口点 JinguOverlay_GetState 未找到: {ex.Message}");
                return RenderState.Uninitialized;
            }
        }

        #endregion
    }
}
