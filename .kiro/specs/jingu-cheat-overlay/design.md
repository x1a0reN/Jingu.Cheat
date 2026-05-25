# Design Document: Jingu Cheat Overlay

## Overview

本设计文档描述"今古群侠传"游戏修改器 Overlay 系统的第一阶段技术实现方案。系统采用 BepInEx 进程内插件加载 + Native DLL DX11 Hook 的双层架构，通过离屏 Web 渲染引擎生成 UI 位图，经双缓冲共享内存传递至 Native 渲染层，最终在 DX11 Present 回调中以 alpha 混合方式合成到游戏 backbuffer 上。

### 设计目标

- **零外部注入**：利用 BepInEx 框架实现完全进程内加载，无需外部注入器
- **低性能开销**：显示状态下每帧额外耗时 < 2ms，隐藏状态 < 0.1ms
- **高稳定性**：异常自动恢复，不影响游戏进程运行
- **可扩展性**：UI 层使用 Web 技术，便于后续功能迭代

### 与参考项目（TRICKER）的关键差异

| 维度 | TRICKER | 本项目 |
|------|---------|--------|
| 加载方式 | 外部注入 DLL | BepInEx 进程内加载 |
| 通信机制 | Named Pipe + 共享内存 | P/Invoke + 进程内共享内存 |
| 渲染内容 | 视频/动画/Lottie | Web UI BGRA 位图 |
| 帧数据来源 | 外部进程写入 | 同进程 Web 引擎生成 |
| 输入处理 | 拖拽调整 | 命中测试 + 事件转发 |

## Architecture

### 系统分层架构

```mermaid
graph TB
    subgraph "游戏进程 (Unity Mono)"
        subgraph "BepInEx 托管层 (C#)"
            A[JinguCheatPlugin] --> B[OverlayManager]
            B --> C[WebRenderEngine]
            B --> D[InputRouter]
            B --> E[HotkeySystem]
            B --> F[SharedMemoryBridge]
        end
        
        subgraph "Native 渲染层 (C++)"
            G[HookEngine] --> H[OverlayRenderer]
            H --> I[TextureBridge]
            I --> J[SharedMemoryReader]
        end
        
        F -.->|"双缓冲共享内存"| J
        B -->|"P/Invoke"| G
    end
    
    subgraph "DX11 渲染管线"
        K[SwapChain::Present] --> G
        H --> L[Backbuffer RTV]
    end
```

### 数据流架构

```mermaid
sequenceDiagram
    participant WE as WebRenderEngine
    participant SM as SharedMemory
    participant NR as NativeRenderer
    participant DX as DX11 Pipeline
    
    WE->>WE: 离屏渲染 HTML → BGRA8 位图
    WE->>SM: 写入 Buffer[writeIndex]
    WE->>SM: 原子切换 bufferIndex
    
    DX->>NR: Present 回调触发
    NR->>SM: 读取 Buffer[readIndex]
    NR->>NR: 上传纹理 (ID3D11Texture2D)
    NR->>DX: Alpha 混合绘制到 Backbuffer
    NR->>DX: 调用原始 Present
```

### 组件生命周期

```mermaid
stateDiagram-v2
    [*] --> Unloaded
    Unloaded --> Initializing: BepInEx 加载插件
    Initializing --> HookInstalling: Native DLL 加载成功
    Initializing --> Failed: Native DLL 加载失败
    HookInstalling --> Ready: Hook 安装完成
    HookInstalling --> Failed: Hook 安装失败
    Ready --> Visible: 热键切换显示
    Visible --> Ready: 热键切换隐藏
    Ready --> Disposing: 游戏退出
    Visible --> Disposing: 游戏退出
    Failed --> Disposing: 游戏退出
    Disposing --> [*]
```

## Components and Interfaces

### 1. JinguCheatPlugin (C# - BepInEx 入口)

**职责**：插件生命周期管理、配置加载、子系统初始化协调

```csharp
[BepInPlugin("com.jingu.cheat.overlay", "Jingu Cheat Overlay", "1.0.0")]
public class JinguCheatPlugin : BaseUnityPlugin
{
    // BepInEx 配置
    private ConfigEntry<KeyCode> _toggleHotkey;
    
    // 子系统引用
    private OverlayManager _overlayManager;
    
    void Awake();      // 初始化入口
    void Update();     // 每帧热键检测
    void OnDestroy();  // 资源清理
}
```

