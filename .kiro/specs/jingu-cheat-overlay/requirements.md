# Requirements Document

## Introduction

本项目为 Unity Mono 游戏"今古群侠传"开发一个游戏内修改器 UI 覆盖层（Overlay）。系统使用 BepInEx 作为插件加载框架，通过 DX11 Hook 技术将 Web UI 渲染到游戏画面上方。本阶段（第一阶段）仅关注 UI 展示管线的搭建，不涉及具体修改器功能实现。

技术路线参考 TRICKER-main 项目的 DX11 Hook 和 Overlay 渲染实现，但适配 BepInEx 进程内加载场景（无需外部注入）。

## Glossary

- **BepInEx_Plugin**：基于 BepInEx 框架的 C# 插件，运行在游戏进程内，负责生命周期管理和 Native DLL 加载
- **Native_Render_DLL**：C++ 编写的动态链接库，负责 DX11 Hook 安装、纹理渲染和 Overlay 绘制
- **Overlay_Renderer**：Native DLL 中的渲染模块，在 DX11 Present 回调中将纹理绘制到游戏 backbuffer 上
- **Overlay_System**：整个 Overlay 子系统的统称，包含 Hook、渲染、通信等所有组件
- **Web_UI**：使用 HTML/CSS/JS 编写的修改器界面，采用暗色主题和毛玻璃风格
- **Web_Render_Engine**：离屏渲染引擎，将 Web UI 内容渲染为 BGRA 像素位图
- **Shared_Memory**：进程内共享内存区域，用于 C# 插件与 Native DLL 之间传递帧数据和控制指令
- **Hook_Engine**：基于 kiero2 + MinHook 的函数钩子引擎，用于拦截 DX11 SwapChain 的 Present 和 ResizeBuffers 调用
- **DX_Hook_Module**：Hook_Engine 的别称，强调其作为 DX11 Hook 模块的角色
- **Texture_Bridge**：将离屏渲染的位图数据上传为 DX11 纹理（ID3D11Texture2D）并通过 ShaderResourceView 绘制的桥接模块
- **Input_Router**：输入路由模块，负责判断鼠标事件是否落在 Overlay 区域并决定转发目标
- **Cheat_Panel**：修改器面板，Web_UI 在游戏画面中的可见区域
- **Toggle_Hotkey**：切换 Overlay 显示/隐藏的热键

## Requirements

### Requirement 1: BepInEx 插件加载与初始化

**User Story:** 作为修改器用户，我希望将修改器作为 BepInEx 插件安装到游戏目录，以便游戏启动时自动加载修改器。

#### Acceptance Criteria

1. WHEN 游戏进程启动且 BepInEx 框架完成初始化, THE BepInEx_Plugin SHALL 初始化 Overlay_System 并在 BepInEx 日志中输出包含插件版本号的初始化成功或失败状态信息
2. WHEN BepInEx_Plugin 初始化完成, THE BepInEx_Plugin SHALL 从插件所在目录加载 Native_Render_DLL（即 DX_Hook_Module 的原生动态链接库）到当前游戏进程，加载操作须在 5 秒内完成
3. IF Native_Render_DLL 文件在插件所在目录中不存在或加载操作超时或加载返回失败, THEN THE BepInEx_Plugin SHALL 在 BepInEx 日志中记录包含失败原因和文件预期路径的错误信息，并停止 Overlay_System 初始化，同时不影响游戏进程继续运行
4. WHEN 游戏进程退出, THE BepInEx_Plugin SHALL 在 10 秒内通知 Overlay_System 释放 DX11 Hook、Web_Render_Engine 实例及 Shared_Memory 等非托管内存资源，释放过程中任何单个资源释放失败不得阻塞后续资源的释放，并在 BepInEx 日志中记录清理完成状态
5. IF BepInEx_Plugin 初始化过程中抛出未捕获异常, THEN THE BepInEx_Plugin SHALL 在 BepInEx 日志中记录异常类型、异常消息及堆栈跟踪，并不影响游戏进程继续运行
6. IF 资源清理操作超过 10 秒未完成, THEN THE BepInEx_Plugin SHALL 放弃剩余清理操作，在 BepInEx 日志中记录超时警告信息，并允许游戏进程正常退出

