# 把游戏窗口拉到前台并发送 Home 键
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class WinApi {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool flag);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
}
"@

$proc = Get-Process -Name JinGu -ErrorAction SilentlyContinue
if (-not $proc) { Write-Host "no JinGu process"; exit 1 }
$h = $proc.MainWindowHandle
if ($h -eq [IntPtr]::Zero) { Write-Host "MainWindowHandle zero"; exit 1 }

$myTid = [WinApi]::GetCurrentThreadId()
$gameTid = [WinApi]::GetWindowThreadProcessId($h, [ref]([uint32]0))
[WinApi]::AttachThreadInput($myTid, $gameTid, $true) | Out-Null
[WinApi]::ShowWindow($h, 9) | Out-Null
[WinApi]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 800

# VK_HOME = 0x24
[WinApi]::keybd_event(0x24, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 80
[WinApi]::keybd_event(0x24, 0, 2, [UIntPtr]::Zero)
[WinApi]::AttachThreadInput($myTid, $gameTid, $false) | Out-Null
Write-Host "Home key sent."
