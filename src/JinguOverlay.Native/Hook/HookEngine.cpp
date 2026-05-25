#include "HookEngine.h"
#include "Bridge/SharedMemoryReader.h"
#include "Bridge/SharedBlock.h"
#include "Renderer/OverlayRenderer.h"

#include <MinHook.h>
#include "kiero.hpp"
#include "kiero_d3d11.hpp"

// kiero2 的模板特化定义在 kiero_d3d11.cpp 中，这里声明 extern 避免重复实例化
extern template kiero::Error kiero::locate<kiero::Implementation_D3D11>(void*, void*);

#include <vector>
#include <chrono>
#include <thread>

// ─────────────────────────────────────────────
// 常量定义
// ─────────────────────────────────────────────

/// 轮询间隔（毫秒）
static constexpr DWORD POLL_INTERVAL_MS = 500;

/// 超时时间（毫秒）
static constexpr DWORD LOCATE_TIMEOUT_MS = 20000;

/// SwapChain 虚函数表最少需要验证的条目数（索引 0-13）
static constexpr size_t MIN_VTABLE_ENTRIES = 14;

/// SwapChain vTable 索引
static constexpr size_t VTABLE_INDEX_PRESENT = 8;
static constexpr size_t VTABLE_INDEX_RESIZE_BUFFERS = 13;

// ─────────────────────────────────────────────
// 函数指针类型定义
// ─────────────────────────────────────────────

/// Present 原始函数签名
typedef HRESULT(STDMETHODCALLTYPE* PFN_Present)(IDXGISwapChain* pSwapChain, UINT SyncInterval, UINT Flags);

/// ResizeBuffers 原始函数签名
typedef HRESULT(STDMETHODCALLTYPE* PFN_ResizeBuffers)(IDXGISwapChain* pSwapChain, UINT BufferCount, UINT Width, UINT Height, DXGI_FORMAT NewFormat, UINT SwapChainFlags);

// ─────────────────────────────────────────────
// 静态全局变量（供 detour 函数访问）
// ─────────────────────────────────────────────

/// 原始 Present 函数指针
static PFN_Present g_originalPresent = nullptr;

/// 原始 ResizeBuffers 函数指针
static PFN_ResizeBuffers g_originalResizeBuffers = nullptr;

/// 全局 OverlayRenderer 实例（供 detour 函数调用）
static OverlayRenderer g_overlayRenderer;

/// Overlay 禁用标志：SEH 异常触发后永久跳过 Overlay 渲染逻辑
static bool g_overlayDisabled = false;

/// 共享内存读取器指针（供 detour 函数报告状态）
static SharedMemoryReader* g_sharedReader = nullptr;

// ─────────────────────────────────────────────
// Detour 函数
// ─────────────────────────────────────────────

/// @brief Present Hook 回调
/// 在调用原始 Present 之前执行 Overlay 渲染。
/// 使用 SEH __try/__except 保护，异常时禁用 Hook 并恢复原始指针。
static HRESULT STDMETHODCALLTYPE Detour_Present(IDXGISwapChain* pSwapChain, UINT SyncInterval, UINT Flags)
{
    if (!g_overlayDisabled)
    {
        __try
        {
            g_overlayRenderer.OnPresent(pSwapChain);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            // SEH 异常捕获：永久禁用 Overlay 渲染
            g_overlayDisabled = true;

            // 500ms 内禁用所有 Hook
            MH_DisableHook(MH_ALL_HOOKS);

            // 通过共享内存报告 State_Disabled
            if (g_sharedReader)
                g_sharedReader->SetState(State_Disabled);
        }
    }

    // 原始 Present 必须始终被调用，确保游戏渲染管线正常继续
    return g_originalPresent(pSwapChain, SyncInterval, Flags);
}