### Requirement 2: DX11 Hook 安装

**User Story:** 作为修改器开发者，我希望 Native DLL 能够 Hook 游戏的 DX11 渲染管线，以便在每一帧中插入自定义渲染内容。

#### Acceptance Criteria

1. WHEN Native_Render_DLL 被加载到游戏进程, THE Hook_Engine SHALL 初始化 MinHook 库，然后使用 kiero2 库以 500ms 轮询间隔定位 DX11 SwapChain 的虚函数表，并验证虚函数表中索引 0-13 的条目均为非空函数指针
2. WHEN SwapChain 虚函数表定位成功, THE Hook_Engine SHALL 使用 MinHook 安装并启用虚函数表索引 8（Present）和索引 13（ResizeBuffers）的钩子，并保存原始函数指针
3. IF SwapChain 虚函数表定位在 20 秒内未成功, THEN THE Hook_Engine SHALL 将渲染状态设置为 UnsupportedApi 并通过 Shared_Memory 状态区写入状态消息指示不支持当前渲染 API，然后停止 Hook 尝试
4. IF MinHook 初始化失败或安装/启用钩子失败, THEN THE Hook_Engine SHALL 将渲染状态设置为 Error，通过 Shared_Memory 状态区写入状态消息指示具体失败阶段（Initialize、CreateHook 或 EnableHook）及失败的钩子名称（Present 或 ResizeBuffers），然后终止 Hook 流程
5. WHEN 游戏窗口大小改变触发 ResizeBuffers 调用, THE Overlay_Renderer SHALL 释放当前 backbuffer 引用及关联的 RenderTargetView，调用原始 ResizeBuffers 函数完成缓冲区重建，并在下一次 Present 调用时重新获取 backbuffer
6. WHEN hooked Present 被调用, THE Hook_Engine SHALL 调用 Overlay_Renderer 执行纹理绘制（按 Requirement 3 定义的流程），然后调用保存的原始 Present 函数以确保游戏渲染管线正常继续
7. WHEN Hook_Engine 成功安装并启用所有钩子, THE Hook_Engine SHALL 通过 Shared_Memory 状态区将渲染状态设置为 Ready，表示 Hook 安装完成且可接受渲染指令

### Requirement 3: Overlay 纹理渲染

**User Story:** 作为修改器开发者，我希望在 DX11 Present 回调中将一张纹理绘制到游戏画面上方，以便展示修改器 UI。

#### Acceptance Criteria

1. WHEN DX11 Present 回调被触发, THE Overlay_Renderer SHALL 从 SwapChain 获取 backbuffer 并创建 RenderTargetView，若 RenderTargetView 已存在则复用而不重复创建
2. WHEN Overlay 纹理数据可用（纹理指针非空且纹理宽高均大于 0）, THE Overlay_Renderer SHALL 使用 alpha 混合模式（SrcBlend=SRC_ALPHA, DestBlend=INV_SRC_ALPHA）将 BGRA8 格式纹理作为全屏四边形绘制到 backbuffer 上，纹理覆盖范围与 backbuffer 分辨率一致（1:1 像素映射）
3. THE Overlay_Renderer SHALL 使用与游戏渲染管线分离的、Overlay 专用的顶点着色器和像素着色器进行纹理绘制，着色器在首次 Present 回调时编译创建并缓存复用
4. WHEN Overlay 绘制操作开始前, THE Overlay_Renderer SHALL 保存当前 DeviceContext 的渲染状态（包括 RenderTarget、BlendState、DepthStencilState、RasterizerState、Viewport、已绑定的着色器及 InputLayout），并在绘制操作完成后立即恢复全部已保存状态
5. WHILE Overlay 纹理数据不可用（纹理指针为空或纹理宽高为 0）, THE Overlay_Renderer SHALL 跳过绘制操作，不修改任何 GPU 渲染状态，不调用任何 Draw Call
6. IF 从 SwapChain 获取 backbuffer 或创建 RenderTargetView 失败, THEN THE Overlay_Renderer SHALL 释放本次获取的部分资源、跳过当前帧的 Overlay 绘制，并在下一次 Present 回调时重试，连续失败达到 60 次（约 1 秒@60fps）后停止重试并将渲染状态标记为不可用，不中断游戏渲染流程