### 2. OverlayManager (C# - 系统协调器)

**职责**：协调 Web 渲染、共享内存、Native DLL 交互

```csharp
public class OverlayManager : IDisposable
{
    public bool IsVisible { get; private set; }
    
    public bool Initialize(string pluginDirectory);
    public void SetVisible(bool visible);
    public void UpdateFrame();  // 由 Unity Update 驱动
    public void Dispose();
}
```

### 3. WebRenderEngine (C# - 离屏渲染)

**职责**：加载 HTML、执行 JS、生成 BGRA8 位图帧

```csharp
public class WebRenderEngine : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public bool HasNewFrame { get; }
    
    public bool Initialize(string htmlPath, int width, int height);
    public void Resize(int width, int height);
    public IntPtr GetFrameBuffer();  // 返回当前帧 BGRA8 数据指针
    public void SendMouseEvent(MouseEventType type, int x, int y, int delta);
    public void SendKeyEvent(KeyEventType type, int keyCode);
    public void Dispose();
}
```

### 4. SharedMemoryBridge (C# - 帧数据传输)

**职责**：管理双缓冲共享内存，将位图帧写入供 Native 端读取

```csharp
public class SharedMemoryBridge : IDisposable
{
    public bool Initialize(int maxWidth, int maxHeight);
    public void WriteFrame(IntPtr bgraData, int width, int height, int stride);
    public void SetCommand(OverlayCommand command);
    public OverlayState ReadState();
    public void Dispose();
}
```

### 5. HookEngine (C++ - DX11 Hook)

**职责**：安装 Present/ResizeBuffers Hook，管理 Hook 生命周期

```cpp
// Native DLL 导出函数 (C ABI)
extern "C" {
    __declspec(dllexport) int __cdecl JinguOverlay_Init(void* sharedMemPtr, uint32_t sharedMemSize);
    __declspec(dllexport) void __cdecl JinguOverlay_Shutdown();
    __declspec(dllexport) uint32_t __cdecl JinguOverlay_GetState();
}
```

### 6. OverlayRenderer (C++ - 纹理绘制)

**职责**：在 Present 回调中将纹理合成到 backbuffer

```cpp
class OverlayRenderer {
public:
    void OnPresent(IDXGISwapChain* swapChain);
    void OnResize();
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
};
```

### 7. InputRouter (C# - 输入路由)

**职责**：命中测试、事件坐标转换、输入拦截/转发

```csharp
public class InputRouter
{
    public bool HasFocus { get; private set; }
    
    public bool HitTest(Vector2 screenPos);
    public Vector2 ScreenToLocal(Vector2 screenPos);
    public void ProcessMouseEvent(MouseEventArgs args);
    public void ProcessKeyEvent(KeyEventArgs args);
    public void SetOverlayRect(Rect panelRect);
    public void ClearFocus();
}
```

### 8. HotkeySystem (C# - 热键管理)

**职责**：热键注册、按键检测、防重复触发

```csharp
public class HotkeySystem
{
    public KeyCode ToggleKey { get; }
    
    public bool Initialize(ConfigEntry<KeyCode> config);
    public bool IsTogglePressed();  // 仅在按下的单帧返回 true
}
```

## Data Models

### 共享内存布局 (OverlaySharedBlock)

```cpp
#pragma pack(push, 1)
struct OverlaySharedBlock {
    // 头部 (64 bytes)
    uint32_t magic;              // 0x4A475549 ("JGUI")
    uint32_t version;            // 协议版本 = 1
    uint32_t totalSize;          // 共享内存总大小
    uint32_t singleBufferSize;   // 单个缓冲区大小
    
    // 控制区 (64 bytes)
    volatile uint32_t writeIndex;    // 写入端当前使用的缓冲区索引 (0 或 1)
    volatile uint32_t readIndex;     // 读取端当前使用的缓冲区索引 (0 或 1)
    volatile uint32_t command;       // OverlayCommand 枚举
    volatile uint32_t renderState;   // RenderState 枚举
    uint32_t frameWidth;             // 当前帧宽度
    uint32_t frameHeight;            // 当前帧高度
    uint32_t frameStride;            // 每行字节数 (width * 4)
    uint32_t frameSequence;          // 帧序列号（递增）
    volatile uint32_t visible;       // Overlay 是否可见 (0/1)
    uint32_t reserved[7];            // 保留对齐
    
    // 双缓冲帧数据区
    // Buffer[0]: offset = 128, size = singleBufferSize
    // Buffer[1]: offset = 128 + singleBufferSize, size = singleBufferSize
};
#pragma pack(pop)

// singleBufferSize = 1920 * 1080 * 4 = 8,294,400 bytes
// totalSize = 128 + 8,294,400 * 2 = 16,588,928 bytes (~15.8 MB)
```

