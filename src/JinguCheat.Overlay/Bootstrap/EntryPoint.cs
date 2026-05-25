using System;
using System.Threading;

namespace JinguCheat.Overlay.Bootstrap
{
    /// <summary>
    /// 托管侧加载入口。由 native loader (winhttp.dll) 通过
    /// <c>mono_runtime_invoke</c> 调用静态方法 <see cref="Init"/>。
    /// </summary>
    public static class EntryPoint
    {
        private static int _entered;
        private static volatile bool _hostSpawned;

        public static int Init()
        {
            if (Interlocked.Exchange(ref _entered, 1) != 0)
                return 0;

            try
            {
                PluginLog.Initialize(PluginPaths.LogFile, PluginLog.Level.Info);
                PluginLog.Info("EntryPoint", "JinguCheat managed entry hit. Plugin root: " + PluginPaths.PluginRoot);

                // 排到主线程的下一次回调里完成真正初始化
                MainThreadDispatcher.Schedule(BootstrapOnMainThread);

                // 启动诊断线程：定期回报主线程 pump 是否真的被触发，
                // 帮助排查"event 订阅了但游戏没渲染"这类卡死场景。
                StartDiagnosticThread();
                return 0;
            }
            catch (Exception ex)
            {
                try { UnityEngine.Debug.LogError("[JinguCheat] EntryPoint failure: [" + ex.GetType().Name + "] " + ex.Message); } catch { }
                try { UnityEngine.Debug.LogError("[JinguCheat] StackTrace: " + ex.StackTrace); } catch { }
                return 1;
            }
        }

        private static void BootstrapOnMainThread()
        {
            if (_hostSpawned) return;
            _hostSpawned = true;

            try
            {
                PluginLog.Info("EntryPoint", "Hopping onto Unity main thread succeeded. Spawning host GameObject...");

                var go = new UnityEngine.GameObject("JinguCheat.Host");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = UnityEngine.HideFlags.HideAndDontSave;
                go.AddComponent<JinguCheatComponent>();

                PluginLog.Info("EntryPoint", "Host GameObject ready, JinguCheatComponent attached.");
            }
            catch (Exception ex)
            {
                PluginLog.Exception("EntryPoint", "BootstrapOnMainThread failed", ex);
                _hostSpawned = false; // 允许后续重试
            }
        }

        private static void StartDiagnosticThread()
        {
            try
            {
                var t = new Thread(DiagnosticLoop)
                {
                    IsBackground = true,
                    Name = "JinguCheat.Diagnostic"
                };
                t.Start();
            }
            catch (Exception ex)
            {
                PluginLog.Exception("EntryPoint", "Failed to start diagnostic thread", ex);
            }
        }

        private static void DiagnosticLoop()
        {
            int seconds = 0;
            // 30 分钟兜底超时，超过就停 —— 防止任何边缘情况下线程永生
            while (seconds < 1800)
            {
                Thread.Sleep(5000);
                seconds += 5;

                if (_hostSpawned)
                {
                    PluginLog.Info("Diagnostic",
                        "Host alive. PumpHits=" + MainThreadDispatcher.PumpHits +
                        " ScenePumpHits=" + MainThreadDispatcher.ScenePumpHits +
                        " SrpPumpHits=" + MainThreadDispatcher.SrpPumpHits);
                    return;
                }

                PluginLog.Warning("Diagnostic",
                    "Host NOT spawned yet after " + seconds + "s. PumpHits=" +
                    MainThreadDispatcher.PumpHits +
                    " ScenePumpHits=" + MainThreadDispatcher.ScenePumpHits +
                    " SrpPumpHits=" + MainThreadDispatcher.SrpPumpHits +
                    " Pending=" + MainThreadDispatcher.PendingCount);
            }
        }
    }
}
