# 打包发布指南

把项目打成一个用户能直接双击安装的 zip。

## 前置

确保所有项目已编译过一次（`Deploy.ps1` 会顺带编译）。如果你刚编完 Deploy 过，
直接跳到下面的"打包"步骤即可，加 `-SkipBuild`。

## 打包

```powershell
powershell -ExecutionPolicy Bypass -File .\Pack.ps1
# 或指定版本号
powershell -ExecutionPolicy Bypass -File .\Pack.ps1 -Version 1.0.1
# 或跳过编译
powershell -ExecutionPolicy Bypass -File .\Pack.ps1 -SkipBuild
```

产物：

```
dist\JinguCheat-<version>.zip
```

zip 解压后结构：

```
JinguCheat-<version>\
├─ Install.bat                            ← 用户双击安装
├─ Uninstall.bat                          ← 用户双击卸载
├─ README.txt                             ← 用户看的说明
├─ winhttp.dll                            ← 注入入口
└─ JinguCheat\
   ├─ JinguCheat.Overlay.dll              ← 托管插件主体
   ├─ JinguOverlay.Native.dll             ← DX11 hook
   ├─ icon.png                            ← 标题栏图标
   ├─ WebUI\                              ← UI 资源
   │  ├─ Overlay.html
   │  ├─ Overlay.css
   │  ├─ Overlay.js
   │  ├─ tokens.css
   │  └─ backgrounds\1.png ~ 4.png
   └─ JinguCheat.WebHost\                 ← CefSharp 子进程（~85 文件）
      ├─ JinguCheat.WebHost.exe
      ├─ CefSharp.BrowserSubprocess.exe
      ├─ libcef.dll
      └─ ...
```

预估体积约 90-120 MB（CefSharp + Chromium 占大头，无法精简）。

## 用户视角的安装方式

`Install.bat` 三种方式都支持：

1. **解压到任意位置 → 双击 Install.bat → 拖入 JinGu.exe** ← 最傻瓜
2. **解压到游戏根目录 → 双击 Install.bat** ← 自动识别同目录有 JinGu.exe
3. **命令行**：`Install.bat "D:\Games\JinGu"`

`Install.bat` 内部做三件事：
1. 复制 `C:\Windows\System32\winhttp.dll` → 游戏目录 `winhttp_orig.dll`（forwarder 转发宿主）
2. 复制 `winhttp.dll` 到游戏根
3. 复制 `JinguCheat\` 整个目录到游戏根

> 💡 用户**不需要**装任何 .NET / VC++ 运行时 —— CefSharp + Chromium 完全自带，
> 我们的 native loader 不依赖任何第三方运行时。

## 卸载

`Uninstall.bat` 删除：
- `winhttp.dll`
- `winhttp_orig.dll`
- `JinguCheat\` 整目录
- `JinguCheat.loader.log`

游戏自身文件不动。

## 给用户排错

先让用户把这三个日志贴你：

```
<游戏目录>\JinguCheat.loader.log               winhttp 注入日志
<游戏目录>\JinguCheat\JinguCheat.log           插件运行日志
<游戏目录>\JinguCheat\JinguCheat.WebHost.log   WebUI 子进程日志
```

常见问题速查：

| 现象 | 看哪 | 多半原因 |
|---|---|---|
| 闪退 / 启动失败 | loader.log | `winhttp_orig.dll` 没复制成功 → 让用户管理员身份重跑 Install |
| 启动正常但按 Home 没反应 | loader.log 末尾 | 没看到 "Mono module detected" → 杀软拦截了 hook |
| 按 Home 出来面板但内容空 | WebHost.log | "Browser load completed" 缺失 → CefSharp 解压不完整 |
| 面板出来鼠标穿透 | JinguCheat.log | "WH_MOUSE_LL installed" 缺失 → UAC / 杀软拦截 hook |

## 给开发者：从源码到 zip 的全流程

```powershell
# 1. 拉代码
git clone <repo>

# 2. 一键打包（含全量编译）
powershell -ExecutionPolicy Bypass -File .\Pack.ps1 -Version 1.0.0

# 3. 产物
dir dist\
```

`Pack.ps1` 调的就是 `Deploy.ps1` 的编译逻辑，所以编译细节去看 [`Building.md`](Building.md)。