### 缓冲区切换协议

```
写入端 (C# WebRenderEngine):
  1. 写入 Buffer[writeIndex] 的像素数据
  2. 更新 frameWidth, frameHeight, frameStride
  3. 递增 frameSequence
  4. 原子写入: readIndex = writeIndex  (通知读取端新帧可用)
  5. writeIndex = 1 - writeIndex        (切换到另一个缓冲区)

读取端 (C++ OverlayRenderer):
  1. 读取 readIndex
  2. 比较 frameSequence 与上次读取值，相同则跳过
  3. 从 Buffer[readIndex] 读取像素数据并上传纹理
```

### 枚举定义

```cpp
enum OverlayCommand : uint32_t {
    Command_None = 0,
    Command_Show = 1,
    Command_Hide = 2,
    Command_Shutdown = 3
};

enum RenderState : uint32_t {
    State_Uninitialized = 0,
    State_HookInstalling = 1,
    State_Ready = 2,
    State_Rendering = 3,
    State_Error = 4,
    State_UnsupportedApi = 5,
    State_Disabled = 6
};
```

### P/Invoke 声明

```csharp
internal static class NativeOverlay
{
    private const string DllName = "JinguOverlay.Native.dll";
    
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int JinguOverlay_Init(IntPtr sharedMemPtr, uint sharedMemSize);
    
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void JinguOverlay_Shutdown();
    
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint JinguOverlay_GetState();
}
```

### GPU 渲染状态保存/恢复结构

```cpp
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
```

### Shader 设计

**顶点着色器** — 全屏四边形，直通 UV 坐标：

```hlsl
struct VSInput {
    float2 position : POSITION;   // NDC 坐标 [-1, 1]
    float2 uv       : TEXCOORD0;  // 纹理坐标 [0, 1]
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
```

**像素着色器** — BGRA 纹理采样 + Alpha 混合：

```hlsl
Texture2D overlayTexture : register(t0);
SamplerState overlaySampler : register(s0);

struct PSInput {
    float4 position : SV_POSITION;
    float2 uv       : TEXCOORD0;
};

float4 main(PSInput input) : SV_TARGET {
    return overlayTexture.Sample(overlaySampler, input.uv);
}
```

着色器极其简单，因为 alpha 混合由 BlendState 硬件完成，像素着色器只需采样纹理即可。

### 顶点数据（全屏四边形）

```cpp
struct OverlayVertex {
    float position[2];  // NDC
    float uv[2];        // Texcoord
};

// 两个三角形组成全屏四边形
const OverlayVertex kFullscreenQuad[6] = {
    {{-1.0f,  1.0f}, {0.0f, 0.0f}},  // 左上
    {{ 1.0f,  1.0f}, {1.0f, 0.0f}},  // 右上
    {{-1.0f, -1.0f}, {0.0f, 1.0f}},  // 左下
    {{ 1.0f,  1.0f}, {1.0f, 0.0f}},  // 右上
    {{ 1.0f, -1.0f}, {1.0f, 1.0f}},  // 右下
    {{-1.0f, -1.0f}, {0.0f, 1.0f}},  // 左下
};
```


## Correctness Properties

*A property is a characteristic or behavior that should hold true across all valid executions of a system—essentially, a formal statement about what the system should do. Properties serve as the bridge between human-readable specifications and machine-verifiable correctness guarantees.*

### Property 1: 分辨率 Clamp 不变量

*For any* 输入分辨率 (width, height)，经过 Web_Render_Engine 的分辨率调整后，输出尺寸 (outWidth, outHeight) 应满足：1280 ≤ outWidth ≤ 1920 且 720 ≤ outHeight ≤ 1080。当输入在有效范围内时，输出应等于输入。

**Validates: Requirements 4.3, 4.7, 4.8**

