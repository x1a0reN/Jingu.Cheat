# ============================================================
#  Pack.ps1 — 打包发布版给用户
#
#  用法：
#    powershell -ExecutionPolicy Bypass -File .\Pack.ps1
#
#  产物：
#    dist\JinguCheat-<version>.zip
#
#  内容：
#    Install.bat
#    Uninstall.bat
#    README.txt
#    winhttp.dll
#    JinguCheat\
#      JinguCheat.Overlay.dll
#      JinguOverlay.Native.dll
#      icon.png
#      WebUI\...
#      JinguCheat.WebHost\...
# ============================================================

[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

$dotnet  = "C:\Program Files\dotnet\dotnet.exe"
$vsDev   = "D:\Program Files\Visual Studio 2026\Common7\Tools\VsDevCmd.bat"

function Log([string]$msg) { Write-Host "[Pack] $msg" -ForegroundColor Cyan }

# ──────────────────────────────────────────────
# 1. 编译（可跳过）
# ──────────────────────────────────────────────
if (-not $SkipBuild) {
    Log "编译 JinguCheat.Overlay (Release)..."
    & $dotnet build "$root\src\JinguCheat.Overlay\JinguCheat.Overlay.csproj" -c Release -v minimal --nologo
    if ($LASTEXITCODE -ne 0) { throw "JinguCheat.Overlay 编译失败" }

    Log "编译 WebHost (Release)..."
    & $dotnet build "$root\src\JinguCheat.WebHost\JinguCheat.WebHost.csproj" -c Release -v minimal --nologo
    if ($LASTEXITCODE -ne 0) { throw "JinguCheat.WebHost 编译失败" }

    $loaderBuild = "$root\src\JinguCheat.Native.Loader\build"
    if (-not (Test-Path "$loaderBuild\CMakeCache.txt")) {
        Log "首次配置 CMake (Native Loader)..."
        cmd /c "`"$vsDev`" -arch=amd64 -host_arch=amd64 && cmake -S `"$root\src\JinguCheat.Native.Loader`" -B `"$loaderBuild`" -G Ninja -DCMAKE_BUILD_TYPE=Release"
    }
    Log "编译 Native Loader..."
    cmd /c "`"$vsDev`" -arch=amd64 -host_arch=amd64 && cmake --build `"$loaderBuild`" --config Release"
    if ($LASTEXITCODE -ne 0) { throw "Native Loader 编译失败" }

    if (Test-Path "$root\src\JinguOverlay.Native\CMakeLists.txt") {
        $natBuild = "$root\src\JinguOverlay.Native\build"
        if (-not (Test-Path "$natBuild\CMakeCache.txt")) {
            cmd /c "`"$vsDev`" -arch=amd64 -host_arch=amd64 && cmake -S `"$root\src\JinguOverlay.Native`" -B `"$natBuild`" -G Ninja -DCMAKE_BUILD_TYPE=Release"
        }
        Log "编译 JinguOverlay.Native..."
        cmd /c "`"$vsDev`" -arch=amd64 -host_arch=amd64 && cmake --build `"$natBuild`" --config Release"
    }
}

# ──────────────────────────────────────────────
# 2. 准备临时打包目录
# ──────────────────────────────────────────────
$dist = "$root\dist"
if (-not (Test-Path $dist)) { New-Item -ItemType Directory -Path $dist | Out-Null }

$staging = "$dist\_staging"
if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
New-Item -ItemType Directory -Path $staging | Out-Null

Log "复制安装/卸载脚本..."
Copy-Item "$root\package\Install.bat" "$staging\" -Force
Copy-Item "$root\package\Uninstall.bat" "$staging\" -Force

Log "生成 README.txt..."
@"
JinguCheat v$Version

【安装】
  方法 1（推荐）：把整个文件夹解压到任意位置，双击 Install.bat，
                  把游戏 JinGu.exe 拖入窗口然后回车。
  方法 2：把所有文件直接放到游戏目录（与 JinGu.exe 同级），
          双击 Install.bat 自动安装。

【使用】
  启动游戏，按 [Home] 键呼出 / 隐藏修改器面板。

【卸载】
  双击 Uninstall.bat。

【日志位置】（出问题时贴给作者排查）
  <游戏目录>\JinguCheat.loader.log         winhttp 注入日志
  <游戏目录>\JinguCheat\JinguCheat.log     插件运行日志
  <游戏目录>\JinguCheat\JinguCheat.WebHost.log   WebUI 子进程日志

【常见问题】
  Q: 游戏启动闪退？
  A: 多半 winhttp_orig.dll 没复制成功。用管理员身份运行 Install.bat 再试。

  Q: 按 Home 没反应？
  A: 看 JinguCheat.loader.log 里有没有 "Mono module detected"。
     没有的话说明注入没成功，可能是杀软拦截。

  Q: 修改器界面糊了？
  A: 看 JinguCheat\JinguCheat.WebHost.log 有没有 "Browser load completed"。
"@ | Set-Content -Encoding UTF8 "$staging\README.txt"

# ──────────────────────────────────────────────
# 3. 复制运行时产物
# ──────────────────────────────────────────────
Log "复制 winhttp.dll..."
Copy-Item "$root\src\JinguCheat.Native.Loader\build\bin\winhttp.dll" "$staging\winhttp.dll" -Force

Log "复制插件目录..."
$pluginDir = "$staging\JinguCheat"
New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null

$pluginBin = "$root\src\JinguCheat.Overlay\bin\Release\net472"
Copy-Item "$pluginBin\JinguCheat.Overlay.dll" $pluginDir -Force

# WebUI 资源
$webDst = Join-Path $pluginDir 'WebUI'
New-Item -ItemType Directory -Path $webDst -Force | Out-Null
Copy-Item "$pluginBin\WebUI\*" $webDst -Recurse -Force

# 图标
if (Test-Path "$pluginBin\icon.png") {
    Copy-Item "$pluginBin\icon.png" $pluginDir -Force
}

# Native overlay
$natDll = "$root\src\JinguOverlay.Native\build\bin\JinguOverlay.Native.dll"
if (Test-Path $natDll) {
    Copy-Item $natDll $pluginDir -Force
}

# WebHost 子进程
$hostBin = "$root\src\JinguCheat.WebHost\bin\Release\net472"
$hostDst = Join-Path $pluginDir 'JinguCheat.WebHost'
New-Item -ItemType Directory -Path $hostDst -Force | Out-Null
Copy-Item "$hostBin\*" $hostDst -Recurse -Force
$cefCache = Join-Path $hostDst 'cef_cache'
if (Test-Path $cefCache) { Remove-Item $cefCache -Recurse -Force -EA 0 }

$fileCount = (Get-ChildItem $staging -Recurse -File | Measure-Object).Count
$totalSize = (Get-ChildItem $staging -Recurse -File | Measure-Object -Sum Length).Sum
Log ("Package contents: {0} files, {1:N1} MB" -f $fileCount, ($totalSize/1MB))

# ──────────────────────────────────────────────
# 4. 压缩
# ──────────────────────────────────────────────
$zipPath = "$dist\JinguCheat-$Version.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

Log "压缩 -> $zipPath"
Compress-Archive -Path "$staging\*" -DestinationPath $zipPath -CompressionLevel Optimal

$zipSize = (Get-Item $zipPath).Length
Log ("ZIP size: {0:N1} MB" -f ($zipSize/1MB))

Remove-Item $staging -Recurse -Force

Log "完成。发给用户的就是 $zipPath"
