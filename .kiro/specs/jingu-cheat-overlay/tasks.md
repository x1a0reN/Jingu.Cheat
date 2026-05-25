# Implementation Plan: Jingu Cheat Overlay

## Overview

本实现计划将"今古群侠传"游戏修改器 Overlay 系统分解为可增量执行的编码任务。系统采用 BepInEx C# 插件 + Native C++ DLL 双层架构，通过离屏 Web 渲染引擎生成 UI 位图，经双缓冲共享内存传递至 Native 渲染层，最终在 DX11 Present 回调中合成到游戏画面。

实现语言：C#（托管层）+ C++（Native 层）+ HLSL（着色器）+ HTML/CSS/JS（Web UI）

## Tasks

- [x] 1. 项目结构与核心接口定义
  - [x] 1.1 创建 C# BepInEx 插件项目结构
    - 创建 .csproj 项目文件，目标框架 .NET Framework 4.7.2
    - 添加 BepInEx 5.x NuGet 引用（BepInEx.Core）
    - 创建目录结构：Core/、Rendering/、Input/、Bridge/
    - 创建 `JinguCheatPlugin.cs` 入口类骨架（标注 BepInPlugin 特性）
    - _Requirements: 1.1, 1.2_

  - [x] 1.2 创建 C++ Native DLL 项目结构
    - 创建 CMakeLists.txt，配置 DLL 输出（JinguOverlay.Native.dll）
    - 添加 MinHook 和 kiero2 依赖
    - 创建目录结构：Hook/、Renderer/、Bridge/
    - 定义 C ABI 导出函数头文件 `Exports.h`
    - _Requirements: 2.1, 2.2_

  - [x] 1.3 定义共享内存数据结构与枚举
    - 在 C++ 端创建 `SharedBlock.h`，定义 `OverlaySharedBlock` 结构体（含 magic、version、双缓冲控制区）
    - 在 C# 端创建 `OverlaySharedBlock.cs`，定义对应的 StructLayout 结构体
    - 定义 `OverlayCommand` 和 `RenderState` 枚举（C++ 和 C# 双端）
    - _Requirements: 5.2, 5.3_

  - [x] 1.4 定义 C# 核心接口
    - 创建 `IOverlayManager.cs` 接口（Initialize、SetVisible、UpdateFrame、Dispose）
    - 创建 `IWebRenderEngine.cs` 接口（Initialize、GetFrameBuffer、SendMouseEvent、SendKeyEvent）
    - 创建 `ISharedMemoryBridge.cs` 接口（Initialize、WriteFrame、SetCommand、ReadState）
    - 创建 `IInputRouter.cs` 接口（HitTest、ScreenToLocal、ProcessMouseEvent、ProcessKeyEvent）
    - 创建 `IHotkeySystem.cs` 接口（Initialize、IsTogglePressed）
    - _Requirements: 1.1, 5.1, 7.1, 8.1_

