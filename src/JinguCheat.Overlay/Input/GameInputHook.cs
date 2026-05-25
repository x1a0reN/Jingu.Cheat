using System;
using System.Runtime.InteropServices;
using System.Threading;
using JinguCheat.Overlay.Bootstrap;

namespace JinguCheat.Overlay.Input
{
    /// <summary>
    /// 全局低级鼠标钩子（<c>WH_MOUSE_LL</c>）。
    /// <para>
    /// Overlay 可见时：把鼠标事件转换为 WebUI 客户区坐标写入
    /// <see cref="InputMmfWriter"/> 队列，<b>并吃掉事件</b>不让游戏看见，
    /// 这样 panel 是真正的"模态浮动窗口"。
    /// </para>
    /// <para>
    /// Overlay 隐藏时：直接 <c>CallNextHookEx</c> 放行，零损耗（一次比较 + 一次跳转）。
    /// </para>
    /// <para>
    /// 钩子必须挂在有消息泵的线程上才会被回调，所以本类自建一条后台线程跑
    /// <c>GetMessage/Translate/Dispatch</c> 循环。Dispose 时通过
    /// <c>PostThreadMessage(WM_QUIT)</c> 优雅退出。
    /// </para>
    /// <para>
    /// 实现说明：低级 hook 在 Windows 内核驱动转发的事件循环里被调用，
    /// 任何回调都不允许阻塞，所以这里只做"读 visible → 转坐标 → MMF push"。
    /// </para>
    /// </summary>
    internal sealed class GameInputHook : IDisposable
    {
        private static readonly TaggedLogger Log = new TaggedLogger("GameInputHook");

