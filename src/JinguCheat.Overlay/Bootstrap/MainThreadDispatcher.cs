using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace JinguCheat.Overlay.Bootstrap
{
    /// <summary>
    /// 把工作线程提交的回调送到 Unity 主线程执行。
    /// <para>
    /// 主信标：<see cref="UnityEngine.Camera.onPreCull"/> 静态事件 —— Unity 在每帧
    /// 渲染前主线程上调用。该 API 在 Unity China 精简版里仍然存在并工作。
    /// </para>
    /// <para>
    /// 备用信标：<see cref="UnityEngine.SceneManagement.SceneManager.sceneLoaded"/>
    /// —— 任何场景加载完成时主线程触发；可以兜底极早期注入到首相机出现之前的窗口。
    /// </para>
    /// <para>
    /// 队列出栈不使用 <see cref="Queue{T}.ToArray"/>（被 strip），改用 <c>Dequeue</c>。
    /// </para>
    /// </summary>
    public static class MainThreadDispatcher
    {
        private static readonly TaggedLogger Log = new TaggedLogger("MainThreadDispatcher");

        private static readonly object _lock = new object();
        private static readonly Queue<Action> _pending = new Queue<Action>();
        private static volatile bool _hooked;
        private static int _mainThreadId = -1;
        private static Camera.CameraCallback _pumpDelegate;
        private static UnityEngine.Events.UnityAction<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.LoadSceneMode> _scenePumpDelegate;
        private static Action<UnityEngine.Rendering.ScriptableRenderContext, Camera> _srpPumpDelegate;
        private static long _pumpHits;
        private static long _scenePumpHits;
        private static long _srpPumpHits;

        public static bool IsMainThread =>
            _mainThreadId != -1 && Thread.CurrentThread.ManagedThreadId == _mainThreadId;

        public static long PumpHits => Interlocked.Read(ref _pumpHits);
        public static long ScenePumpHits => Interlocked.Read(ref _scenePumpHits);
        public static long SrpPumpHits => Interlocked.Read(ref _srpPumpHits);
        public static int PendingCount { get { lock (_lock) return _pending.Count; } }

        public static void Schedule(Action action)
        {
            if (action == null) return;

            lock (_lock)
            {
                _pending.Enqueue(action);
            }

            EnsureHooked();
        }

        private static void EnsureHooked()
        {
            if (_hooked) return;
            lock (_lock)
            {
                if (_hooked) return;
                try
                {
                    _pumpDelegate = OnPreCull;
                    Camera.onPreCull += _pumpDelegate;

                    _scenePumpDelegate = OnSceneLoaded;
                    UnityEngine.SceneManagement.SceneManager.sceneLoaded += _scenePumpDelegate;

                    // URP/HDRP 信标。注意：beginFrameRendering 在 Unity China 已被 strip
                    // （add_beginFrameRendering 找不到），所以必须用 beginCameraRendering。
                    _srpPumpDelegate = OnSrpBeginCamera;
                    UnityEngine.Rendering.RenderPipelineManager.beginCameraRendering += _srpPumpDelegate;

                    _hooked = true;
                    Log.Info("Subscribed to Camera.onPreCull + SceneManager.sceneLoaded + RenderPipelineManager.beginCameraRendering for main-thread pump.");
                }
                catch (Exception ex)
                {
                    Log.Exception("Failed to subscribe main-thread events", ex);
                }
            }
        }

        internal static void DrainFromMonoBehaviour() => Pump();

        private static void OnPreCull(Camera _)
        {
            Interlocked.Increment(ref _pumpHits);
            Pump();
        }

        private static void OnSceneLoaded(UnityEngine.SceneManagement.Scene _, UnityEngine.SceneManagement.LoadSceneMode __)
        {
            Interlocked.Increment(ref _scenePumpHits);
            Pump();
        }

        private static void OnSrpBeginCamera(UnityEngine.Rendering.ScriptableRenderContext _, Camera __)
        {
            Interlocked.Increment(ref _srpPumpHits);
            Pump();
        }

        private static void Pump()
        {
            if (_mainThreadId == -1)
                _mainThreadId = Thread.CurrentThread.ManagedThreadId;

            List<Action> snapshot = null;
            lock (_lock)
            {
                int n = _pending.Count;
                if (n == 0) return;
                snapshot = new List<Action>(n);
                for (int i = 0; i < n; i++) snapshot.Add(_pending.Dequeue());
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                try { snapshot[i](); }
                catch (Exception ex) { Log.Exception("Scheduled action threw", ex); }
            }
        }
    }
}
