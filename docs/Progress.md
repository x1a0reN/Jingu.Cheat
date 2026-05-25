# 进度与成果

记录 JinguCheat 从零到可用的关键里程碑、当前能力、以及下一步路线。

## 里程碑（按时间顺序）

### M1 — 脱离 BepInEx
- 删除所有 BepInEx 引用 / `JinguCheatPlugin : BaseUnityPlugin`
- 自建 winhttp.dll 代理（PE forwarder + DllMain worker）
- Mono Embedding API 直接调 `domain_assembly_open + runtime_invoke` 加载托管 DLL
- 不修改 `Assembly-CSharp.dll`、不依赖 doorstop / BepInEx / Harmony

### M2 — 主线程 hop
- 发现 Unity China 把 `UnityEngine.LowLevel.PlayerLoop` 整族 strip
- 改用 `Camera.onPreCull + RenderPipelineManager.beginCameraRendering + SceneManager.sceneLoaded` 三重订阅
- worker 线程 `MainThreadDispatcher.Schedule(Action)` → 主线程异步执行
- 在主线程上 `new GameObject + DontDestroyOnLoad + AddComponent<JinguCheatComponent>`

### M3 — Strip API 大清扫
- 编写 `tools/StripCheck`：Cecil 静态扫描器，对游戏 Managed 目录做 `Resolve()`
- 替换全部精简 API：`Stopwatch.StartNew → Time.realtimeSinceStartup`、
  `Queue.ToArray → for+Dequeue`、`Task.Wait(TimeSpan) → Wait(int)`、
  `Enum.TryParse → Enum.Parse + try/catch`、`UriBuilder → 手写 percent-decode`
- 详见 [`StripWorkarounds.md`](StripWorkarounds.md)

### M4 — 输入系统
- 热键：`UnityEngine.Input` 被 strip → 反射 `Unity.InputSystem.Keyboard.current.homeKey.wasPressedThisFrame`
- 鼠标：`WH_MOUSE_LL` 全局低级 hook，visible 时拦截、写命名共享内存
- 键盘：`WH_KEYBOARD_LL` 同模式，含 `ToUnicode` 解出来的 Char 字符
- 坐标缩放：游戏窗口 → 1920×1080 WebUI 坐标系自动换算
- MOVE 永远放行（不冻光标）；BUTTON / WHEEL / KEY 才吃掉

### M5 — Web UI 渲染（跨进程）
- CefSharp 内部依赖 `System.ModuleHandle` / `System.Drawing.Common` / `MMF` 整族（全 strip）
- 解法：CefSharp 跑独立 `JinguCheat.WebHost.exe` 子进程（完整 .NET 4.7.2）
- BGRA 帧通过 Win32 命名共享内存 `Local\JinguCheat.WebUI.Frame` 推给游戏侧
- `JinguOverlay.Native.dll` 用 kiero2 hook DX11 SwapChain.Present，把 BGRA 贴到 SwapChain
- 鼠标 / 键盘 IPC 反向（游戏 → WebHost）：环形队列 MMF + reader 线程喂给 `browser.GetBrowserHost()`

### M6 — UI 设计语言
- 参考 [TRICKER](../TRICKER-main) 设计令牌，复刻 tokens.css
- 玻璃强容器 + 主题色（5 套：紫 / 墨绿 / 黄铜 / 砖红 / 雾蓝）+ 持久化
- 4 张静态背景图（`backgrounds/1-4.png`）+ HUD 切换器
- 浮动窗口 + 拖动标题栏 + 8 方向 resize + 内容自适应
- Tab：滑动 pill + spring overshoot 曲线 + 拖拽 / 键盘左右切换
- Slider：fill/unfill 双色 + 刻度（已通过变主题色）+ 同心环 handle + 280ms 弹性追随
- Toggle：液态拉长 + spring 回弹
- Button：涟漪 + 抬升
- Input：透明融入式 + focus 弹性

### M7 — 发布工具链
- `Deploy.ps1` 开发机一键编译 + 部署到测试游戏目录
- `Pack.ps1` 打包用户发布版 zip
- `package/Install.bat` + `Uninstall.bat` 用户傻瓜安装/卸载
- 用户**不需要任何前置运行时**（CefSharp + Chromium 完全自带）

## 当前能力清单

| 维度 | 能力 |
|---|---|
| 注入 | winhttp 代理，无需修改游戏文件 |
| 加载 | Mono Embedding，纯托管 DLL，热键 Home 呼出 |
| 兼容 | 完全规避 Unity China 精简 API（StripCheck 全绿） |
| 输入 | 鼠标全功能 / 键盘含 IME 字符 / Toggle 热键不被吃 |
| 渲染 | CefSharp 60fps 离屏渲染 → DX11 全屏 quad 上屏 |
| UI | TRICKER 风浮窗，主题/背景可换，全套动效 |
| 窗口 | 拖动 / 8 方向 resize / 位置尺寸持久化 |
| 性能 | 鼠标 1000Hz polling、UI 60fps、不影响游戏帧率 |
| 部署 | 一个 zip + Install.bat，用户零依赖 |

## 已知的非阻塞问题

- **CefSharp 包仍报 NU1903 已知漏洞警告** —— 子进程隔离 + 不连外网，影响可控
- **背景图缩略图在 HUD swatch 上略糊** —— 因为 swatch 只有 14×14，不是大问题
- **首次启动 WebHost 起步约 1.5s** —— Chromium 进程启动开销，首帧前 panel 显示空白
- **resize 期间帧率会瞬时降到 ~30fps** —— DX11 重建 backbuffer 必然过程

## 下一步路线（按优先级）

1. **真正的修改器逻辑**（当前 panel 都是占位 UI，没有跟游戏内存交互）
   - 找 PlayerController / 属性结构体偏移
   - Harmony 替代品：自写 IL hook 或直接走 Cecil patching
2. **配置持久化** — 当前主题/背景在 localStorage，但其他业务参数没保存
3. **多语言** — 当前硬编码中文
4. **签名混淆** — 防小白杀软误报
5. **崩溃自动恢复** — WebHost 子进程崩了能自动重启

## 参考资料

- [Architecture.md](Architecture.md) — 架构详解
- [Building.md](Building.md) — 开发者构建指南
- [Packaging.md](Packaging.md) — 打包发布指南
- [StripWorkarounds.md](StripWorkarounds.md) — 精简 API 应对手册
