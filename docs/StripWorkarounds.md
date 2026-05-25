# Unity China 精简 API 应对手册

> 本游戏使用 Unity 2021.3.15f1**c1**（中国特供版），其 `mscorlib.dll` 被大量
> strip。任何依赖被剥离 API 的代码（含 BepInEx、Harmony、CefSharp 等知名库）
> 在游戏 Mono 里加载即抛 `MissingMethodException` / `TypeLoadException`。
>
> 本文档记录所有已确认被 strip 的 API + 我们用的替代方案，每条都被
> [`tools/StripCheck`](../tools/StripCheck) 静态扫描门禁过。

## 检测方法

```powershell
& "C:\Program Files\dotnet\dotnet.exe" run --project tools\StripCheck\StripCheck.csproj -c Release -- `
  "D:\Games\JinGu\JinGu_Data\Managed" `
  "src\JinguCheat.Overlay\bin\Release\net472\JinguCheat.Overlay.dll"
```

`StripCheck` 用 Mono.Cecil 把 DLL 里所有 `MethodReference` / `FieldReference` /
`TypeReference` 拉出来，逐一对游戏 Managed 目录做 `.Resolve()`，解析失败的就是
被 strip 的。配 `probe` 子命令可单点查询某 type / member 是否存在。

## 已确认被 strip 的 API + 替代方案

### mscorlib / System

| 缺失 | 替代 |
|---|---|
| `File.WriteAllText / AppendAllText` | `FileStream + Encoding.UTF8.GetBytes` |
| `File.ReadAllLines` | `File.ReadAllBytes + Encoding.UTF8.GetString + StringReader` |
| `File.GetLastWriteTimeUtc` | `File.GetLastWriteTime`（非 UTC 版本仍在） |
| `Module.GetPEKind` | 不要用，改逻辑绕过 |
| `Stopwatch.StartNew / Stop / Reset / Restart / IsRunning` | `UnityEngine.Time.realtimeSinceStartup`（主线程读） |
| `Stopwatch` 类型本身在但仅剩 `.ctor / Start / ElapsedMilliseconds / ElapsedTicks` | 同上 |
| `Queue<T>.ToArray()` | `for + Dequeue` 手动 drain |
| `Task.Wait(TimeSpan)` | `Task.Wait((int)timeout.TotalMilliseconds)` |
| `Enum.TryParse<T>(...)` | `Enum.Parse(typeof(T), name, true)` + try/catch + `Enum.IsDefined` |
| `UriBuilder(string)` ctor 整族 | 自写 percent-decode（见 `PluginPaths.FileUriToLocalPath`） |
| `System.IO.MemoryMappedFiles.*` 整族 | Win32 `CreateFileMappingW + MapViewOfFile` 的 P/Invoke（见 `Win32SharedMemory.cs`） |
| `Microsoft.Win32.SafeHandles.SafeMemoryMappedViewHandle` | 同上，不再需要 |
| `System.IO.UnmanagedMemoryAccessor` | 同上 |
| `System.Diagnostics.Process.Id` (getter)` | 反射拿 `typeof(Process).GetProperty("Id")`，拿不到就 fallback |
| `System.Diagnostics.Process.Kill()` | `OpenProcess(PROCESS_TERMINATE) + TerminateProcess` |
| `ProcessStartInfo.WorkingDirectory` setter | 不设置，全部参数走绝对路径 |
| `System.Drawing.Common` 整族 | 不用 GDI+，纯 BGRA 内存填充；UI 渲染走 CefSharp 子进程 |
| `System.Security.Permissions.SecurityPermissionAttribute` | 编译期自动注入，运行时 CLR 跳过缺失 attr，**假阳性** |
| `System.Security.UnverifiableCodeAttribute` | 同上，**假阳性** |

### UnityEngine

| 缺失 | 替代 |
|---|---|
| `UnityEngine.LowLevel.PlayerLoop` 整族 | `Camera.onPreCull` + `RenderPipelineManager.beginCameraRendering` + `SceneManager.sceneLoaded` 三重订阅 |
| `RenderPipelineManager.beginFrameRendering`（add accessor） | 改用 `beginCameraRendering`（add accessor 仍在） |
| `UnityEngine.Input` 整个 type（CoreModule） | InputLegacy 模块的 `Input` 类型在但 `GetKeyDown` 等 strip |
| `UnityEngine.Input.GetKeyDown` 等 | 反射 `UnityEngine.InputSystem.Keyboard.current.<keyName>.wasPressedThisFrame`（见 `InputSystemProbe.cs`） |
| `GameObject.Find` | 用 `FindObjectsOfType` / 自己保存引用 |

## 已确认仍可用的关键 API

| API | 来源 |
|---|---|
| `FileStream` / `Encoding.UTF8.GetBytes` | mscorlib，做日志/配置 |
| `Stopwatch()` + `.Start()` + `.ElapsedMilliseconds` | System.dll |
| `Queue<T>.Count / Enqueue / Dequeue / Clear` | mscorlib |
| `Thread.Start / Join` / `ManualResetEventSlim` | mscorlib |
| `Task.Run / Task.Wait(int)` | mscorlib |
| `Enum.Parse(Type, string, bool)` / `IsDefined` | mscorlib |
| `Process.Start / HasExited / WaitForExit` | System.dll |
| `Camera.onPreCull / onPreRender / onPostRender / current / main` | CoreModule |
| `Camera/CameraCallback` 委托类型 | CoreModule |
| `RenderPipelineManager.beginCameraRendering` (add accessor) | CoreModule |
| `SceneManager.sceneLoaded` | CoreModule |
| `Application.quitting / isPlaying` | CoreModule |
| `GameObject..ctor / AddComponent / DontDestroyOnLoad` | CoreModule |
| `MonoBehaviour / StartCoroutine / WaitForEndOfFrame` | CoreModule |
| `Time.frameCount / realtimeSinceStartup` | CoreModule |
| `Event.current / keyCode / type / isKey` | IMGUIModule |
| `UnityEngine.InputSystem.Keyboard.current` 全家桶 | Unity.InputSystem |
| `Win32 P/Invoke` 全部 | kernel32 / user32 |

## 历史尝试（已弃）

完整失败记录：

1. **BepInEx 5.x** —— 依赖被 strip 的 mscorlib API（WriteAllText / ReadAllLines /
   GetLastWriteTimeUtc / Module.GetPEKind 等），逐个 patch 不现实，且 Preloader
   后注入 + assembly patching 在 Unity China 上崩。
2. **自定义 Doorstop + BepInEx fork** —— Preloader 在 Unity China 上行为不稳，
   Mono 嵌入路径与标准 Unity 不同。
3. **修改 ScriptingAssemblies.json** —— JSON 序列化容易破坏文件，丢 BOM 即崩。
4. **修改 Assembly-CSharp.dll** —— 可行但每次更新都要重新 patch，与"零侵入"目标冲突。
5. **CefSharp 直接进游戏 Mono** —— `System.ModuleHandle`、`System.Drawing.Common`
   被 strip，类加载即 TypeLoadException。改为子进程 + 跨进程共享内存方案。

## 黄金法则

> **改完 `JinguCheat.Overlay` 必跑一次 StripCheck**。任何新加的 .NET API
> 引用如果在游戏 Managed 目录解析不到，就属于"运行时定时炸弹"。