/// @brief ResizeBuffers Hook 回调
/// 在调用原始 ResizeBuffers 之前释放 backbuffer 相关资源。
/// 使用 SEH __try/__except 保护，异常时禁用 Hook 并恢复原始指针。
static HRESULT STDMETHODCALLTYPE Detour_ResizeBuffers(IDXGISwapChain* pSwapChain, UINT BufferCount, UINT Width, UINT Height, DXGI_FORMAT NewFormat, UINT SwapChainFlags)
{
    if (!g_overlayDisabled)
    {
        __try
        {
            g_overlayRenderer.OnResize();
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            // SEH 异常捕获：永久禁用 Overlay 渲染
            g_overlayDisabled = true;

            // 500ms 内禁用所有 Hook
            MH_DisableHook(MH_ALL_HOOKS);

            // 通过共享内存报告 State_Disabled
            if (g_sharedReader)
                g_sharedReader->SetState(State_Disabled);
        }
    }

    // 原始 ResizeBuffers 必须始终被调用，确保缓冲区重建正常完成
    return g_originalResizeBuffers(pSwapChain, BufferCount, Width, Height, NewFormat, SwapChainFlags);
}

// ─────────────────────────────────────────────
// HookEngine 实现
// ─────────────────────────────────────────────

HookEngine::~HookEngine()
{
    Shutdown();
}

bool HookEngine::Initialize(SharedMemoryReader* reader)
{
    // 防止重复初始化
    EngineState expected = EngineState::Uninitialized;
    if (!m_state.compare_exchange_strong(expected, EngineState::Installing))
        return false;

    m_reader = reader;

    // 设置全局共享内存读取器指针，供 detour 函数访问
    g_sharedReader = reader;

    // 将共享内存读取器传递给 OverlayRenderer，用于纹理上传
    g_overlayRenderer.SetSharedMemoryReader(reader);

    // 1. 初始化 MinHook
    MH_STATUS mhStatus = MH_Initialize();
    if (mhStatus != MH_OK)
    {
        // MinHook 初始化失败，报告错误状态
        m_state.store(EngineState::Error);
        if (m_reader)
            m_reader->SetState(State_Error);
        return false;
    }
    m_minhookInitialized = true;

    // 2. 启动后台线程轮询定位 SwapChain
    m_shutdownRequested.store(false);
    m_locateThread = CreateThread(
        nullptr,            // 默认安全属性
        0,                  // 默认栈大小
        LocateThreadProc,   // 线程入口
        this,               // 参数
        0,                  // 立即运行
        nullptr             // 不需要线程 ID
    );

    if (m_locateThread == nullptr)
    {
        m_state.store(EngineState::Error);
        if (m_reader)
            m_reader->SetState(State_Error);
        return false;
    }

    // 通过共享内存报告 HookInstalling 状态
    if (m_reader)
        m_reader->SetState(State_HookInstalling);

    return true;
}

void HookEngine::Shutdown()
{
    // 请求后台线程停止
    m_shutdownRequested.store(true);

    // 等待后台线程结束
    if (m_locateThread != nullptr)
    {
        WaitForSingleObject(m_locateThread, 5000);
        CloseHandle(m_locateThread);
        m_locateThread = nullptr;
    }

    // 禁用所有 Hook
    if (m_hooked.load())
    {
        MH_DisableHook(MH_ALL_HOOKS);
        m_hooked.store(false);
    }

    // 关闭 OverlayRenderer
    g_overlayRenderer.Shutdown();

    // 释放虚函数表副本
    if (m_swapChainVTable != nullptr)
    {
        delete[] m_swapChainVTable;
        m_swapChainVTable = nullptr;
        m_swapChainVTableSize = 0;
    }

    // 反初始化 MinHook
    if (m_minhookInitialized)
    {
        MH_Uninitialize();
        m_minhookInitialized = false;
    }

    // 清除原始函数指针
    g_originalPresent = nullptr;
    g_originalResizeBuffers = nullptr;

    // 清除全局状态
    g_sharedReader = nullptr;
    g_overlayDisabled = false;

    m_state.store(EngineState::Uninitialized);
}

bool HookEngine::IsHooked() const
{
    return m_hooked.load();
}

HookEngine::EngineState HookEngine::GetState() const
{
    return m_state.load();
}

