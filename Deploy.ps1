# JinguCheat 一键部署（独立加载器版本，不依赖 BepInEx）
# 用法：powershell -ExecutionPolicy Bypass -File .\Deploy.ps1
#       powershell -ExecutionPolicy Bypass -File .\Deploy.ps1 -GameDir 'D:\Games\JinGu' -SkipBuild

[CmdletBinding()]
param(
    [string]$GameDir = "D:\Games\JinGu",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

$dotnet = "C:\Program Files\dotnet\dotnet.exe"
$vsDevCmd = "D:\Program Files\Visual Studio 2026\Common7\Tools\VsDevCmd.bat"

function Log([string]$msg) {
    Write-Host "[Deploy] $msg" -ForegroundColor Cyan
}

if (-not (Test-Path $GameDir)) {
    throw "GameDir 不存在: $GameDir"
}

# ─────────────────────────────────────────────────────────────────────────────
# 1. 编译
# ─────────────────────────────────────────────────────────────────────────────
if (-not $SkipBuild) {
    Log "编译托管插件 JinguCheat.Overlay (Release)..."
    & $dotnet build "$root\src\JinguCheat.Overlay\JinguCheat.Overlay.csproj" -c Release -v minimal --nologo
    if ($LASTEXITCODE -ne 0) { throw "JinguCheat.Overlay 编译失败" }

    Log "编译 WebHost (CefSharp.OffScreen 宿主)..."
    & $dotnet build "$root\src\JinguCheat.WebHost\JinguCheat.WebHost.csproj" -c Release -v minimal --nologo
    if ($LASTEXITCODE -ne 0) { throw "JinguCheat.WebHost 编译失败" }

    $loaderDir  = "$root\src\JinguCheat.Native.Loader"
    $loaderBuild= "$loaderDir\build"
    if (-not (Test-Path "$loaderBuild\CMakeCache.txt")) {
        Log "首次配置 CMake (Native Loader)..."
        cmd /c "`"$vsDevCmd`" -arch=amd64 -host_arch=amd64 && cmake -S `"$loaderDir`" -B `"$loaderBuild`" -G Ninja -DCMAKE_BUILD_TYPE=Release"
        if ($LASTEXITCODE -ne 0) { throw "Native Loader CMake 配置失败" }
    }
    Log "编译 Native Loader (winhttp.dll)..."
    cmd /c "`"$vsDevCmd`" -arch=amd64 -host_arch=amd64 && cmake --build `"$loaderBuild`" --config Release"
    if ($LASTEXITCODE -ne 0) { throw "Native Loader 编译失败" }

    if (Test-Path "$root\src\JinguOverlay.Native\CMakeLists.txt") {
        $natBuild = "$root\src\JinguOverlay.Native\build"
        if (-not (Test-Path "$natBuild\CMakeCache.txt")) {
            Log "首次配置 CMake (Overlay Native)..."
            cmd /c "`"$vsDevCmd`" -arch=amd64 -host_arch=amd64 && cmake -S `"$root\src\JinguOverlay.Native`" -B `"$natBuild`" -G Ninja -DCMAKE_BUILD_TYPE=Release"
        }
        Log "编译 JinguOverlay.Native..."
        cmd /c "`"$vsDevCmd`" -arch=amd64 -host_arch=amd64 && cmake --build `"$natBuild`" --config Release"
        if ($LASTEXITCODE -ne 0) { Log "  WARN: JinguOverlay.Native 编译失败（忽略，DX11 渲染功能不可用）" }
    }
}

# ─────────────────────────────────────────────────────────────────────────────
# 2. 部署
# ─────────────────────────────────────────────────────────────────────────────
Log "部署到 $GameDir ..."

# 2.0 清掉 plugin 目录里旧的 CefSharp / chrome*.dll / vk_*.dll 等（之前留下的）
#     这些 dll 在 plugin 目录会被 Mono 加载触发 strip 类型加载错误
if (Test-Path (Join-Path $GameDir 'JinguCheat')) {
    $old = Join-Path $GameDir 'JinguCheat'
    foreach ($pat in @('CefSharp*.dll', 'chrome_*.dll', 'libcef.dll', 'libEGL.dll',
                       'libGLESv2.dll', 'd3dcompiler_*.dll', 'dxcompiler.dll', 'dxil.dll',
                       'vk_swiftshader.dll', 'vulkan-1.dll', 'icudtl.dat',
                       'CefSharp.BrowserSubprocess.exe', 'snapshot_blob.bin', 'v8_context_snapshot.bin')) {
        Get-ChildItem -Path $old -Filter $pat -ErrorAction SilentlyContinue | ForEach-Object {
            Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue
        }
    }
}

# 2.1 备份并替换 winhttp
$systemWinhttp = Join-Path $env:SystemRoot "System32\winhttp.dll"
$origCopy = Join-Path $GameDir "winhttp_orig.dll"
if (-not (Test-Path $origCopy)) {
    Log "  拷贝系统 winhttp.dll -> winhttp_orig.dll (转发宿主)"
    Copy-Item $systemWinhttp -Destination $origCopy -Force
}

$ourWinhttp = "$root\src\JinguCheat.Native.Loader\build\bin\winhttp.dll"
if (-not (Test-Path $ourWinhttp)) {
    throw "未找到 Native Loader 输出: $ourWinhttp"
}
Copy-Item $ourWinhttp -Destination (Join-Path $GameDir "winhttp.dll") -Force
Log "  -> winhttp.dll (proxy)"

# 2.2 插件目录
$pluginDir = Join-Path $GameDir "JinguCheat"
if (-not (Test-Path $pluginDir)) {
    New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null
}

$pluginBin = "$root\src\JinguCheat.Overlay\bin\Release\net472"
if (-not (Test-Path "$pluginBin\JinguCheat.Overlay.dll")) {
    throw "未找到托管插件输出: $pluginBin\JinguCheat.Overlay.dll"
}

# 复制托管插件主体（仅必要的内容）
Copy-Item "$pluginBin\JinguCheat.Overlay.dll" -Destination $pluginDir -Force
if (Test-Path "$pluginBin\JinguCheat.Overlay.pdb") {
    Copy-Item "$pluginBin\JinguCheat.Overlay.pdb" -Destination $pluginDir -Force
}
Log "  -> JinguCheat\JinguCheat.Overlay.dll"

# 已不再需要在 plugin 目录里放 CefSharp / 其它 dll；CefSharp 全部放在 WebHost 子目录里
# （游戏 Mono 加载这些 dll 会触发 strip 类型加载错误）

# 复制 WebUI 资源
$webSrc = "$pluginBin\WebUI"
if (Test-Path $webSrc) {
    $webDst = Join-Path $pluginDir 'WebUI'
    if (-not (Test-Path $webDst)) { New-Item -ItemType Directory -Path $webDst -Force | Out-Null }
    Copy-Item "$webSrc\*" -Destination $webDst -Recurse -Force
    Log "  -> JinguCheat\WebUI"
}

# 2.2.b WebHost 子进程目录（独立的 .NET 4.7.2 进程，CefSharp 全在这）
$hostBin = "$root\src\JinguCheat.WebHost\bin\Release\net472"
if (-not (Test-Path "$hostBin\JinguCheat.WebHost.exe")) {
    throw "未找到 WebHost 输出: $hostBin\JinguCheat.WebHost.exe"
}
$hostDst = Join-Path $pluginDir 'JinguCheat.WebHost'
if (Test-Path $hostDst) { Remove-Item $hostDst -Recurse -Force }
New-Item -ItemType Directory -Path $hostDst -Force | Out-Null
# 全量复制 WebHost 输出（含 CefSharp / libcef / 子进程 exe / pdb / runtimes）
Copy-Item "$hostBin\*" -Destination $hostDst -Recurse -Force
# 排除 cef_cache（可能被运行时创建）
$cefCache = Join-Path $hostDst 'cef_cache'
if (Test-Path $cefCache) { Remove-Item $cefCache -Recurse -Force -ErrorAction SilentlyContinue }
$exeCount = (Get-ChildItem $hostDst -Recurse -File | Measure-Object).Count
Log "  -> JinguCheat\JinguCheat.WebHost\ ($exeCount 个文件)"

# 复制 native overlay dll（如已编译）
$natDll = "$root\src\JinguOverlay.Native\build\bin\JinguOverlay.Native.dll"
if (Test-Path $natDll) {
    Copy-Item $natDll -Destination $pluginDir -Force
    Log "  -> JinguCheat\JinguOverlay.Native.dll"
}

# 2.3 清理旧 BepInEx 残留（如果之前部署过）
foreach ($leg in @('BepInEx', 'doorstop_config.ini', 'JinguDoorstop.log',
                   'preloader_*.log', '.doorstop_version')) {
    $p = Join-Path $GameDir $leg
    Get-Item $p -ErrorAction SilentlyContinue | ForEach-Object {
        try {
            if ($_.PSIsContainer) { Remove-Item $_.FullName -Recurse -Force }
            else { Remove-Item $_.FullName -Force }
            Log "  清理旧文件: $($_.Name)"
        } catch { }
    }
}

Log "完成。日志位置:"
Log "  $GameDir\JinguCheat.loader.log               (winhttp 注入日志)"
Log "  $GameDir\JinguCheat\JinguCheat.log           (托管插件运行日志)"
Log "  $GameDir\JinguCheat\JinguCheat.cfg           (插件配置)"
Log "  $GameDir\JinguCheat\JinguCheat.WebHost.log   (WebHost 子进程日志)"