### Requirement 4: Web UI 离屏渲染

**User Story:** 作为修改器用户，我希望修改器界面使用现代 Web 技术构建，以便获得美观且易于扩展的 UI 体验。

#### Acceptance Criteria

1. WHEN BepInEx_Plugin 初始化完成, THE Web_Render_Engine SHALL 在 10 秒内加载插件配置中指定路径的 HTML 文件，并将其渲染为 BGRA8 格式（每像素 4 字节，通道顺序为 Blue-Green-Red-Alpha）的像素位图
2. WHEN Web UI 内容因用户输入事件或 CSS 动画/过渡触发重绘, THE Web_Render_Engine SHALL 在 100ms 内生成更新后的位图帧
3. WHEN 游戏窗口分辨率发生变化, THE Web_Render_Engine SHALL 将离屏渲染输出尺寸调整为与新的游戏窗口分辨率一致，支持的分辨率范围为最小 1280x720、最大 1920x1080
4. IF HTML 文件加载失败（文件不存在或文件内容解析错误）, THEN THE Web_Render_Engine SHALL 生成一张与当前渲染分辨率相同尺寸的备用位图，该位图包含指示加载失败原因的错误提示文字
5. THE Web_Render_Engine SHALL 支持 CSS 动画和过渡效果的逐帧渲染，帧率上限为 30fps
6. THE Web_Render_Engine SHALL 支持 JavaScript 执行，以便 HTML 页面能响应用户交互事件并动态更新 DOM 内容
7. IF 游戏窗口分辨率低于 1280x720, THEN THE Web_Render_Engine SHALL 以 1280x720 作为渲染尺寸输出位图
8. IF 游戏窗口分辨率高于 1920x1080, THEN THE Web_Render_Engine SHALL 以 1920x1080 作为渲染尺寸输出位图
9. IF JavaScript 执行发生未捕获异常, THEN THE Web_Render_Engine SHALL 继续正常渲染当前 DOM 状态，不中断位图输出

### Requirement 5: C# 与 Native DLL 通信

**User Story:** 作为修改器开发者，我希望 C# 插件能够与 Native DLL 高效通信，以便传递渲染帧数据和控制指令。

#### Acceptance Criteria

1. THE BepInEx_Plugin SHALL 通过 P/Invoke 调用 Native_Render_DLL 导出的 C ABI 函数（CallingConvention.Cdecl）
2. WHEN Web_Render_Engine 生成新的 BGRA8 格式位图帧, THE Texture_Bridge SHALL 通过共享内存将帧数据（含宽度、高度、步幅元信息）传递给 Native_Render_DLL，单帧数据大小不超过 8MB（对应最大 1920×1080×4 字节），单帧传输耗时不超过 2ms
3. THE Shared_Memory SHALL 使用双缓冲机制避免读写竞争，通过原子操作切换缓冲区索引标志位，确保渲染线程和更新线程在任意时刻不会同时访问同一缓冲区
4. WHEN BepInEx_Plugin 发送显示指令, THE Native_Render_DLL SHALL 在下一帧 Present 回调中开始将 Overlay 纹理合成到 Backbuffer 上
5. WHEN BepInEx_Plugin 发送隐藏指令, THE Native_Render_DLL SHALL 在下一帧 Present 回调中停止合成 Overlay 纹理
6. IF Shared_Memory 分配失败, THEN THE BepInEx_Plugin SHALL 在 BepInEx 日志中记录包含失败原因的错误信息，降级为不显示 Overlay，游戏继续正常运行
7. IF Native_Render_DLL 加载失败或 P/Invoke 调用抛出异常, THEN THE BepInEx_Plugin SHALL 在 BepInEx 日志中记录包含异常类型和失败函数名称的错误详情，并禁用 Overlay 功能，不影响游戏进程运行
8. WHEN BepInEx_Plugin 完成 Native_Render_DLL 加载, THE BepInEx_Plugin SHALL 分配双缓冲共享内存区域（总大小为单帧最大容量 × 2），并在分配成功后方可开始帧数据传输