void** HookEngine::GetSwapChainVTable() const
{
    return m_swapChainVTable;
}

size_t HookEngine::GetSwapChainVTableSize() const
{
    return m_swapChainVTableSize;
}

// ─────────────────────────────────────────────
// 后台线程
// ─────────────────────────────────────────────

DWORD WINAPI HookEngine::LocateThreadProc(LPVOID param)
{
    auto* self = static_cast<HookEngine*>(param);
    self->LocateSwapChain();
    return 0;
}

void HookEngine::LocateSwapChain()
{
    auto startTime = std::chrono::steady_clock::now();

    while (!m_shutdownRequested.load())
    {
        // 检查是否超时
        auto elapsed = std::chrono::steady_clock::now() - startTime;
        auto elapsedMs = std::chrono::duration_cast<std::chrono::milliseconds>(elapsed).count();

        if (elapsedMs >= LOCATE_TIMEOUT_MS)
        {
            // 20 秒超时，设置 UnsupportedApi 状态
            m_state.store(EngineState::UnsupportedApi);
            if (m_reader)
                m_reader->SetState(State_UnsupportedApi);
            return;
        }

        // 使用 kiero2 尝试定位 DX11 SwapChain 虚函数表
        kiero::D3D11Output output{};
        kiero::Error err = kiero::locate<kiero::Implementation_D3D11>(nullptr, &output);

        if (err == kiero::Error_Nil)
        {
            // 定位成功，验证虚函数表索引 0-13 非空
            if (output.swapchain_methods.size() >= MIN_VTABLE_ENTRIES)
            {
                bool allValid = true;
                for (size_t i = 0; i < MIN_VTABLE_ENTRIES; ++i)
                {
                    if (output.swapchain_methods[i] == nullptr)
                    {
                        allValid = false;
                        break;
                    }
                }

                if (allValid)
                {
                    // 虚函数表验证通过，保存副本
                    size_t vtableSize = output.swapchain_methods.size();
                    void** vtableCopy = new void*[vtableSize];
                    for (size_t i = 0; i < vtableSize; ++i)
                    {
                        vtableCopy[i] = output.swapchain_methods[i];
                    }

                    m_swapChainVTable = vtableCopy;
                    m_swapChainVTableSize = vtableSize;

                    // 定位成功，安装 Hook
                    InstallHooks();
                    return;
                }
            }
        }

        // 等待 500ms 后重试
        Sleep(POLL_INTERVAL_MS);
    }
}

// ─────────────────────────────────────────────
// Hook 安装
// ─────────────────────────────────────────────

bool HookEngine::InstallHooks()
{
    // 1. 安装 Present Hook (vTable[8])
    MH_STATUS status = MH_CreateHook(
        m_swapChainVTable[VTABLE_INDEX_PRESENT],
        reinterpret_cast<void*>(&Detour_Present),
        reinterpret_cast<void**>(&g_originalPresent)
    );

    if (status != MH_OK)
    {
        m_state.store(EngineState::Error);
        if (m_reader)
            m_reader->SetState(State_Error);
        return false;
    }

    // 2. 安装 ResizeBuffers Hook (vTable[13])
    status = MH_CreateHook(
        m_swapChainVTable[VTABLE_INDEX_RESIZE_BUFFERS],
        reinterpret_cast<void*>(&Detour_ResizeBuffers),
        reinterpret_cast<void**>(&g_originalResizeBuffers)
    );

    if (status != MH_OK)
    {
        m_state.store(EngineState::Error);
        if (m_reader)
            m_reader->SetState(State_Error);
        return false;
    }

    // 3. 启用所有 Hook
    status = MH_EnableHook(MH_ALL_HOOKS);

    if (status != MH_OK)
    {
        m_state.store(EngineState::Error);
        if (m_reader)
            m_reader->SetState(State_Error);
        return false;
    }

    // 4. Hook 安装成功
    m_hooked.store(true);
    m_state.store(EngineState::Ready);

    if (m_reader)
        m_reader->SetState(State_Ready);

    return true;
}
