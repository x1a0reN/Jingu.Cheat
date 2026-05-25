using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using JinguCheat.Overlay.Bootstrap;

namespace JinguCheat.Overlay.Rendering
{
    /// <summary>
    /// 启动并管理 <c>JinguCheat.WebHost.exe</c> 子进程。
    /// <para>
    /// <c>Process.Id</c> / <c>Process.Kill</c> 在 Unity China 精简版被 strip，
    /// 所以子进程信息走 Win32 P/Invoke 处理：
    /// </para>
    /// <list type="bullet">
    ///   <item>父进程 PID 用 <c>kernel32!GetCurrentProcessId</c> 拿</item>
    ///   <item>关闭子进程用 <c>kernel32!OpenProcess</c> + <c>TerminateProcess</c></item>
    /// </list>
    /// </summary>
    internal sealed class WebHostLauncher : IDisposable
    {
        private static readonly TaggedLogger Logger = new TaggedLogger("WebHostLauncher");

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr h, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr h);

        private const uint PROCESS_TERMINATE = 0x0001;

        private Process _proc;
        private uint _childPidCached;

        public void Start(string htmlPath, int width, int height)
        {
            string exe = ResolveWebHostExe();
            if (exe == null) throw new FileNotFoundException("JinguCheat.WebHost.exe not found near plugin directory.");

            string logPath = Path.Combine(PluginPaths.PluginRoot, "JinguCheat.WebHost.log");
            uint parentPid = GetCurrentProcessId();

            // 注意：不要用 psi.WorkingDirectory，setter 在 Unity China 精简版被 strip。
            // 子进程不需要主动 chdir：所有路径都用绝对路径传进去。
            // CefSharp 子进程查找 BrowserSubprocess.exe 时使用的是
            // AppDomain.CurrentDomain.BaseDirectory（即 exe 所在目录），不依赖 cwd。
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // 拼参数（用空格分隔，路径里有空格的用引号）
            psi.Arguments =
                "--html " + Quote(htmlPath) +
                " --width " + width +
                " --height " + height +
                " --parent-pid " + parentPid +
                " --log " + Quote(logPath);

            Logger.Info("Spawning: " + exe + " " + psi.Arguments);
            _proc = Process.Start(psi);
            if (_proc == null) throw new InvalidOperationException("Process.Start returned null.");

            // Process.Id 被 strip → 反射拿；拿不到也无所谓（kill 时会 fall back）
            try
            {
                var idProp = typeof(Process).GetProperty("Id");
                if (idProp != null)
                {
                    var v = idProp.GetValue(_proc, null);
                    if (v is int i) _childPidCached = (uint)i;
                }
            }
            catch { /* ignore */ }

            Logger.Info("WebHost spawned. cachedPid=" + _childPidCached);
        }

        public void Dispose()
        {
            try
            {
                if (_proc != null && !_proc.HasExited)
                {
                    if (_childPidCached != 0)
                    {
                        Logger.Info("TerminateProcess child PID=" + _childPidCached);
                        var h = OpenProcess(PROCESS_TERMINATE, false, _childPidCached);
                        if (h != IntPtr.Zero)
                        {
                            TerminateProcess(h, 0);
                            CloseHandle(h);
                        }
                    }
                    _proc.WaitForExit(2000);
                }
            }
            catch { /* swallow */ }
            try { _proc?.Dispose(); } catch { }
            _proc = null;
        }

        private static string Quote(string s)
        {
            if (string.IsNullOrEmpty(s)) return "\"\"";
            return "\"" + s.Replace("\"", "\\\"") + "\"";
        }

        private static string ResolveWebHostExe()
        {
            // 默认部署：<PluginRoot>\JinguCheat.WebHost\JinguCheat.WebHost.exe
            var p1 = Path.Combine(PluginPaths.PluginRoot, "JinguCheat.WebHost", "JinguCheat.WebHost.exe");
            if (File.Exists(p1)) return p1;
            var p2 = Path.Combine(PluginPaths.PluginRoot, "JinguCheat.WebHost.exe");
            if (File.Exists(p2)) return p2;
            return null;
        }
    }
}
