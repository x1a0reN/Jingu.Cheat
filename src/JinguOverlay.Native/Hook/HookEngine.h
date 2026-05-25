#pragma once
#ifndef JINGU_HOOK_ENGINE_H
#define JINGU_HOOK_ENGINE_H

#include <cstdint>
#include <atomic>
#include <dxgi.h>
#include <Windows.h>

// 前向声明
class SharedMemoryReader;

/// @file HookEngine.h
/// @brief DX11 Hook 引擎接口声明
///
/// 使用 kiero2 定位 SwapChain 虚函数表，
/// 使用 MinHook 安装 Present 和 ResizeBuffers 钩子。

class HookEngine
{
public:
    /// @brief Hook 引擎内部状态
    enum class EngineState : uint32_t
    {
        Uninitialized = 0,  ///< 未初始化
        Installing,         ///< 正在定位 SwapChain / 安装 Hook
        Ready,              ///< Hook 安装完成，就绪
        Error,              ///< 发生错误
        UnsupportedApi,     ///< 不支持的渲染 API（超时未找到 SwapChain）
        Disabled            ///< 已禁用（异常恢复后）
    };

    HookEngine() = default;
    ~HookEngine();

    /// @brief 初始化 Hook 引擎
    /// 初始化 MinHook，启动后台线程使用 kiero2 轮询定位 SwapChain vTable
    /// @param reader 共享内存读取器指针，用于报告状态变化
    /// @return true 表示初始化成功启动（后台线程已创建）
    bool Initialize(SharedMemoryReader* reader);

    /// @brief 关闭 Hook 引擎，移除所有钩子
    void Shutdown();

    /// @brief 获取当前 Hook 状态
    /// @return true 表示 Hook 已成功安装
    bool IsHooked() const;

    /// @brief 获取引擎当前状态
    EngineState GetState() const;

    /// @brief 获取 SwapChain 虚函数表
    /// @return 虚函数表指针数组，未定位成功时返回 nullptr
    void** GetSwapChainVTable() const;

    /// @brief 获取 SwapChain 虚函数表大小
    size_t GetSwapChainVTableSize() const;

private:
    /// @brief 后台轮询线程入口
    static DWORD WINAPI LocateThreadProc(LPVOID param);

    /// @brief 执行 SwapChain 定位逻辑
    void LocateSwapChain();

    /// @brief 安装 Present 和 ResizeBuffers Hook
    /// 在 LocateSwapChain 成功定位虚函数表后调用
    /// @return true 表示 Hook 安装并启用成功
    bool InstallHooks();

    // 状态
    std::atomic<EngineState> m_state{ EngineState::Uninitialized };
    std::atomic<bool> m_hooked{ false };
    std::atomic<bool> m_shutdownRequested{ false };

    // 共享内存读取器（用于报告状态）
    SharedMemoryReader* m_reader = nullptr;

    // 后台线程句柄
    HANDLE m_locateThread = nullptr;

    // MinHook 是否已初始化
    bool m_minhookInitialized = false;

    // SwapChain 虚函数表（由 kiero2 定位）
    void** m_swapChainVTable = nullptr;
    size_t m_swapChainVTableSize = 0;
};

#endif // JINGU_HOOK_ENGINE_H