### Requirement 6: Web UI 界面设计

**User Story:** 作为修改器用户，我希望修改器界面美观现代，与游戏画面和谐共存，不遮挡关键游戏内容。

#### Acceptance Criteria

1. THE Web_UI SHALL 使用暗色主题配色方案，背景基础色明度不超过 HSL 亮度 10%，并应用 backdrop-filter 模糊效果（模糊半径 8px 至 16px）与半透明背景（透明度在 0.65 至 0.85 之间）
2. THE Web_UI SHALL 使用 CSS 变量系统管理所有主题颜色（至少包含背景色、表面色、强调色、主文字色、次文字色 5 个变量），所有可见 UI 元素的颜色值均引用 CSS 变量而非硬编码
3. THE Web_UI SHALL 采用卡片式布局展示修改器功能分组，每张卡片具有可见的圆角边框（border-radius 8px 至 16px）、与相邻卡片之间至少 8px 的间距、以及与面板背景明度差至少 5% 的表面色
4. THE Web_UI SHALL 默认显示在游戏画面的右侧边缘，宽度不超过屏幕宽度的 30%，高度为屏幕高度的 100%，面板内容超出可视区域时支持垂直滚动
5. WHEN 用户按下 Toggle_Hotkey, THE BepInEx_Plugin SHALL 切换 Overlay 的显示和隐藏状态
6. WHEN Overlay 在显示与隐藏状态之间切换时, THE Web_UI SHALL 播放 fade 过渡动画（显示时 opacity 从 0 渐变至 1，隐藏时从 1 渐变至 0），动画时长不超过 300ms，使用 ease-out 缓动曲线
7. THE Web_UI SHALL 确保所有文字内容的最小字号不低于 12px，且文字颜色与其直接背景之间的对比度不低于 WCAG AA 标准（4.5:1）

### Requirement 7: 输入事件转发

**User Story:** 作为修改器用户，我希望能够在游戏内直接与修改器 UI 交互（点击按钮、滚动列表等）。

#### Acceptance Criteria

1. WHILE Overlay_System 处于显示状态, THE Input_Router SHALL 对所有鼠标事件（MouseDown、MouseUp、MouseMove、MouseWheel）进行命中测试，判断鼠标坐标是否落在 Cheat_Panel 的屏幕矩形区域内；命中测试判定坐标未落在 Cheat_Panel 区域内的鼠标事件，SHALL 不被拦截并正常传递给游戏输入系统
2. WHEN 鼠标事件命中测试判定坐标落在 Cheat_Panel 区域内, THE Input_Router SHALL 将事件坐标从屏幕空间转换为 Cheat_Panel 本地坐标空间（原点为面板左上角），并在 16ms 内转发给 Web_Render_Engine 处理
3. WHEN 鼠标事件命中测试判定坐标落在 Cheat_Panel 区域内, THE Input_Router SHALL 阻止该事件传递给游戏输入系统
4. WHILE Overlay_System 处于隐藏状态, THE Input_Router SHALL 不拦截任何鼠标或键盘事件，所有输入直接传递给游戏
5. WHEN 用户在 Cheat_Panel 区域内滚动鼠标滚轮, THE Cheat_Panel SHALL 对可滚动内容区域执行滚动，每个滚轮刻度滚动 48px；当内容已滚动至顶部或底部边界时，继续同方向滚动不产生任何效果
6. WHILE Overlay_System 处于显示状态且 Cheat_Panel 拥有焦点, THE Input_Router SHALL 将键盘事件转发给 Web_Render_Engine 并阻止其传递给游戏，但 Toggle_Hotkey 除外
7. WHEN 用户在 Cheat_Panel 屏幕矩形区域内触发 MouseDown 事件, THE Input_Router SHALL 将 Cheat_Panel 设置为拥有焦点状态；WHEN 用户在 Cheat_Panel 屏幕矩形区域外触发 MouseDown 事件, THE Input_Router SHALL 将 Cheat_Panel 设置为失去焦点状态
8. WHEN Overlay_System 从显示状态切换为隐藏状态, THE Input_Router SHALL 立即停止拦截所有鼠标和键盘事件，清除 Cheat_Panel 的焦点状态，并将后续所有输入事件传递给游戏输入系统

