using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using CefSharp;
using CefSharp.OffScreen;
using JinguCheat.WebHost.Ipc;

namespace JinguCheat.WebHost
{
    /// <summary>
    /// JinguCheat WebUI 辅助渲染进程入口。
    /// <para>
    /// 命令行参数：
    /// </para>
    /// <code>
    ///   --html &lt;path&gt;        HTML 文件路径（必填）
    ///   --width &lt;n&gt;          初始渲染宽度（默认 1920）
    ///   --height &lt;n&gt;         初始渲染高度（默认 1080）
    ///   --parent-pid &lt;pid&gt;   父进程 PID；父进程退出时本进程跟随退出
    ///   --log &lt;path&gt;         日志输出文件
    /// </code>
    /// </summary>
    internal static class Program
    {
        private static StreamWriter _logger;
        private static readonly object _logSync = new object();

        private static int Main(string[] args)
        {
            string htmlPath = null;
            int width = 1920;
            int height = 1080;
            int parentPid = -1;
            string logPath = null;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--html"       when i + 1 < args.Length: htmlPath = args[++i]; break;
                    case "--width"      when i + 1 < args.Length: int.TryParse(args[++i], out width); break;
                    case "--height"     when i + 1 < args.Length: int.TryParse(args[++i], out height); break;
                    case "--parent-pid" when i + 1 < args.Length: int.TryParse(args[++i], out parentPid); break;
                    case "--log"        when i + 1 < args.Length: logPath = args[++i]; break;
                }
            }

            try { if (!string.IsNullOrEmpty(logPath)) _logger = new StreamWriter(logPath, false) { AutoFlush = true }; }
            catch { /* swallow */ }

            Log("WebHost starting. html=" + htmlPath + " size=" + width + "x" + height + " parent=" + parentPid);

            if (string.IsNullOrEmpty(htmlPath) || !File.Exists(htmlPath))
            {
                Log("ERROR: html path missing or not found: " + htmlPath);
                return 2;
            }

            // 父进程 watchdog：父进程死掉则我们也退出
            if (parentPid > 0)
            {
                try
                {
                    var parent = Process.GetProcessById(parentPid);
                    parent.EnableRaisingEvents = true;
                    parent.Exited += (_, __) => { Log("Parent exited, shutting down."); Environment.Exit(0); };
                }
                catch (Exception ex)
                {
                    Log("WARN: cannot attach to parent " + parentPid + ": " + ex.Message);
                }
            }

            using var writer = new WebHostMmfWriter(width, height);
            try
            {
                writer.Open();
                Log("MMF opened: " + WebHostMmfWriter.MmfName);
            }
            catch (Exception ex)
            {
                Log("ERROR: open MMF failed: " + ex.Message);
                return 3;
            }

            int rc = RunCef(htmlPath, width, height, writer);
            Log("WebHost exiting rc=" + rc);
            return rc;
        }

        private static int RunCef(string htmlPath, int width, int height, WebHostMmfWriter writer)
        {
            try
            {
                var settings = new CefSettings
                {
                    WindowlessRenderingEnabled = true,
                    LogSeverity = LogSeverity.Disable,
                    CachePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cef_cache"),
                    CefCommandLineArgs =
                    {
                        { "disable-gpu", "1" },
                        { "disable-gpu-compositing", "1" }
                    }
                };
                settings.BrowserSubprocessPath = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory,
                    "CefSharp.BrowserSubprocess.exe");

                if (!Cef.Initialize(settings, performDependencyCheck: false, browserProcessHandler: null))
                {
                    Log("ERROR: Cef.Initialize returned false.");
                    return 4;
                }

                // CefSharp 离屏渲染帧率上限。BrowserSettings.WindowlessFrameRate 是 CEF 离屏的硬阈值,
                // 1..60 范围,实际受 vsync 与 GPU 影响。我们之前试过 setter 设 120,被 CEF 拒绝写回 0
                // 导致渲染停摆,所以保持 60 不再尝试调高。
                var browserSettings = new BrowserSettings { WindowlessFrameRate = 60 };
                var url = "file:///" + htmlPath.Replace('\\', '/');
                using var browser = new ChromiumWebBrowser(url, browserSettings)
                {
                    Size = new System.Drawing.Size(width, height)
                };

                // ---- 注册 CheatBridge：让 Web UI 通过 cheatBridge.* 访问 8MB MMF -----
                // 关键约束（design.md §9.1）：本进程是消费者身份，CheatIpcClient 内部用
                // OpenExisting 而非 CreateOrOpen——绝不抢先创建段，避免和游戏侧 CheatManager
                // 的首启者初始化撞车。MMF 暂时不可用时，所有 cheatBridge 方法返回错误码字符串
                // 让 JS 端降级显示。
                using var cheatIpc = new CheatIpcClient();
                var cheatBridge = new CheatBridge(cheatIpc);
                browser.JavascriptObjectRepository.Register(
                    "cheatBridge",
                    cheatBridge,
                    isAsync: false,
                    options: BindingOptions.DefaultBinder);
                Log("CheatBridge registered (segment=" + CheatControlConstants.SegmentName + ").");

                browser.Paint += (sender, e) =>
                {
                    if (e.IsPopup) return;
                    try
                    {
                        writer.WriteFrame(e.BufferHandle, e.Width, e.Height);
                    }
                    catch (Exception ex)
                    {
                        Log("Paint write error: " + ex.Message);
                    }
                };

                Log("Browser created, loading: " + url);

                // 启动鼠标事件 reader，把游戏侧事件喂给 browser
                using var inputReader = new InputMmfReader();
                inputReader.Start(browser);
                Log("Input MMF reader started.");

                // 启动键盘事件 reader，让 panel 里的 input 框可以输入
                using var keyboardReader = new KeyboardMmfReader();
                keyboardReader.Start(browser);
                Log("Keyboard MMF reader started.");

                // 等加载完成（不强制：超时也照样保留浏览器，让 Paint 自然推帧）
                using (var ready = new ManualResetEventSlim())
                {
                    EventHandler<LoadingStateChangedEventArgs> handler = null;
                    handler = (_, args) =>
                    {
                        if (!args.IsLoading)
                        {
                            browser.LoadingStateChanged -= handler;
                            ready.Set();
                        }
                    };
                    browser.LoadingStateChanged += handler;
                    if (ready.Wait(TimeSpan.FromSeconds(15)))
                        Log("Browser load completed.");
                    else
                        Log("WARN: browser load timed out after 15s, continuing anyway.");
                }

                // 离屏渲染帧率维持 BrowserSettings.WindowlessFrameRate=60 的默认值。
                // 我们曾试图通过 IBrowserHost.WindowlessFrameRate setter 调整,但 CEF 内核
                // 把 60 也拒收并写回 0,导致离屏渲染完全停止 → UI 卡死。
                // 因此本期不再做运行时 setter,完全靠 BrowserSettings 的初值。
                Log("WindowlessFrameRate kept at BrowserSettings default (60fps).");

                // 主线程在这里休眠：CefSharp 的渲染走自己的线程池，OnPaint 会持续触发
                while (true)
                {
                    Thread.Sleep(1000);
                }
            }
            catch (Exception ex)
            {
                Log("FATAL: " + ex);
                return 5;
            }
        }

        private static void Log(string msg)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + msg;
            try { Console.WriteLine(line); } catch { }
            lock (_logSync)
            {
                try { _logger?.WriteLine(line); } catch { }
            }
        }
    }
}
