@echo off
chcp 65001 >nul
setlocal enabledelayedexpansion

rem ============================================================
rem  JinguCheat 安装脚本（用户版）
rem
rem  用法 1：把 zip 解压到任意位置 → 双击 Install.bat → 拖入游戏 EXE
rem  用法 2：直接把这个 .bat 跟 mod 文件放到游戏根目录 → 双击运行
rem
rem  脚本会做三件事：
rem    1. 把同目录的 mod 文件铺到游戏根 / JinguCheat\
rem    2. 从 C:\Windows\System32\winhttp.dll 复制 winhttp_orig.dll
rem    3. 提示用户启动游戏
rem ============================================================

title JinguCheat 安装

rem 自身所在目录
set "SRC=%~dp0"
if "%SRC:~-1%"=="\" set "SRC=%SRC:~0,-1%"

set "GAMEDIR="

rem -- 1. 自动探测：当前目录就是游戏目录吗？(同目录有 JinGu.exe)
if exist "%SRC%\JinGu.exe" (
    set "GAMEDIR=%SRC%"
    echo [自动探测] 检测到当前目录就是游戏目录: !GAMEDIR!
    goto :install
)

rem -- 2. 命令行参数指定游戏目录
if not "%~1"=="" (
    set "GAMEDIR=%~1"
    if exist "!GAMEDIR!\JinGu.exe" goto :install
    echo [错误] 指定路径未找到 JinGu.exe: !GAMEDIR!
    pause
    exit /b 1
)

rem -- 3. 交互式询问用户
echo.
echo ================================================================
echo   JinguCheat 安装程序
echo ================================================================
echo.
echo 请把游戏 JinGu.exe 文件拖到此窗口，然后按回车：
echo.
set /p EXEPATH="JinGu.exe 路径: "

rem 去掉拖入时可能带的引号
set "EXEPATH=%EXEPATH:"=%"

if not exist "%EXEPATH%" (
    echo [错误] 文件不存在: %EXEPATH%
    pause
    exit /b 1
)

for %%I in ("%EXEPATH%") do set "GAMEDIR=%%~dpI"
if "%GAMEDIR:~-1%"=="\" set "GAMEDIR=%GAMEDIR:~0,-1%"

if not exist "%GAMEDIR%\JinGu.exe" (
    echo [错误] 不是游戏 EXE: %EXEPATH%
    pause
    exit /b 1
)

:install
echo.
echo ----------------------------------------------------------------
echo  目标游戏目录: %GAMEDIR%
echo ----------------------------------------------------------------
echo.

rem -- 复制系统 winhttp.dll → winhttp_orig.dll （forwarder 转发宿主）
if not exist "%GAMEDIR%\winhttp_orig.dll" (
    echo [1/3] 复制系统 winhttp.dll -^> winhttp_orig.dll
    copy /Y "%WINDIR%\System32\winhttp.dll" "%GAMEDIR%\winhttp_orig.dll" >nul
    if errorlevel 1 (
        echo [错误] 复制 winhttp_orig.dll 失败，请用管理员身份重试
        pause
        exit /b 1
    )
) else (
    echo [1/3] winhttp_orig.dll 已存在，跳过
)

rem -- 复制我们的 winhttp.dll
echo [2/3] 安装 winhttp.dll 代理
copy /Y "%SRC%\winhttp.dll" "%GAMEDIR%\winhttp.dll" >nul
if errorlevel 1 (
    echo [错误] 复制 winhttp.dll 失败：游戏可能正在运行，请先关闭游戏
    pause
    exit /b 1
)

rem -- 复制 JinguCheat 插件目录
echo [3/3] 安装插件文件 -^> JinguCheat\
if not exist "%SRC%\JinguCheat" (
    echo [错误] 找不到 JinguCheat 目录，安装包不完整
    pause
    exit /b 1
)
xcopy /E /Y /I /Q "%SRC%\JinguCheat" "%GAMEDIR%\JinguCheat" >nul
if errorlevel 1 (
    echo [错误] 复制插件文件失败
    pause
    exit /b 1
)

echo.
echo ================================================================
echo   安装完成
echo ================================================================
echo.
echo  - 启动游戏后按 [Home] 键呼出 / 隐藏修改器
echo  - 卸载方法：删除 %GAMEDIR%\winhttp.dll
echo                  和 %GAMEDIR%\JinguCheat 目录
echo  - 日志位置：%GAMEDIR%\JinguCheat.loader.log
echo               %GAMEDIR%\JinguCheat\JinguCheat.log
echo.
pause
exit /b 0
