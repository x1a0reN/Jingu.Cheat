# 开发者构建指南

## 工具链

| 工具 | 版本 | 用途 |
|---|---|---|
| .NET SDK | 8.0+ | 编译 C# 项目 |
| Visual Studio 2022/2026 | 任一 | 提供 MSVC 工具链 + CMake + Ninja |
| CMake | 3.20+ | 构建 C++ 项目（Native Loader / Overlay Native） |
| PowerShell | 5.1+ | 跑 Deploy.ps1 / Pack.ps1 |
| 游戏拷贝 | `D:\Games\JinGu\` | 测试目标（StripCheck 也读这里的 Managed） |

## 项目清单

| 项目 | 类型 | 输出 |
|---|---|---|
| `src/JinguCheat.Overlay` | C# (.NET 4.7.2) | `JinguCheat.Overlay.dll`（托管插件主体） |
| `src/JinguCheat.WebHost` | C# (.NET 4.7.2) | `JinguCheat.WebHost.exe` + CefSharp 运行时 |
| `src/JinguCheat.Native.Loader` | C++ | `winhttp.dll`（注入入口） |
| `src/JinguOverlay.Native` | C++ | `JinguOverlay.Native.dll`（DX11 hook） |
| `tools/StripCheck` | C# (.NET 8) | `StripCheck.exe`（精简 API 静态扫描） |

## 一键编译 + 部署（开发机）

```powershell
powershell -ExecutionPolicy Bypass -File .\Deploy.ps1
```

`Deploy.ps1` 会：
1. 编译 `JinguCheat.Overlay`
2. 编译 `JinguCheat.WebHost`
3. CMake 配置/编译 `JinguCheat.Native.Loader`
4. CMake 配置/编译 `JinguOverlay.Native`
5. 部署到 `D:\Games\JinGu\`：
   - 复制系统 winhttp.dll → `winhttp_orig.dll`（首次部署）
   - `winhttp.dll`、`JinguCheat\` 全套
6. 清掉旧 BepInEx 残留（如有）

参数：
- `-GameDir 'D:\Games\JinGu'` — 切其他游戏目录
- `-SkipBuild` — 只部署不重 build

## 单独编译某一项

```powershell
# C# 项目
& "C:\Program Files\dotnet\dotnet.exe" build src\JinguCheat.Overlay\JinguCheat.Overlay.csproj -c Release
& "C:\Program Files\dotnet\dotnet.exe" build src\JinguCheat.WebHost\JinguCheat.WebHost.csproj -c Release

# C++ 项目（需要 VsDevCmd）
$vs = "D:\Program Files\Visual Studio 2026\Common7\Tools\VsDevCmd.bat"
cmd /c "`"$vs`" -arch=amd64 -host_arch=amd64 && cmake -S src\JinguCheat.Native.Loader -B src\JinguCheat.Native.Loader\build -G Ninja -DCMAKE_BUILD_TYPE=Release"
cmd /c "`"$vs`" -arch=amd64 -host_arch=amd64 && cmake --build src\JinguCheat.Native.Loader\build --config Release"
```

## StripCheck 静态扫描

每次改完 `JinguCheat.Overlay` 都跑一遍，确保没引入被 Unity China 精简的 API：

```powershell
& "C:\Program Files\dotnet\dotnet.exe" run --project tools\StripCheck\StripCheck.csproj -c Release -- "D:\Games\JinGu\JinGu_Data\Managed" "src\JinguCheat.Overlay\bin\Release\net472\JinguCheat.Overlay.dll"
```

输出 `OK: no missing API references detected.` 才算通过。

详见 [`StripWorkarounds.md`](StripWorkarounds.md) 已知的精简 API 与替代方案。

## 不进游戏快速调 WebUI

```
tools\JinguCheatPreview\index.html
```

浏览器打开，iframe 引用源码 `src\JinguCheat.Overlay\WebUI\Overlay.html`，改完
`.html / .css / .js` 点工具栏"刷新"立即可见，省去重 build / 进游戏的循环。

## 常见构建坑

- **CMake 报 "Generator does not match"** —— 删 `src\<project>\build` 整个目录重来
- **dotnet 报 NU1903 CefSharp 漏洞警告** —— 安全公告，可忽略
- **VsDevCmd 路径不一样** —— 改 `Deploy.ps1` 里的 `$vsDevCmd` 变量
- **游戏在跑导致 winhttp.dll 被占用** —— 部署前 `taskkill /F /IM JinGu.exe /T`
