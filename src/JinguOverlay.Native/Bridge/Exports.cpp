#include "Exports.h"
#include "SharedBlock.h"
#include "SharedMemoryReader.h"
#include "Hook/HookEngine.h"

#include <Windows.h>
#include <atomic>

// ─────────────────────────────────────────────
// DLL 导出函数实现
// 使用静态全局实例（每进程仅一个 Overlay）
// ─────────────────────────────────────────────

/// 初始化状态标志，防止重复初始化
static std::atomic<bool> g_initialized{ false };

/// 全局 SharedMemoryReader 实例
static SharedMemoryReader g_sharedMemoryReader;

/// 全局 HookEngine 实例
static HookEngine g_hookEngine;

/// Shutdown 超时时间（毫秒）— 需求 9.5 要求 3 秒内完成
static constexpr DWORD SHUTDOWN_TIMEOUT_MS = 3000;

// ─────────────────────────────────────────────
// 错误码定义
// ─────────────────────────────────────────────

static constexpr int INIT_SUCCESS              = 0;
static constexpr int INIT_ERR_ALREADY_INIT     = 1;  ///< 已经初始化过
static constexpr int INIT_ERR_NULL_PTR         = 2;  ///< 共享内存指针为空
static constexpr int INIT_ERR_SIZE_TOO_SMALL   = 3;  ///< 共享内存大小不足
static constexpr int INIT_ERR_READER_INIT      = 4;  ///< SharedMemoryReader 初始化失败
static constexpr int INIT_ERR_HOOK_INIT        = 5;  ///< HookEngine 初始化失败

extern "C" {

JINGU_API int __cdecl JinguOverlay_Init(void* sharedMemPtr, uint32_t sharedMemSize)
{
    // 防止重复初始化
    bool expected = false;
    if (!g_initialized.compare_exchange_strong(expected, true))
        return INIT_ERR_ALREADY_INIT;

    // 1. 验证共享内存指针非空
    if (sharedMemPtr == nullptr)
    {
        g_initialized.store(false);
        return INIT_ERR_NULL_PTR;
    }

    // 2. 验证共享内存大小满足最低要求
    if (sharedMemSize < OVERLAY_TOTAL_SIZE)
    {
        g_initialized.store(false);
        return INIT_ERR_SIZE_TOO_SMALL;
    }

    // 3. 初始化 SharedMemoryReader（验证 magic、version 等）
    if (!g_sharedMemoryReader.Initialize(sharedMemPtr, sharedMemSize))
    {
        g_initialized.store(false);
        return INIT_ERR_READER_INIT;
    }

    // 4. 初始化 HookEngine（启动后台线程定位 SwapChain 并安装 Hook）
    if (!g_hookEngine.Initialize(&g_sharedMemoryReader))
    {
        g_initialized.store(false);
        return INIT_ERR_HOOK_INIT;
    }

    return INIT_SUCCESS;
}

JINGU_API void __cdecl JinguOverlay_Shutdown()
{
    // 未初始化时直接返回
    if (!g_initialized.load())
        return;

    // 按逆序释放资源（需求 9.5：3 秒超时）
    // 逆序：先关闭 HookEngine（移除 Hook、释放 D3D11 资源），再清理 SharedMemoryReader

    // 1. 关闭 HookEngine
    //    HookEngine::Shutdown 内部会：
    //    - 请求后台线程停止并等待（5 秒超时）
    //    - 禁用所有 Hook (MH_DisableHook)
    //    - 关闭 OverlayRenderer（释放 D3D11 资源）
    //    - 释放虚函数表副本
    //    - 反初始化 MinHook (MH_Uninitialize)
    g_hookEngine.Shutdown();

    // 2. 清理 SharedMemoryReader 状态
    //    SharedMemoryReader 不持有分配的内存（内存由 C# 端管理），
    //    只需重置内部指针即可
    g_sharedMemoryReader = SharedMemoryReader();

    // 3. 标记为未初始化
    g_initialized.store(false);
}

JINGU_API uint32_t __cdecl JinguOverlay_GetState()
{
    // 未初始化时返回 State_Uninitialized
    if (!g_initialized.load())
        return State_Uninitialized;

    // 将 HookEngine 内部状态映射到 RenderState 枚举
    HookEngine::EngineState engineState = g_hookEngine.GetState();

    switch (engineState)
    {
    case HookEngine::EngineState::Uninitialized:
        return State_Uninitialized;
    case HookEngine::EngineState::Installing:
        return State_HookInstalling;
    case HookEngine::EngineState::Ready:
        return State_Ready;
    case HookEngine::EngineState::Error:
        return State_Error;
    case HookEngine::EngineState::UnsupportedApi:
        return State_UnsupportedApi;
    case HookEngine::EngineState::Disabled:
        return State_Disabled;
    default:
        return State_Uninitialized;
    }
}

} // extern "C"
