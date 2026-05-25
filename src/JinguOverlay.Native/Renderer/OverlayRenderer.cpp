#include "OverlayRenderer.h"
#include "Bridge/SharedMemoryReader.h"
#include "Bridge/SharedBlock.h"

#include <d3dcompiler.h>
#include <cstring>

// ─────────────────────────────────────────────
// 全屏四边形顶点数据
// ─────────────────────────────────────────────

struct OverlayVertex {
    float position[2];  // NDC 坐标
    float uv[2];        // 纹理坐标
};

static const OverlayVertex kFullscreenQuad[6] = {
    {{-1.0f,  1.0f}, {0.0f, 0.0f}},  // 左上
    {{ 1.0f,  1.0f}, {1.0f, 0.0f}},  // 右上
    {{-1.0f, -1.0f}, {0.0f, 1.0f}},  // 左下
    {{ 1.0f,  1.0f}, {1.0f, 0.0f}},  // 右上
    {{ 1.0f, -1.0f}, {1.0f, 1.0f}},  // 右下
    {{-1.0f, -1.0f}, {0.0f, 1.0f}},  // 左下
};

// ─────────────────────────────────────────────
// 内嵌 HLSL 着色器源码
// ─────────────────────────────────────────────

static const char* kVertexShaderSrc = R"(
struct VSInput {
    float2 position : POSITION;
    float2 uv       : TEXCOORD0;
};
struct VSOutput {
    float4 position : SV_POSITION;
    float2 uv       : TEXCOORD0;
};
VSOutput main(VSInput input) {
    VSOutput output;
    output.position = float4(input.position, 0.0, 1.0);
    output.uv = input.uv;
    return output;
}
)";

static const char* kPixelShaderSrc = R"(
Texture2D overlayTexture : register(t0);
SamplerState overlaySampler : register(s0);
struct PSInput {
    float4 position : SV_POSITION;
    float2 uv       : TEXCOORD0;
};
float4 main(PSInput input) : SV_TARGET {
    return overlayTexture.Sample(overlaySampler, input.uv);
}
)";

// ─────────────────────────────────────────────
// OverlayRenderer 实现
// ─────────────────────────────────────────────

void OverlayRenderer::SetSharedMemoryReader(SharedMemoryReader* reader)
{
    m_reader = reader;
}

void OverlayRenderer::OnPresent(IDXGISwapChain* swapChain)
{
    // 1. 检查 visible 标志：隐藏时直接返回（Req 9.2: < 0.1ms 开销）
    if (m_reader == nullptr || !m_reader->IsVisible())
        return;

    // 2. 确保 Device 和 Context 可用
    if (!EnsureDevice(swapChain))
        return;

    // 3. 确保 Backbuffer/RTV 可用
    if (!EnsureBackbuffer(swapChain))
    {
        // Backbuffer 获取失败，递增计数器
        ++m_backbufferFailCount;

        // 连续 60 次失败（约 1 秒@60fps）后标记不可用（Req 3.6）
        if (m_backbufferFailCount >= 60)
        {
            if (m_reader)
                m_reader->SetState(State_Error);
        }
        return;
    }

    // Backbuffer 获取成功，重置失败计数器
    m_backbufferFailCount = 0;

    // 4. 确保渲染管线就绪
    if (!EnsurePipeline())
        return;

    // 5. 更新纹理数据
    UpdateTexture();

    // 6. 纹理不可用时跳过绘制，不修改 GPU 状态（Req 3.5）
    if (!m_textureValid)
        return;

    // 7. 保存当前 GPU 渲染状态
    SaveState();

    // 8. 执行绘制
    Draw();

    // 9. 恢复 GPU 渲染状态
    RestoreState();
}

void OverlayRenderer::OnResize()
{
    // 释放 backbuffer/RTV，下次 Present 时重新获取（Req 2.5）
    if (m_rtv)
    {
        m_rtv->Release();
        m_rtv = nullptr;
    }

    // 重置 backbuffer 失败计数器，resize 后重新开始计数
    m_backbufferFailCount = 0;
}

void OverlayRenderer::Shutdown()
{
    ReleaseAll();
}

// ─────────────────────────────────────────────
// EnsureDevice: 从 SwapChain 获取 Device 和 Context
// ─────────────────────────────────────────────