### Property 2: 双缓冲无竞争

*For any* 读写操作交错序列，在任意时刻，写入端正在写入的缓冲区索引与读取端正在读取的缓冲区索引不相同。即 `writeIndex != readIndex`（在写入进行中时）。

**Validates: Requirements 5.3**

### Property 3: 帧数据大小约束

*For any* 有效渲染分辨率 (width, height)（满足 1280 ≤ width ≤ 1920, 720 ≤ height ≤ 1080），单帧 BGRA8 数据大小 `width * height * 4` 应不超过 8,294,400 字节（8MB）。

**Validates: Requirements 5.2**

### Property 4: 输入命中测试与坐标转换

*For any* 鼠标屏幕坐标 (sx, sy) 和面板矩形 (left, top, right, bottom)，命中测试结果应等价于 `left ≤ sx ≤ right && top ≤ sy ≤ bottom`。当命中时，转换后的本地坐标应为 `(sx - left, sy - top)`。

**Validates: Requirements 7.1, 7.2**

### Property 5: 滚动位置边界不变量

*For any* 当前滚动位置 scrollY、内容总高度 contentHeight、可视高度 viewHeight 和滚轮方向 delta，滚动操作后的新位置 newScrollY 应满足：`0 ≤ newScrollY ≤ max(0, contentHeight - viewHeight)`。

**Validates: Requirements 7.5**

### Property 6: 键盘事件路由决策

*For any* 按键 keyCode、Overlay 可见状态 isVisible、面板焦点状态 hasFocus 和配置的 toggleKey，路由决策应满足：
- 若 keyCode == toggleKey：始终由 BepInEx_Plugin 捕获，不传递给游戏或 Web
- 若 !isVisible：传递给游戏
- 若 isVisible && hasFocus && keyCode != toggleKey：转发给 Web_Render_Engine
- 若 isVisible && !hasFocus：传递给游戏

**Validates: Requirements 7.6, 8.7**

### Property 7: 热键状态切换（单帧触发 + 翻转）

*For any* 初始可见状态 isVisible 和按键持续帧序列 [frame1, frame2, ..., frameN]（其中 frame1 为按下帧，后续为持续按住帧），仅 frame1 应触发状态翻转（isVisible → !isVisible），后续帧不应再次触发。

**Validates: Requirements 6.5, 8.2, 8.6**

### Property 8: 热键配置解析

*For any* 字符串 configValue，若 configValue 是有效的 Unity KeyCode 枚举名称，则解析结果应为对应的 KeyCode 值；若 configValue 不是有效的 KeyCode 名称，则解析结果应回退为 KeyCode.Home。

**Validates: Requirements 8.4, 8.5**

### Property 9: 纹理不可用时跳过绘制

*For any* 纹理状态组合（指针为 null、宽度为 0、高度为 0 的任意组合），当纹理不可用时，Overlay_Renderer 不应修改任何 GPU 状态，不应调用任何 Draw Call。

**Validates: Requirements 3.5**

### Property 10: 帧率限制决策

*For any* 上次更新时间戳 lastUpdateTime 和当前时间戳 currentTime，当 `currentTime - lastUpdateTime < 33.33ms`（即 30fps 间隔）时，应跳过本次帧更新。

**Validates: Requirements 9.4**

## Error Handling

### 错误分级策略

| 级别 | 描述 | 处理方式 | 示例 |
|------|------|----------|------|
| Fatal | 系统无法继续运行 | 禁用 Overlay，记录日志 | Native DLL 加载失败 |
| Recoverable | 当前操作失败但可重试 | 跳过当前帧，下帧重试 | Backbuffer 获取失败 |
| Degraded | 部分功能不可用 | 降级运行，记录警告 | 共享内存分配失败 |
| Transient | 临时性错误 | 静默忽略 | 单帧纹理上传失败 |

### 各组件错误处理

#### BepInEx_Plugin (C#)

```
异常捕获策略:
├── Awake() 初始化
│   ├── Native DLL 加载失败 → 记录错误，禁用 Overlay，游戏继续
│   ├── 共享内存分配失败 → 记录错误，降级模式（无 Overlay）
│   └── 未预期异常 → 记录异常详情（类型+消息+堆栈），游戏继续
├── Update() 每帧
│   ├── P/Invoke 异常 → 记录错误，永久禁用 Overlay
│   └── Web 引擎异常 → 跳过当前帧，下帧重试
└── OnDestroy() 清理
    ├── 单个资源释放失败 → 记录警告，继续释放其他资源
    └── 10 秒超时 → 放弃剩余清理，记录超时警告
```