### Requirement 8: 热键系统

**User Story:** 作为修改器用户，我希望通过键盘快捷键控制修改器的显示隐藏，以便快速切换。

#### Acceptance Criteria

1. THE BepInEx_Plugin SHALL 通过 BepInEx 配置系统注册一个默认热键（Home 键）用于切换 Overlay 显示状态
2. WHEN 用户按下已注册的热键, THE BepInEx_Plugin SHALL 在 50ms 内切换 Overlay 的可见性状态（从可见变为隐藏，或从隐藏变为可见）
3. WHILE 游戏窗口不是操作系统前台窗口, THE BepInEx_Plugin SHALL 不响应热键输入
4. THE BepInEx_Plugin SHALL 支持通过 BepInEx 配置文件自定义热键绑定为单个按键（不含修饰键组合），支持的按键范围为 Unity KeyCode 枚举中的所有键盘按键，配置在插件启动时读取一次，变更后需重启游戏生效
5. IF 配置文件中的热键值无法解析为有效的 Unity KeyCode, THEN THE BepInEx_Plugin SHALL 回退使用默认热键（Home 键）并在 BepInEx 日志中记录警告信息
6. WHEN 用户按下热键, THE BepInEx_Plugin SHALL 仅在按键按下的单帧触发一次切换（不因持续按住而重复触发）
7. WHILE Overlay_System 处于任意状态（显示或隐藏）, THE BepInEx_Plugin SHALL 始终优先捕获 Toggle_Hotkey 按键事件并阻止其传递给游戏输入系统或 Web_Render_Engine

### Requirement 9: 性能与稳定性

**User Story:** 作为修改器用户，我希望修改器不会明显影响游戏性能，且不会导致游戏崩溃。

#### Acceptance Criteria

1. WHILE Overlay 处于显示状态, THE Overlay_System SHALL 在每帧 Present 回调中完成绘制操作，额外耗时不超过 2ms（以 1000 帧采样的第 95 百分位计）
2. WHILE Overlay 处于隐藏状态, THE Overlay_System SHALL 跳过所有绘制操作，额外耗时不超过 0.1ms（以 1000 帧采样的第 95 百分位计）
3. IF DX_Hook_Module 的 Hook 回调内部发生未捕获异常（包括 C++ 异常和 Windows SEH 异常如 Access Violation）, THEN THE DX_Hook_Module SHALL 在 500ms 内禁用 Hook 并恢复原始函数指针，使后续帧不再执行 Overlay 绘制逻辑，且 Overlay 保持永久禁用状态直到下次游戏重启
4. THE Web_Render_Engine SHALL 限制帧数据更新频率不超过 30fps，当 Overlay 内容无变化（即自上次纹理更新后 Web_Render_Engine 未产生新的位图帧）时跳过纹理更新
5. WHEN 游戏进程退出, THE DX_Hook_Module SHALL 在 3 秒内按逆序释放所有 D3D11 资源（RenderTargetView、ShaderResourceView、Texture2D）并移除所有 Hook，释放过程中任何单个资源释放失败不得阻塞后续资源的释放；若 3 秒超时则放弃剩余未释放资源并完成退出流程
6. IF DX_Hook_Module 在异常恢复后禁用了 Overlay, THEN THE BepInEx_Plugin SHALL 记录异常详情至 BepInEx 日志，包含异常类型和触发位置
7. WHILE Overlay_System 处于运行状态, THE Overlay_System SHALL 将自身总内存占用（含纹理缓冲区、共享内存、渲染资源）控制在 50MB 以内