bool OverlayRenderer::EnsureDevice(IDXGISwapChain* swapChain)
{
    if (m_device != nullptr && m_context != nullptr)
        return true;

    HRESULT hr = swapChain->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&m_device));
    if (FAILED(hr) || m_device == nullptr)
        return false;

    m_device->GetImmediateContext(&m_context);
    if (m_context == nullptr)
    {
        m_device->Release();
        m_device = nullptr;
        return false;
    }

    return true;
}

// ─────────────────────────────────────────────
// EnsureBackbuffer: 获取 backbuffer 并创建 RTV
// ─────────────────────────────────────────────

bool OverlayRenderer::EnsureBackbuffer(IDXGISwapChain* swapChain)
{
    if (m_rtv != nullptr)
        return true;

    ID3D11Texture2D* backbuffer = nullptr;
    HRESULT hr = swapChain->GetBuffer(0, __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&backbuffer));
    if (FAILED(hr) || backbuffer == nullptr)
        return false;

    hr = m_device->CreateRenderTargetView(backbuffer, nullptr, &m_rtv);
    backbuffer->Release();

    if (FAILED(hr) || m_rtv == nullptr)
        return false;

    return true;
}

// ─────────────────────────────────────────────
// EnsurePipeline: 编译着色器、创建管线状态对象
// ─────────────────────────────────────────────

