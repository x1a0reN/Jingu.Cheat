# JinguCheat

> 今古群侠传（Unity 2021 / Mono / Unity China 精简运行时）的修改器框架。
> 不依赖 BepInEx，不修改 `Assembly-CSharp.dll`，通过自建 winhttp 代理 + Mono Embedding 注入。

![status](https://img.shields.io/badge/status-alpha-orange) ![target](https://img.shields.io/badge/target-Unity_2021_Mono-blue) ![strip](https://img.shields.io/badge/strip_API-clean-success)

## 总览

```
┌──────────────────────────────────────────────────────────────────┐
│ 游戏进程 (JinGu.exe / Unity China Mono)                          │
│                                                                  │
│   winhttp.dll  ←  伪装 winhttp 代理，启动入口                    │
│      │                                                            │
│      ↓ 后台线程：等待 mono-2.0-bdwgc.dll 加载 → 调 EntryPoint    │
│                                                                  │
│   JinguCheat.Overlay.dll (托管插件)                              │
│      │                                                            │
│      ├─ MainThreadDispatcher (Camera.onPreCull / SRP / Scene)    │
│      ├─ HotkeySystem (InputSystem.Keyboard.homeKey)              │
│      ├─ GameInputHook   (WH_MOUSE_LL    → MMF)                   │
│      ├─ GameKeyboardHook (WH_KEYBOARD_LL → MMF)                  │
│      ├─ SharedMemoryBridge (双缓冲 BGRA → DX11)                  │
│      └─ WebRenderEngine (从 MMF 拉 WebHost 帧)                   │
│      │                                                            │
│      ↓ 通过共享内存                                              │
│                                                                  │
│   JinguOverlay.Native.dll (DX11 hook，C++)                       │
│      └─ kiero2 → MinHook → Present/ResizeBuffers                 │
│         读 BGRA 帧 → 全屏 quad 贴到 SwapChain                    │
└──────────────────────────────────────────────────────────────────┘
                          ▲
                          │ 命名共享内存（Local\JinguCheat.WebUI.*）
                          ▼
┌──────────────────────────────────────────────────────────────────┐
│ JinguCheat.WebHost.exe  (.NET 4.7.2 子进程)                      │
│   CefSharp.OffScreen → 加载 Overlay.html → BGRA 帧               │
│   InputMmfReader / KeyboardMmfReader → 转发用户操作              │
└──────────────────────────────────────────────────────────────────┘
```

**核心创新**：CefSharp 内部依赖 `System.ModuleHandle`、`System.Drawing.Common` 等
被 Unity China 精简版 strip 的类型，无法在游戏 Mono 里加载。我们把 CefSharp
跑在独立子进程（完整 .NET Framework 4.7.2），通过 Win32 命名共享内存把 BGRA
帧 / 鼠标 / 键盘事件传递给游戏侧 hook。

## 项目结构

```
Jingu.Cheat/
├─ src/
│  ├─ JinguCheat.Overlay/          托管插件，由 Mono 加载
│  ├─ JinguCheat.WebHost/          辅助进程，承载 CefSharp
│  ├─ JinguCheat.Native.Loader/    winhttp.dll，启动入口
│  └─ JinguOverlay.Native/         DX11 hook，画 BGRA 到屏幕
├─ tools/
│  ├─ StripCheck/                  Cecil 静态扫描器
│  ├─ JinguCheatPreview/           浏览器预览页
│  └─ TrickerPreview/              UI 参考预览
├─ package/                        发布包脚手架
│  ├─ Install.bat
│  └─ Uninstall.bat
├─ docs/
│  ├─ Architecture.md              详细架构
│  ├─ Building.md                  开发者构建指南
│  ├─ Packaging.md                 打包发布指南
│  ├─ StripWorkarounds.md          Unity China 精简 API 应对清单
│  └─ Progress.md                  进度与里程碑
├─ Deploy.ps1                      开发机一键编译+部署到测试游戏目录
├─ Pack.ps1                        打包用户发布版 zip
└─ README.md                       本文件
```

## 状态

| 子系统 | 状态 |
|---|---|
| winhttp 代理 / Mono Embedding 注入 | ✅ |
| 主线程 hop（Camera.onPreCull + RPM + SceneManager 三重） | ✅ |
| 热键（Unity InputSystem.Keyboard） | ✅ |
| 鼠标 hook + IPC 转发到 CefSharp | ✅ |
| 键盘 hook + IPC（含 IME / 字符 / Char）转发 | ✅ |
| Web UI 渲染（CefSharp 子进程 + MMF + DX11 hook 上屏） | ✅ |
| 浮动窗口 + 拖动 + 8 方向 resize | ✅ |
| 主题切换（5 套）+ 背景切换（4 张图）+ 持久化 | ✅ |
| Tab 滑动 pill + 内容滑动手势切换 | ✅ |
| Slider / Toggle / Button / Input 全套动效 | ✅ |
| 一键打包发布（Pack.ps1 → zip + Install.bat） | ✅ |
| StripCheck 静态扫描门禁 | ✅ |

详见 [`docs/Progress.md`](docs/Progress.md)。

## 快速上手

### 用户（玩家）

下载 release zip，解压，双击 `Install.bat`，把 `JinGu.exe` 拖进去回车。
启动游戏，按 **Home** 呼出修改器面板。
卸载双击 `Uninstall.bat`。

### 开发者

```powershell
# 一键编译 + 部署到测试游戏目录（默认 D:\Games\JinGu）
powershell -ExecutionPolicy Bypass -File .\Deploy.ps1

# 打包发布版 zip（产物在 dist/）
powershell -ExecutionPolicy Bypass -File .\Pack.ps1 -Version 1.0.0

# 改 WebUI 不需要重启游戏：直接打开 tools/JinguCheatPreview/index.html，
# 修改 src/JinguCheat.Overlay/WebUI/*.{html,css,js}，浏览器刷新即看
```

详见：
- [`docs/Building.md`](docs/Building.md) — 工具链 / 编译细节
- [`docs/Packaging.md`](docs/Packaging.md) — 打包发布
- [`docs/Architecture.md`](docs/Architecture.md) — 注入链路 / 共享内存 / Hook 详解
- [`docs/StripWorkarounds.md`](docs/StripWorkarounds.md) — Unity China 精简 API 应对手册

## 许可

仅供学习交流，使用造成任何后果（账号封禁、存档损坏等）由使用者自负。