#### Hook_Engine (C++)

```
异常恢复策略:
├── SEH 异常 (Access Violation 等)
│   ├── __try/__except 包裹 Present 回调
│   ├── 捕获后 500ms 内禁用所有 Hook
│   ├── 恢复原始函数指针
│   └── 设置 State_Disabled，永久禁用直到重启
├── C++ 异常
│   ├── try/catch 包裹绘制逻辑
│   ├── 同上恢复流程
│   └── 通过共享内存通知 C# 端
└── 资源创建失败
    ├── Backbuffer 获取失败 → 跳过当前帧，计数器 +1
    ├── 连续 60 次失败 → 标记不可用
    └── 着色器编译失败 → 标记不可用
```

#### 资源释放顺序（逆序）

```
释放顺序 (LIFO):
1. ShaderResourceView (纹理视图)
2. Texture2D (纹理资源)
3. RenderTargetView (渲染目标)
4. Pipeline State Objects (着色器、BlendState 等)
5. 恢复原始 WndProc
6. MH_DisableHook(MH_ALL_HOOKS)
7. MH_Uninitialize()
```

### 异常隔离边界

```mermaid
graph LR
    subgraph "C# 托管层 (异常安全)"
        A[try/catch 包裹所有入口点]
    end
    
    subgraph "P/Invoke 边界"
        B[Marshal 异常转换]
    end
    
    subgraph "C++ Native 层 (SEH 保护)"
        C[__try/__except 包裹 Hook 回调]
    end
    
    A -->|"CallingConvention.Cdecl"| B
    B -->|"错误码返回"| C
```

## Testing Strategy

### 测试分层

#### 1. 单元测试 (Unit Tests)

**目标**：验证纯逻辑组件的正确性

- **InputRouter.HitTest** — 各种坐标和矩形组合
- **InputRouter.ScreenToLocal** — 坐标转换正确性
- **HotkeySystem.ParseKeyCode** — 配置解析和回退
- **ResolutionClamp** — 分辨率范围限制
- **FrameRateLimiter** — 帧率限制决策
- **BufferIndexSwitch** — 缓冲区索引切换逻辑

**框架**：xUnit (C#) + Google Test (C++)

#### 2. 属性测试 (Property-Based Tests)

**目标**：通过随机输入验证通用属性

**框架**：FsCheck (C#) — 最低 100 次迭代

覆盖的属性：
- Property 1: 分辨率 Clamp 不变量
- Property 2: 双缓冲无竞争
- Property 3: 帧数据大小约束
- Property 4: 输入命中测试与坐标转换
- Property 5: 滚动位置边界不变量
- Property 6: 键盘事件路由决策
- Property 7: 热键状态切换
- Property 8: 热键配置解析
- Property 9: 纹理不可用时跳过绘制
- Property 10: 帧率限制决策

**配置**：
- 每个属性测试最少 100 次迭代
- 标签格式：`Feature: jingu-cheat-overlay, Property {N}: {description}`

#### 3. 集成测试 (Integration Tests)

**目标**：验证组件间交互和外部系统集成

- DX11 Hook 安装与回调验证（需要真实 DX11 环境）
- 共享内存读写端到端验证
- Web 引擎加载和渲染验证
- P/Invoke 调用链验证
- 资源释放顺序验证

**框架**：xUnit (C#) + 自定义 DX11 测试 harness (C++)

#### 4. 冒烟测试 (Smoke Tests)

**目标**：验证基本功能可用

- 插件加载成功
- Native DLL 加载成功
- 着色器编译成功
- 默认热键配置正确

#### 5. 性能测试 (Performance Tests)

**目标**：验证性能约束

- Present 回调耗时 P95 < 2ms（显示状态）
- Present 回调耗时 P95 < 0.1ms（隐藏状态）
- 帧数据传输耗时 < 2ms
- 内存占用 < 50MB

### 测试环境要求

- Windows 10/11 x64
- 支持 DX11 的 GPU
- .NET Framework 4.7.2 (Unity Mono 兼容)
- BepInEx 5.x 测试环境
