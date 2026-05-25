@echo off
chcp 65001 >nul
setlocal

title JinguCheat 卸载

set "SRC=%~dp0"
if "%SRC:~-1%"=="\" set "SRC=%SRC:~0,-1%"

set "GAMEDIR="
if exist "%SRC%\JinGu.exe" set "GAMEDIR=%SRC%"
if not "%~1"=="" set "GAMEDIR=%~1"

if "%GAMEDIR%"=="" (
    echo 请把游戏 JinGu.exe 拖到此窗口，然后按回车：
    set /p EXEPATH="JinGu.exe 路径: "
    set "EXEPATH=!EXEPATH:"=!"
    for %%I in ("!EXEPATH!") do set "GAMEDIR=%%~dpI"
    if "!GAMEDIR:~-1!"=="\" set "GAMEDIR=!GAMEDIR:~0,-1!"
)

if not exist "%GAMEDIR%\JinGu.exe" (
    echo [错误] 不是有效的游戏目录
    pause
    exit /b 1
)

echo 即将从 %GAMEDIR% 卸载 JinguCheat
pause

if exist "%GAMEDIR%\winhttp.dll" (
    del /F /Q "%GAMEDIR%\winhttp.dll"
    echo 已删除 winhttp.dll
)
if exist "%GAMEDIR%\winhttp_orig.dll" (
    del /F /Q "%GAMEDIR%\winhttp_orig.dll"
    echo 已删除 winhttp_orig.dll
)
if exist "%GAMEDIR%\JinguCheat" (
    rmdir /S /Q "%GAMEDIR%\JinguCheat"
    echo 已删除 JinguCheat 目录
)
if exist "%GAMEDIR%\JinguCheat.loader.log" (
    del /F /Q "%GAMEDIR%\JinguCheat.loader.log"
)

echo.
echo 卸载完成
pause