        // ----- Win32 imports -----
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string moduleName);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref POINT pt);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int pt_x; public int pt_y; }

        private const int  WH_MOUSE_LL    = 14;
        private const uint WM_QUIT        = 0x0012;
        private const uint WM_MOUSEMOVE   = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP   = 0x0202;
        private const uint WM_RBUTTONDOWN = 0x0204;
        private const uint WM_RBUTTONUP   = 0x0205;
        private const uint WM_MBUTTONDOWN = 0x0207;
        private const uint WM_MBUTTONUP   = 0x0208;
        private const uint WM_MOUSEWHEEL  = 0x020A;

        // ----- runtime -----
        private LowLevelMouseProc _proc;        // keep delegate alive (GC pin)
        private EnumWindowsProc _enumProc;
        private IntPtr _hookHandle;
        private Thread _thread;
        private uint _threadId;
        private InputMmfWriter _writer;
        private IntPtr _gameWnd;
        private volatile bool _stopRequested;

        // 诊断计数
        private long _hookCallbacks;       // 累计 HookProc 被调次数
        private long _eventsForwarded;     // 累计实际推到 MMF 的事件数（active 时）
        private long _eventsSwallowed;     // 累计吞掉的点击/滚轮事件数
        private long _lastHeartbeatTick;   // 上次心跳日志

        // Web 端固定渲染分辨率，需要把客户区坐标换算到这个空间，
        // 因为 native DX11 hook 用 fullscreen quad 线性采样把 1920x1080 帧拉伸到 swapchain。
        public const int WebWidth = 1920;
        public const int WebHeight = 1080;

        /// <summary>询问当前是否应当拦截事件（通常绑定到 OverlayManager.IsVisible）。</summary>
        public Func<bool> IsActive { get; set; } = () => false;

        public bool Start(InputMmfWriter writer)
        {
            if (_thread != null) return true;
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));

            _proc = HookProc; // 防止 GC 回收委托
            _enumProc = EnumWindowsCallback;
            _thread = new Thread(ThreadProc)
            {
                IsBackground = true,
                Name = "JinguCheat.MouseHook"
            };
            _thread.Start();
            return true;
        }

        private void ThreadProc()
        {
            _threadId = GetCurrentThreadId();

            // 优先尝试找到本进程的可见顶层窗口（游戏主窗口）
            try { EnumWindows(_enumProc, IntPtr.Zero); } catch { }
            if (_gameWnd == IntPtr.Zero)
                _gameWnd = GetForegroundWindow();

            // hMod 取 EXE 模块句柄（GetModuleHandle(null) 返回 .exe 自己）
            IntPtr hMod = GetModuleHandleW(null);
            _hookHandle = SetWindowsHookEx(WH_MOUSE_LL, _proc, hMod, 0);
            if (_hookHandle == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                Log.Error("SetWindowsHookEx failed err=" + err);
                return;
            }
            Log.Info("WH_MOUSE_LL installed. gameWnd=0x" + _gameWnd.ToInt64().ToString("X"));

            // 消息泵：低级 hook 必须有此循环才会被驱动回调
            while (!_stopRequested)
            {
                int r = GetMessage(out MSG msg, IntPtr.Zero, 0, 0);
                if (r == 0 || r == -1) break; // WM_QUIT / 错误
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            try { UnhookWindowsHookEx(_hookHandle); } catch { }
            _hookHandle = IntPtr.Zero;
            Log.Info("Mouse hook thread exited.");
        }

        private bool EnumWindowsCallback(IntPtr hWnd, IntPtr lParam)
        {
            if (!IsWindowVisible(hWnd)) return true;
            if (GetWindowTextLength(hWnd) == 0) return true;
            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            if (pid == GetCurrentProcessId())
            {
                _gameWnd = hWnd;
                return false; // stop enumeration
            }
            return true;
        }

        private unsafe IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            System.Threading.Interlocked.Increment(ref _hookCallbacks);

            // 每秒一次心跳日志（基于 callback 计数节流）
            long count = System.Threading.Interlocked.Read(ref _hookCallbacks);
            if (count - _lastHeartbeatTick >= 200)
            {
                _lastHeartbeatTick = count;
                long fwd = System.Threading.Interlocked.Read(ref _eventsForwarded);
                long swl = System.Threading.Interlocked.Read(ref _eventsSwallowed);
                Log.Info("MouseHook heartbeat: callbacks=" + count + " forwarded=" + fwd +
                         " swallowed=" + swl + " active=" + (IsActive() ? 1 : 0));
            }

            if (nCode < 0 || lParam == IntPtr.Zero)
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            bool active;
            try { active = IsActive(); } catch { active = false; }
            if (!active)
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            // MSLLHOOKSTRUCT 内存布局：
            //   POINT  pt;          // x:0  y:4
            //   DWORD  mouseData;   // 8
            //   DWORD  flags;       // 12
            //   DWORD  time;        // 16
            //   ULONG_PTR dwExtraInfo; // 20 (8 字节 on x64)
            int* p = (int*)lParam;
            int sx = p[0];
            int sy = p[1];
            uint mouseData = (uint)p[2];

            // 屏幕 → 客户区
            int cx = sx, cy = sy;
            IntPtr hwnd = _gameWnd;
            if (hwnd == IntPtr.Zero) hwnd = GetForegroundWindow();
            if (hwnd != IntPtr.Zero)
            {
                POINT pt = new POINT { X = sx, Y = sy };
                if (ScreenToClient(hwnd, ref pt))
                {
                    cx = pt.X;
                    cy = pt.Y;
                }

                // 缩放到 WebUI 渲染分辨率（1920x1080），让 panel 拖拽位置正确
                if (GetClientRect(hwnd, out RECT rc))
                {
                    int cw = rc.Right - rc.Left;
                    int ch = rc.Bottom - rc.Top;
                    if (cw > 0 && ch > 0 && (cw != WebWidth || ch != WebHeight))
                    {
                        cx = (int)((long)cx * WebWidth / cw);
                        cy = (int)((long)cy * WebHeight / ch);
                    }
                }
            }

            uint msg = (uint)wParam.ToInt64();
            // 关键：MOUSEMOVE 必须放行，不然系统光标会被冻住。
            // 我们只把"点击/滚轮"消化掉，避免事件穿透到游戏菜单。
            // 移动事件只复制一份给 panel，原事件继续传给系统驱动光标。
            switch (msg)
            {
                case WM_MOUSEMOVE:
                    _writer.PushMove(cx, cy);
                    System.Threading.Interlocked.Increment(ref _eventsForwarded);
                    return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

                case WM_LBUTTONDOWN: _writer.PushButton(cx, cy, 0, true);  System.Threading.Interlocked.Increment(ref _eventsSwallowed); return new IntPtr(1);
                case WM_LBUTTONUP:   _writer.PushButton(cx, cy, 0, false); System.Threading.Interlocked.Increment(ref _eventsSwallowed); return new IntPtr(1);
                case WM_RBUTTONDOWN: _writer.PushButton(cx, cy, 1, true);  System.Threading.Interlocked.Increment(ref _eventsSwallowed); return new IntPtr(1);
                case WM_RBUTTONUP:   _writer.PushButton(cx, cy, 1, false); System.Threading.Interlocked.Increment(ref _eventsSwallowed); return new IntPtr(1);
                case WM_MBUTTONDOWN: _writer.PushButton(cx, cy, 2, true);  System.Threading.Interlocked.Increment(ref _eventsSwallowed); return new IntPtr(1);
                case WM_MBUTTONUP:   _writer.PushButton(cx, cy, 2, false); System.Threading.Interlocked.Increment(ref _eventsSwallowed); return new IntPtr(1);
                case WM_MOUSEWHEEL:
                {
                    short wheel = unchecked((short)((mouseData >> 16) & 0xFFFF));
                    _writer.PushWheel(cx, cy, wheel);
                    System.Threading.Interlocked.Increment(ref _eventsSwallowed);
                    return new IntPtr(1);
                }
                default:
                    return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            }
        }

        public void Dispose()
        {
            if (_thread == null) return;
            _stopRequested = true;
            try { PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
            // 不 Join：避免主线程阻塞，背景线程自然退出后回收
            _thread = null;
        }
    }
}