- [x] 2. 共享内存与 P/Invoke 通信层
  - [x] 2.1 实现 SharedMemoryBridge (C#)
    - 使用 `Marshal.AllocHGlobal` 分配双缓冲共享内存（~15.8MB）
    - 实现 `WriteFrame` 方法：写入 BGRA 数据到 Buffer[writeIndex]，更新元信息，原子切换 readIndex
    - 实现 `SetCommand` / `ReadState` 方法
    - 实现 `Dispose` 释放非托管内存
    - _Requirements: 5.2, 5.3, 5.8_

  - [x] 2.2 编写属性测试：双缓冲无竞争
    - **Property 2: 双缓冲无竞争**
    - 验证任意读写交错序列中 writeIndex != readIndex（写入进行中时）
    - **Validates: Requirements 5.3**

  - [x] 2.3 编写属性测试：帧数据大小约束
    - **Property 3: 帧数据大小约束**
    - 验证有效分辨率范围内 width * height * 4 ≤ 8,294,400
    - **Validates: Requirements 5.2**

  - [x] 2.4 实现 NativeOverlay P/Invoke 声明 (C#)
    - 创建 `NativeOverlay.cs` 静态类
    - 声明 `JinguOverlay_Init`、`JinguOverlay_Shutdown`、`JinguOverlay_GetState` 的 DllImport
    - 添加 DLL 加载失败的异常处理包装方法
    - _Requirements: 5.1, 5.7_

  - [x] 2.5 实现共享内存读取端 (C++)
    - 创建 `SharedMemoryReader.h/.cpp`
    - 实现 `ReadFrame` 方法：读取 readIndex 对应缓冲区，比较 frameSequence 决定是否跳过
    - 实现 `GetCommand` / `SetState` 方法
    - _Requirements: 5.2, 5.3, 5.4, 5.5_

- [x] 3. Checkpoint - 确保通信层编译通过
  - 确保所有测试通过，如有问题请询问用户。

- [x] 4. DX11 Hook 引擎 (C++)
  - [x] 4.1 实现 HookEngine 初始化与 SwapChain 定位
    - 创建 `HookEngine.h/.cpp`
    - 实现 MinHook 初始化（MH_Initialize）
    - 使用 kiero2 以 500ms 轮询定位 SwapChain 虚函数表
    - 验证虚函数表索引 0-13 非空
    - 20 秒超时设置 State_UnsupportedApi
    - _Requirements: 2.1, 2.3_

  - [x] 4.2 实现 Present 和 ResizeBuffers Hook 安装
    - 使用 MinHook 安装 vTable[8]（Present）和 vTable[13]（ResizeBuffers）的钩子
    - 保存原始函数指针
    - Hook 成功后通过共享内存设置 State_Ready
    - 失败时设置 State_Error 并写入失败阶段信息
    - _Requirements: 2.2, 2.4, 2.7_

  - [x] 4.3 实现 Present 回调与 ResizeBuffers 回调
    - Present 回调：调用 OverlayRenderer.OnPresent → 调用原始 Present
    - ResizeBuffers 回调：释放 backbuffer/RTV → 调用原始 ResizeBuffers
    - SEH 异常保护（__try/__except）：捕获后 500ms 内禁用 Hook 并恢复原始指针
    - _Requirements: 2.5, 2.6, 9.3_

  - [x] 4.4 实现 DLL 导出函数
    - 实现 `JinguOverlay_Init`：接收共享内存指针，启动 Hook 线程
    - 实现 `JinguOverlay_Shutdown`：按逆序释放资源，移除 Hook
    - 实现 `JinguOverlay_GetState`：返回当前 RenderState
    - _Requirements: 5.1, 9.5_

- [x] 5. Overlay 纹理渲染器 (C++)
  - [x] 5.1 实现 OverlayRenderer 设备与管线初始化
    - 创建 `OverlayRenderer.h/.cpp`
    - 实现 `EnsureDevice`：从 SwapChain 获取 ID3D11Device 和 DeviceContext
    - 实现 `EnsureBackbuffer`：获取 backbuffer 并创建 RenderTargetView（已存在则复用）
    - 实现 `EnsurePipeline`：编译并缓存顶点/像素着色器、创建 BlendState、InputLayout、VertexBuffer
    - _Requirements: 3.1, 3.2, 3.3_

  - [x] 5.2 实现着色器编译与全屏四边形
    - 内嵌 HLSL 顶点着色器源码（直通 NDC + UV）
    - 内嵌 HLSL 像素着色器源码（纹理采样）
    - 使用 D3DCompile 运行时编译
    - 定义全屏四边形顶点数据（6 顶点，2 三角形）
    - 创建 BlendState（SrcBlend=SRC_ALPHA, DestBlend=INV_SRC_ALPHA）
    - _Requirements: 3.2, 3.3_

  - [x] 5.3 实现纹理上传与绘制流程
    - 实现 `UpdateTexture`：从共享内存读取帧数据，上传到 ID3D11Texture2D（D3D11_USAGE_DYNAMIC）
    - 实现 `Draw`：设置管线状态 → 绑定纹理 SRV → DrawPrimitive(6)
    - 帧序列号比较：相同则跳过纹理上传
    - _Requirements: 3.2, 5.4, 5.5_

  - [x] 5.4 实现 GPU 渲染状态保存与恢复
    - 实现 `SaveState`：保存 RTV、BlendState、DepthStencilState、RasterizerState、Viewport、Shader、InputLayout、Topology、VB、SRV、Sampler、CB
    - 实现 `RestoreState`：恢复所有已保存状态并 Release 临时引用
    - _Requirements: 3.4_

  - [x] 5.5 实现 OnPresent 主流程与错误处理
    - 检查 visible 标志，隐藏时直接返回
    - 纹理不可用时跳过绘制（不修改 GPU 状态）
    - Backbuffer 获取失败计数器，连续 60 次后标记不可用
    - 实现 `OnResize` 和 `Shutdown` 资源释放
    - _Requirements: 3.5, 3.6, 9.1, 9.2_

  - [x] 5.6 编写属性测试：纹理不可用时跳过绘制
    - **Property 9: 纹理不可用时跳过绘制**
    - 验证纹理指针为 null / 宽度为 0 / 高度为 0 时不修改 GPU 状态
    - **Validates: Requirements 3.5**

- [x] 6. Checkpoint - 确保 Native DLL 编译通过
  - 确保所有测试通过，如有问题请询问用户。

- [x] 7. 热键系统 (C#)
  - [x] 7.1 实现 HotkeySystem
    - 创建 `HotkeySystem.cs`
    - 从 BepInEx ConfigEntry 读取热键配置
    - 实现 KeyCode 解析：有效值直接使用，无效值回退 Home 键并记录警告
    - 实现 `IsTogglePressed`：检测 Input.GetKeyDown，仅按下单帧返回 true
    - _Requirements: 8.1, 8.4, 8.5, 8.6_

  - [x] 7.2 编写属性测试：热键配置解析
    - **Property 8: 热键配置解析**
    - 验证有效 KeyCode 名称解析正确，无效名称回退 Home
    - **Validates: Requirements 8.4, 8.5**

  - [x] 7.3 编写属性测试：热键状态切换（单帧触发 + 翻转）
    - **Property 7: 热键状态切换**
    - 验证仅按下帧触发翻转，持续按住不重复触发
    - **Validates: Requirements 6.5, 8.2, 8.6**

- [x] 8. 输入路由系统 (C#)
  - [x] 8.1 实现 InputRouter 命中测试与坐标转换
    - 创建 `InputRouter.cs`
    - 实现 `HitTest`：判断坐标是否在面板矩形内
    - 实现 `ScreenToLocal`：屏幕坐标转面板本地坐标
    - 实现 `SetOverlayRect` / `ClearFocus`
    - _Requirements: 7.1, 7.2, 7.3_

  - [x] 8.2 编写属性测试：输入命中测试与坐标转换
    - **Property 4: 输入命中测试与坐标转换**
    - 验证命中判定等价于矩形包含检测，转换后坐标为 (sx-left, sy-top)
    - **Validates: Requirements 7.1, 7.2**

  - [x] 8.3 实现鼠标事件处理与焦点管理
    - 实现 `ProcessMouseEvent`：命中时转发给 WebRenderEngine，未命中时放行
    - 实现焦点逻辑：面板内 MouseDown 获取焦点，面板外 MouseDown 失去焦点
    - Overlay 隐藏时清除焦点并停止拦截
    - _Requirements: 7.3, 7.7, 7.8_

  - [x] 8.4 实现键盘事件路由
    - 实现 `ProcessKeyEvent`：根据可见状态、焦点状态和 toggleKey 决定路由
    - Toggle 热键始终由插件捕获
    - 有焦点时转发给 Web，无焦点时放行给游戏
    - _Requirements: 7.6, 8.7_

  - [x] 8.5 编写属性测试：键盘事件路由决策
    - **Property 6: 键盘事件路由决策**
    - 验证所有状态组合下的路由决策正确性
    - **Validates: Requirements 7.6, 8.7**

  - [x] 8.6 编写属性测试：滚动位置边界不变量
    - **Property 5: 滚动位置边界不变量**
    - 验证滚动后位置始终在 [0, max(0, contentHeight - viewHeight)] 范围内
    - **Validates: Requirements 7.5**

- [x] 9. Checkpoint - 确保输入系统测试通过
  - 确保所有测试通过，如有问题请询问用户。

- [x] 10. Web 离屏渲染引擎 (C#)
  - [x] 10.1 实现 WebRenderEngine 初始化与 HTML 加载
    - 创建 `WebRenderEngine.cs`
    - 集成离屏 Web 渲染库（如 CefSharp.OffScreen 或 WebView2 CompositionController）
    - 实现 `Initialize`：加载 HTML 文件，设置离屏渲染尺寸
    - HTML 加载失败时生成错误提示备用位图
    - _Requirements: 4.1, 4.4, 4.6_

  - [x] 10.2 实现分辨率管理与帧率限制
    - 实现 `Resize`：根据游戏窗口分辨率调整渲染尺寸
    - 分辨率 Clamp：低于 1280x720 使用 1280x720，高于 1920x1080 使用 1920x1080
    - 帧率限制：33.33ms 间隔（30fps），无变化时跳过帧更新
    - _Requirements: 4.3, 4.5, 4.7, 4.8, 9.4_

  - [x] 10.3 编写属性测试：分辨率 Clamp 不变量
    - **Property 1: 分辨率 Clamp 不变量**
    - 验证输出尺寸始终在 [1280,1920] x [720,1080] 范围内
    - **Validates: Requirements 4.3, 4.7, 4.8**

  - [x] 10.4 编写属性测试：帧率限制决策
    - **Property 10: 帧率限制决策**
    - 验证间隔 < 33.33ms 时跳过更新
    - **Validates: Requirements 9.4**

  - [x] 10.5 实现输入事件转发接口
    - 实现 `SendMouseEvent`：将本地坐标鼠标事件发送给 Web 引擎
    - 实现 `SendKeyEvent`：将键盘事件发送给 Web 引擎
    - JS 未捕获异常不中断渲染
    - _Requirements: 4.6, 4.9, 7.2_

- [x] 11. Web UI 界面实现 (HTML/CSS/JS)
  - [x] 11.1 创建 Web UI 页面结构与主题系统
    - 创建 `Overlay.html` 主页面
    - 创建 `Overlay.css`：定义 CSS 变量系统（背景色、表面色、强调色、主文字色、次文字色）
    - 实现暗色主题：背景 HSL 亮度 ≤ 10%，backdrop-filter blur(8-16px)，透明度 0.65-0.85
    - 面板布局：右侧边缘，宽度 ≤ 30% 屏幕宽，高度 100%
    - _Requirements: 6.1, 6.2, 6.4_

  - [x] 11.2 实现卡片式布局与滚动
    - 实现卡片组件：圆角 8-16px、间距 ≥ 8px、表面色与背景明度差 ≥ 5%
    - 实现垂直滚动：overflow-y auto，滚轮每刻度 48px
    - 确保文字最小 12px，对比度 ≥ 4.5:1（WCAG AA）
    - _Requirements: 6.3, 6.7, 7.5_

  - [x] 11.3 实现显示/隐藏过渡动画
    - 创建 `Overlay.js`
    - 实现 fade 动画：opacity 0↔1，时长 ≤ 300ms，ease-out 缓动
    - 暴露 JS API 供 C# 调用控制显示/隐藏
    - _Requirements: 6.6_

- [x] 12. 系统集成与协调 (C#)
  - [x] 12.1 实现 OverlayManager 系统协调器
    - 创建 `OverlayManager.cs`
    - 实现 `Initialize`：按顺序初始化 SharedMemoryBridge → 加载 Native DLL → 初始化 WebRenderEngine → 初始化 InputRouter → 初始化 HotkeySystem
    - 实现 `UpdateFrame`：检查热键 → 更新 Web 引擎 → 写入共享内存
    - 实现 `SetVisible`：发送 Show/Hide 命令
    - 实现 `Dispose`：逆序释放所有子系统
    - _Requirements: 1.1, 1.2, 1.4, 5.4, 5.5_

  - [x] 12.2 实现 JinguCheatPlugin 入口完整逻辑
    - 完善 `Awake`：配置注册 + OverlayManager 初始化 + 异常捕获
    - 完善 `Update`：热键检测 + 输入路由 + 帧更新
    - 完善 `OnDestroy`：10 秒超时清理 + 单个失败不阻塞
    - 所有入口点 try/catch 包裹，异常记录到 BepInEx 日志
    - _Requirements: 1.1, 1.3, 1.4, 1.5, 1.6, 8.2, 8.3_

  - [x] 12.3 编写集成测试：共享内存读写端到端
    - 验证 C# 写入帧数据后 C++ 端能正确读取
    - 验证命令传递和状态回读
    - _Requirements: 5.2, 5.3, 5.4, 5.5_

- [x] 13. Final Checkpoint - 确保所有测试通过
  - 确保所有测试通过，如有问题请询问用户。

## Notes

- 标记 `*` 的子任务为可选测试任务，可跳过以加速 MVP 开发
- 每个任务引用了具体的需求条款以确保可追溯性
- Checkpoint 任务确保增量验证
- 属性测试使用 FsCheck (C#) 框架，每个属性最少 100 次迭代
- 单元测试使用 xUnit (C#) + Google Test (C++)
- Native DLL 编译需要 Windows SDK 和 DirectX 11 SDK
- Web 渲染引擎的具体选型（CefSharp / WebView2）在实现时确定

## Task Dependency Graph

```json
{
  "waves": [
    { "id": 0, "tasks": ["1.1", "1.2"] },
    { "id": 1, "tasks": ["1.3", "1.4"] },
    { "id": 2, "tasks": ["2.1", "2.4", "2.5"] },
    { "id": 3, "tasks": ["2.2", "2.3"] },
    { "id": 4, "tasks": ["4.1", "7.1"] },
    { "id": 5, "tasks": ["4.2", "7.2", "7.3"] },
    { "id": 6, "tasks": ["4.3", "4.4", "8.1"] },
    { "id": 7, "tasks": ["5.1", "8.2", "8.3"] },
    { "id": 8, "tasks": ["5.2", "5.3", "8.4"] },
    { "id": 9, "tasks": ["5.4", "5.5", "8.5", "8.6"] },
    { "id": 10, "tasks": ["5.6", "10.1"] },
    { "id": 11, "tasks": ["10.2", "10.5"] },
    { "id": 12, "tasks": ["10.3", "10.4"] },
    { "id": 13, "tasks": ["11.1"] },
    { "id": 14, "tasks": ["11.2", "11.3"] },
    { "id": 15, "tasks": ["12.1"] },
    { "id": 16, "tasks": ["12.2", "12.3"] }
  ]
}
```
