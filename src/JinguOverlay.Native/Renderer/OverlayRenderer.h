#pragma once
#ifndef JINGU_OVERLAY_RENDERER_H
#define JINGU_OVERLAY_RENDERER_H

#include <d3d11.h>
#include <cstdint>

// 前向声明
class SharedMemoryReader;

/// @file OverlayRenderer.h
/// @brief DX11 Overlay 纹理渲染器接口声明
///
/// 在 Present 回调中将共享内存中的 BGRA 纹理
/// 以 alpha 混合方式绘制到游戏 backbuffer 上。

class OverlayRenderer
{
public:
    OverlayRenderer() = default;
    ~OverlayRenderer() = default;

    /// @brief 设置共享内存读取器引用
    /// @param reader SharedMemoryReader 指针（生命周期由调用者管理）
    void SetSharedMemoryReader(SharedMemoryReader* reader);

    /// @brief Present 回调入口
    /// @param swapChain 当前 SwapChain 指针
    void OnPresent(IDXGISwapChain* swapChain);

    /// @brief ResizeBuffers 回调，释放 backbuffer 相关资源
    void OnResize();

    /// @brief 关闭渲染器，释放所有 D3D11 资源
    void Shutdown();

private:
    bool EnsureDevice(IDXGISwapChain* swapChain);
    bool EnsureBackbuffer(IDXGISwapChain* swapChain);
    bool EnsurePipeline();
    bool UpdateTexture();
    void Draw();
    void SaveState();
    void RestoreState();
    void ReleaseAll();

    // GPU 渲染状态保存/恢复结构
    struct SavedRenderState {
        ID3D11RenderTargetView* rtvs[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT];
        ID3D11DepthStencilView* dsv;
        ID3D11BlendState* blendState;
        float blendFactor[4];
        UINT sampleMask;
        ID3D11DepthStencilState* depthStencilState;
        UINT stencilRef;
        ID3D11RasterizerState* rasterizerState;
        D3D11_VIEWPORT viewports[D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE];
        UINT viewportCount;
        ID3D11VertexShader* vs;
        ID3D11PixelShader* ps;
        ID3D11InputLayout* inputLayout;
        D3D11_PRIMITIVE_TOPOLOGY topology;
        ID3D11Buffer* vertexBuffers[1];
        UINT strides[1];
        UINT offsets[1];
        ID3D11ShaderResourceView* psSrvs[2];
        ID3D11SamplerState* psSamplers[1];
        ID3D11Buffer* psConstantBuffers[1];
    };

    SavedRenderState m_savedState = {};

    // D3D11 设备与上下文
    ID3D11Device*           m_device = nullptr;
    ID3D11DeviceContext*    m_context = nullptr;
    ID3D11RenderTargetView* m_rtv = nullptr;

    // Overlay 纹理资源
    ID3D11Texture2D*          m_overlayTexture = nullptr;
    ID3D11ShaderResourceView* m_overlaySrv = nullptr;

    // 管线状态对象
    ID3D11VertexShader*     m_vertexShader = nullptr;
    ID3D11PixelShader*      m_pixelShader = nullptr;
    ID3D11InputLayout*      m_inputLayout = nullptr;
    ID3D11Buffer*           m_vertexBuffer = nullptr;
    ID3D11BlendState*       m_blendState = nullptr;
    ID3D11SamplerState*     m_sampler = nullptr;

    // 共享内存读取器
    SharedMemoryReader* m_reader = nullptr;

    // 纹理状态跟踪
    uint32_t m_textureWidth = 0;   ///< 当前纹理宽度
    uint32_t m_textureHeight = 0;  ///< 当前纹理高度
    uint32_t m_lastFrameSeq = 0;   ///< 上次上传的帧序列号
    bool     m_textureValid = false; ///< 纹理是否包含有效数据

    uint32_t m_backbufferFailCount = 0;
    bool     m_pipelineReady = false;
};

#endif // JINGU_OVERLAY_RENDERER_H
