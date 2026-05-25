# 架构详解

## 1. 加载链

游戏启动后，Windows PE loader 看到 `winhttp.dll` 就在 `JinGu.exe` 同目录，按
[DLL 搜索顺序](https://learn.microsoft.com/en-us/windows/win32/dlls/dynamic-link-library-search-order)
优先加载我们的，而不是系统 `C:\Windows\System32\winhttp.dll`。

```
JinGu.exe 启动
   └─ 加载 winhttp.dll （我们的）
        ├─ DllMain → 启动后台 worker 线程
        ├─ winhttp 全部公开导出 forward 到 winhttp_orig.dll
        │   (#pragma comment(linker, "/EXPORT:Foo=winhttp_orig.Foo"))
        └─ worker 线程
             ├─ GetModuleHandle 等待 mono-2.0-bdwgc.dll / mono-2.0-boehm.dll
             ├─ GetProcAddress 拿到 mono_get_root_domain 等导出
             ├─ 轮询 mono_get_root_domain() 直到非空
             ├─ mono_thread_attach
             ├─ mono_domain_assembly_open(JinguCheat.Overlay.dll)
             └─ mono_runtime_invoke(EntryPoint::Init)
```

详见 `src/JinguCheat.Native.Loader/src/MonoLoader.cpp`。

## 2. 主线程 hop

`mono_runtime_invoke` 进入 `EntryPoint::Init` 时**所在线程是 worker 线程**，
不是 Unity 主线程。任何 `new GameObject` / `AddComponent` 在 worker 线程上
都会让 Unity 直接挂掉。

我们用三重信标订阅，确保第一次能 hop 到主线程：

```csharp
Camera.onPreCull += pump;                                  // Built-in 渲染管线
RenderPipelineManager.beginCameraRendering += pump;        // URP / HDRP（本游戏）
SceneManager.sceneLoaded += pump;                          // 极早期注入兜底
```

任意一个先触发就 drain `MainThreadDispatcher` 的待执行队列。

> ⚠ `UnityEngine.LowLevel.PlayerLoop` 在 Unity China 精简版被 strip 掉，无法
> 使用业内常见的 PlayerLoop 注入。

## 3. Web UI 渲染（跨进程方案）

CefSharp 内部依赖以下被 strip 的类型：
- `System.ModuleHandle`
- `System.Drawing.Common` 整族
- `System.IO.MemoryMappedFiles` 整族

任何 CefSharp 类的加载会立刻 `TypeLoadException`，整个插件挂掉。

**解法**：CefSharp 跑在独立 `.NET Framework 4.7.2` 进程 `JinguCheat.WebHost.exe`，
通过 Win32 命名共享内存（`Local\JinguCheat.WebUI.*`）传递：

| MMF 名称 | 方向 | 内容 |
|---|---|---|
| `Local\JinguCheat.WebUI.Frame` | WebHost → 游戏 | 最新 BGRA 帧（1920×1080 上限）+ sequence |
| `Local\JinguCheat.WebUI.Input` | 游戏 → WebHost | 鼠标事件环形队列 |
| `Local\JinguCheat.WebUI.KeyInput` | 游戏 → WebHost | 键盘事件环形队列 |

游戏侧不能用 `MemoryMappedFile`（被 strip），全部走
`kernel32!CreateFileMappingW + MapViewOfFile` 的 P/Invoke 实现，见
`src/JinguCheat.Overlay/Rendering/Win32SharedMemory.cs`。

## 4. 输入转发

呼出 panel 时鼠标 / 键盘必须能交互。我们用全局 LL hook：

```
WH_MOUSE_LL / WH_KEYBOARD_LL
   ↓ Overlay.IsVisible == true
   ↓ visible 时拦截事件，吃掉不让游戏看见
   ↓ 写入 MMF 队列
WebHost 消费者线程
   ↓ CefSharp browser.GetBrowserHost().SendMouseEvent / SendKeyEvent
HTML 收到 event，正常 mousedown / mousemove / keydown / input
```

特别处理：
- **WM_MOUSEMOVE** 不能吃，否则系统光标卡死；只复制一份给 panel
- **Toggle 热键 (Home)** 不拦截，让游戏侧 HotkeySystem 能切回 visible=false
- **键盘** 同时推 `KeyDown/KeyUp` 和 `ToUnicode` 解出来的 `Char`，覆盖 IME / 大小写 / Shift+符号
- **坐标换算**：游戏窗口可能是 1024×576，但 WebHost 渲染 1920×1080，hook
  里把客户区坐标缩放到 `(x * 1920 / clientW, y * 1080 / clientH)`

## 5. DX11 上屏

`JinguOverlay.Native.dll` 用
[kiero2](https://github.com/Rebzzel/kiero) + MinHook hook
`IDXGISwapChain::Present`：

1. 收到 Present 时检查 SharedMemoryBridge.Visible
2. 如果可见：从 BGRA 帧 buffer 创建 D3D11 dynamic texture
3. SaveState → 全屏 quad blend → RestoreState
4. 让原 Present 继续

整段在 ~3000 行 C++ 内完成，详见 `src/JinguOverlay.Native/Renderer/OverlayRenderer.cpp`。