bool OverlayRenderer::EnsurePipeline()
{
    if (m_pipelineReady)
        return true;

    if (m_device == nullptr)
        return false;

    HRESULT hr;

    // 1. 编译顶点着色器
    ID3DBlob* vsBlob = nullptr;
    ID3DBlob* errorBlob = nullptr;
    hr = D3DCompile(kVertexShaderSrc, strlen(kVertexShaderSrc), "OverlayVS", nullptr, nullptr,
                    "main", "vs_4_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &vsBlob, &errorBlob);
    if (errorBlob) errorBlob->Release();
    if (FAILED(hr) || vsBlob == nullptr)
        return false;

    hr = m_device->CreateVertexShader(vsBlob->GetBufferPointer(), vsBlob->GetBufferSize(), nullptr, &m_vertexShader);
    if (FAILED(hr))
    {
        vsBlob->Release();
        return false;
    }

    // 2. 创建 InputLayout
    D3D11_INPUT_ELEMENT_DESC layoutDesc[] = {
        { "POSITION", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 0, D3D11_INPUT_PER_VERTEX_DATA, 0 },
        { "TEXCOORD", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 8, D3D11_INPUT_PER_VERTEX_DATA, 0 },
    };
    hr = m_device->CreateInputLayout(layoutDesc, 2, vsBlob->GetBufferPointer(), vsBlob->GetBufferSize(), &m_inputLayout);
    vsBlob->Release();
    if (FAILED(hr))
        return false;

    // 3. 编译像素着色器
    ID3DBlob* psBlob = nullptr;
    errorBlob = nullptr;
    hr = D3DCompile(kPixelShaderSrc, strlen(kPixelShaderSrc), "OverlayPS", nullptr, nullptr,
                    "main", "ps_4_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &psBlob, &errorBlob);
    if (errorBlob) errorBlob->Release();
    if (FAILED(hr) || psBlob == nullptr)
        return false;

    hr = m_device->CreatePixelShader(psBlob->GetBufferPointer(), psBlob->GetBufferSize(), nullptr, &m_pixelShader);
    psBlob->Release();
    if (FAILED(hr))
        return false;

    // 4. 创建 BlendState (SrcBlend=SRC_ALPHA, DestBlend=INV_SRC_ALPHA)
    D3D11_BLEND_DESC blendDesc = {};
    blendDesc.RenderTarget[0].BlendEnable = TRUE;
    blendDesc.RenderTarget[0].SrcBlend = D3D11_BLEND_SRC_ALPHA;
    blendDesc.RenderTarget[0].DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
    blendDesc.RenderTarget[0].BlendOp = D3D11_BLEND_OP_ADD;
    blendDesc.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
    blendDesc.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
    blendDesc.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD;
    blendDesc.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;

    hr = m_device->CreateBlendState(&blendDesc, &m_blendState);
    if (FAILED(hr))
        return false;

    // 5. 创建 SamplerState (线性过滤，Clamp 寻址)
    D3D11_SAMPLER_DESC samplerDesc = {};
    samplerDesc.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    samplerDesc.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
    samplerDesc.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
    samplerDesc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    samplerDesc.ComparisonFunc = D3D11_COMPARISON_NEVER;
    samplerDesc.MinLOD = 0;
    samplerDesc.MaxLOD = D3D11_FLOAT32_MAX;

    hr = m_device->CreateSamplerState(&samplerDesc, &m_sampler);
    if (FAILED(hr))
        return false;

    // 6. 创建顶点缓冲区
    D3D11_BUFFER_DESC vbDesc = {};
    vbDesc.ByteWidth = sizeof(kFullscreenQuad);
    vbDesc.Usage = D3D11_USAGE_IMMUTABLE;
    vbDesc.BindFlags = D3D11_BIND_VERTEX_BUFFER;

    D3D11_SUBRESOURCE_DATA vbData = {};
    vbData.pSysMem = kFullscreenQuad;

    hr = m_device->CreateBuffer(&vbDesc, &vbData, &m_vertexBuffer);
    if (FAILED(hr))
        return false;

    m_pipelineReady = true;
    return true;
}

// ─────────────────────────────────────────────
// UpdateTexture: 从共享内存读取帧数据，上传到 D3D11 纹理
// ─────────────────────────────────────────────

bool OverlayRenderer::UpdateTexture()
{
    if (m_reader == nullptr || m_device == nullptr || m_context == nullptr)
        return m_textureValid;

    // 从共享内存读取帧数据
    const uint8_t* frameData = nullptr;
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t stride = 0;

    // ReadFrame 内部已做帧序列号比较，相同则返回 false（无新帧）
    if (!m_reader->ReadFrame(&frameData, &width, &height, &stride))
    {
        // 无新帧，保持当前纹理状态
        return m_textureValid;
    }

    // 帧数据有效性检查
    if (frameData == nullptr || width == 0 || height == 0 || stride == 0)
        return m_textureValid;

    // 检查纹理是否需要重建（分辨率变化）
    if (m_overlayTexture != nullptr && (m_textureWidth != width || m_textureHeight != height))
    {
        // 分辨率变化，释放旧纹理和 SRV
        if (m_overlaySrv) { m_overlaySrv->Release(); m_overlaySrv = nullptr; }
        m_overlayTexture->Release();
        m_overlayTexture = nullptr;
        m_textureValid = false;
    }

    // 创建纹理（如果不存在）
    if (m_overlayTexture == nullptr)
    {
        D3D11_TEXTURE2D_DESC texDesc = {};
        texDesc.Width = width;
        texDesc.Height = height;
        texDesc.MipLevels = 1;
        texDesc.ArraySize = 1;
        texDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        texDesc.SampleDesc.Count = 1;
        texDesc.SampleDesc.Quality = 0;
        texDesc.Usage = D3D11_USAGE_DYNAMIC;
        texDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        texDesc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;

        HRESULT hr = m_device->CreateTexture2D(&texDesc, nullptr, &m_overlayTexture);
        if (FAILED(hr) || m_overlayTexture == nullptr)
            return false;

        // 创建 ShaderResourceView
        D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc = {};
        srvDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        srvDesc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        srvDesc.Texture2D.MipLevels = 1;
        srvDesc.Texture2D.MostDetailedMip = 0;

        hr = m_device->CreateShaderResourceView(m_overlayTexture, &srvDesc, &m_overlaySrv);
        if (FAILED(hr) || m_overlaySrv == nullptr)
        {
            m_overlayTexture->Release();
            m_overlayTexture = nullptr;
            return false;
        }

        m_textureWidth = width;
        m_textureHeight = height;
    }

    // 使用 Map/Unmap 上传帧数据到 DYNAMIC 纹理
    D3D11_MAPPED_SUBRESOURCE mapped = {};
    HRESULT hr = m_context->Map(m_overlayTexture, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped);
    if (FAILED(hr))
        return m_textureValid;

    // 逐行拷贝（源 stride 和目标 RowPitch 可能不同）
    const uint32_t rowBytes = width * 4;  // BGRA = 4 bytes per pixel
    const uint8_t* srcRow = frameData;
    uint8_t* dstRow = static_cast<uint8_t*>(mapped.pData);

    for (uint32_t y = 0; y < height; ++y)
    {
        memcpy(dstRow, srcRow, rowBytes);
        srcRow += stride;
        dstRow += mapped.RowPitch;
    }

    m_context->Unmap(m_overlayTexture, 0);

    m_textureValid = true;
    return true;
}

// ─────────────────────────────────────────────
// Draw: 设置管线状态，绑定纹理 SRV，绘制全屏四边形
// ─────────────────────────────────────────────

void OverlayRenderer::Draw()
{
    if (!m_textureValid || m_overlaySrv == nullptr || m_context == nullptr)
        return;

    if (!m_pipelineReady)
        return;

    // 1. 设置渲染目标
    m_context->OMSetRenderTargets(1, &m_rtv, nullptr);

    // 2. 设置 BlendState (alpha 混合)
    const float blendFactor[4] = { 0.0f, 0.0f, 0.0f, 0.0f };
    m_context->OMSetBlendState(m_blendState, blendFactor, 0xFFFFFFFF);

    // 3. 设置着色器
    m_context->VSSetShader(m_vertexShader, nullptr, 0);
    m_context->PSSetShader(m_pixelShader, nullptr, 0);

    // 4. 绑定纹理 SRV 和采样器
    m_context->PSSetShaderResources(0, 1, &m_overlaySrv);
    m_context->PSSetSamplers(0, 1, &m_sampler);

    // 5. 设置 InputLayout 和顶点缓冲区
    m_context->IASetInputLayout(m_inputLayout);
    UINT stride = sizeof(OverlayVertex);
    UINT offset = 0;
    m_context->IASetVertexBuffers(0, 1, &m_vertexBuffer, &stride, &offset);
    m_context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

    // 6. 绘制全屏四边形 (6 顶点 = 2 三角形)
    m_context->Draw(6, 0);
}

void OverlayRenderer::SaveState()
{
    if (m_context == nullptr)
        return;

    // 清零保存结构
    memset(&m_savedState, 0, sizeof(m_savedState));

    // 1. 保存 RenderTargets 和 DepthStencilView
    m_context->OMGetRenderTargets(
        D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT,
        m_savedState.rtvs,
        &m_savedState.dsv);

    // 2. 保存 BlendState
    m_context->OMGetBlendState(
        &m_savedState.blendState,
        m_savedState.blendFactor,
        &m_savedState.sampleMask);

    // 3. 保存 DepthStencilState
    m_context->OMGetDepthStencilState(
        &m_savedState.depthStencilState,
        &m_savedState.stencilRef);

    // 4. 保存 RasterizerState
    m_context->RSGetState(&m_savedState.rasterizerState);

    // 5. 保存 Viewports
    m_savedState.viewportCount = D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;
    m_context->RSGetViewports(&m_savedState.viewportCount, m_savedState.viewports);

    // 6. 保存 VertexShader
    m_context->VSGetShader(&m_savedState.vs, nullptr, nullptr);

    // 7. 保存 PixelShader
    m_context->PSGetShader(&m_savedState.ps, nullptr, nullptr);

    // 8. 保存 InputLayout
    m_context->IAGetInputLayout(&m_savedState.inputLayout);

    // 9. 保存 PrimitiveTopology
    m_context->IAGetPrimitiveTopology(&m_savedState.topology);

    // 10. 保存 VertexBuffers (slot 0, 1 个)
    m_context->IAGetVertexBuffers(0, 1,
        m_savedState.vertexBuffers,
        m_savedState.strides,
        m_savedState.offsets);

    // 11. 保存 PS ShaderResourceViews (slot 0-1, 2 个)
    m_context->PSGetShaderResources(0, 2, m_savedState.psSrvs);

    // 12. 保存 PS Samplers (slot 0, 1 个)
    m_context->PSGetSamplers(0, 1, m_savedState.psSamplers);

    // 13. 保存 PS ConstantBuffers (slot 0, 1 个)
    m_context->PSGetConstantBuffers(0, 1, m_savedState.psConstantBuffers);
}

void OverlayRenderer::RestoreState()
{
    if (m_context == nullptr)
        return;

    // 1. 恢复 RenderTargets 和 DepthStencilView
    m_context->OMSetRenderTargets(
        D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT,
        m_savedState.rtvs,
        m_savedState.dsv);

    // 2. 恢复 BlendState
    m_context->OMSetBlendState(
        m_savedState.blendState,
        m_savedState.blendFactor,
        m_savedState.sampleMask);

    // 3. 恢复 DepthStencilState
    m_context->OMSetDepthStencilState(
        m_savedState.depthStencilState,
        m_savedState.stencilRef);

    // 4. 恢复 RasterizerState
    m_context->RSSetState(m_savedState.rasterizerState);

    // 5. 恢复 Viewports
    m_context->RSSetViewports(m_savedState.viewportCount, m_savedState.viewports);

    // 6. 恢复 VertexShader
    m_context->VSSetShader(m_savedState.vs, nullptr, 0);

    // 7. 恢复 PixelShader
    m_context->PSSetShader(m_savedState.ps, nullptr, 0);

    // 8. 恢复 InputLayout
    m_context->IASetInputLayout(m_savedState.inputLayout);

    // 9. 恢复 PrimitiveTopology
    m_context->IASetPrimitiveTopology(m_savedState.topology);

    // 10. 恢复 VertexBuffers
    m_context->IASetVertexBuffers(0, 1,
        m_savedState.vertexBuffers,
        m_savedState.strides,
        m_savedState.offsets);

    // 11. 恢复 PS ShaderResourceViews
    m_context->PSSetShaderResources(0, 2, m_savedState.psSrvs);

    // 12. 恢复 PS Samplers
    m_context->PSSetSamplers(0, 1, m_savedState.psSamplers);

    // 13. 恢复 PS ConstantBuffers
    m_context->PSSetConstantBuffers(0, 1, m_savedState.psConstantBuffers);

    // ─────────────────────────────────────────────
    // Release 所有临时 COM 引用（Get* 系列会 AddRef）
    // ─────────────────────────────────────────────

    // RenderTargetViews
    for (UINT i = 0; i < D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT; ++i)
    {
        if (m_savedState.rtvs[i])
            m_savedState.rtvs[i]->Release();
    }

    // DepthStencilView
    if (m_savedState.dsv)
        m_savedState.dsv->Release();

    // BlendState
    if (m_savedState.blendState)
        m_savedState.blendState->Release();

    // DepthStencilState
    if (m_savedState.depthStencilState)
        m_savedState.depthStencilState->Release();

    // RasterizerState
    if (m_savedState.rasterizerState)
        m_savedState.rasterizerState->Release();

    // VertexShader
    if (m_savedState.vs)
        m_savedState.vs->Release();

    // PixelShader
    if (m_savedState.ps)
        m_savedState.ps->Release();

    // InputLayout
    if (m_savedState.inputLayout)
        m_savedState.inputLayout->Release();

    // VertexBuffers
    if (m_savedState.vertexBuffers[0])
        m_savedState.vertexBuffers[0]->Release();

    // PS ShaderResourceViews
    for (UINT i = 0; i < 2; ++i)
    {
        if (m_savedState.psSrvs[i])
            m_savedState.psSrvs[i]->Release();
    }

    // PS Samplers
    if (m_savedState.psSamplers[0])
        m_savedState.psSamplers[0]->Release();

    // PS ConstantBuffers
    if (m_savedState.psConstantBuffers[0])
        m_savedState.psConstantBuffers[0]->Release();

    // 清零结构体
    memset(&m_savedState, 0, sizeof(m_savedState));
}

void OverlayRenderer::ReleaseAll()
{
    // 按逆序释放所有 COM 对象（需求 9.5）
    if (m_overlaySrv) { m_overlaySrv->Release(); m_overlaySrv = nullptr; }
    if (m_overlayTexture) { m_overlayTexture->Release(); m_overlayTexture = nullptr; }
    if (m_rtv) { m_rtv->Release(); m_rtv = nullptr; }
    if (m_blendState) { m_blendState->Release(); m_blendState = nullptr; }
    if (m_sampler) { m_sampler->Release(); m_sampler = nullptr; }
    if (m_vertexBuffer) { m_vertexBuffer->Release(); m_vertexBuffer = nullptr; }
    if (m_inputLayout) { m_inputLayout->Release(); m_inputLayout = nullptr; }
    if (m_pixelShader) { m_pixelShader->Release(); m_pixelShader = nullptr; }
    if (m_vertexShader) { m_vertexShader->Release(); m_vertexShader = nullptr; }

    m_textureWidth = 0;
    m_textureHeight = 0;
    m_lastFrameSeq = 0;
    m_textureValid = false;
    m_pipelineReady = false;
    m_backbufferFailCount = 0;

    // 注意：不释放 m_device 和 m_context，它们是从 SwapChain 获取的引用
    // 但需要 Release 引用计数
    if (m_context) { m_context->Release(); m_context = nullptr; }
    if (m_device) { m_device->Release(); m_device = nullptr; }
}
