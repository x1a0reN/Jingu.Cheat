using System;
using System.IO.MemoryMappedFiles;
using System.Threading;
using CefSharp;
using CefSharp.OffScreen;

namespace JinguCheat.WebHost
{
    /// <summary>
    /// 跨进程鼠标事件队列读取端，对端是游戏里的
    /// <c>JinguCheat.Overlay.Input.InputMmfWriter</c>。
    /// <para>
    /// 协议见游戏侧 InputMmfWriter（256 槽 × 32B + 16B 头）。
    /// </para>
    /// <para>
    /// 启动后会拉一条后台线程做 polling：每 4ms 检查一次队列，
    /// 把 type/x/y/button/wheel 转成 CefSharp 事件喂给 browser host。
    /// </para>
    /// </summary>
    internal sealed class InputMmfReader : IDisposable
    {
        public const string MmfName = "Local\\JinguCheat.WebUI.Input";
        public const int Capacity = 256;
        public const int SlotSize = 32;
        public const int HeaderSize = 16;
        public const int TotalSize = HeaderSize + Capacity * SlotSize;

        public const uint TypeMove  = 1;
        public const uint TypeDown  = 2;
        public const uint TypeUp    = 3;
        public const uint TypeWheel = 4;

        private MemoryMappedFile _mmf;
        private MemoryMappedViewAccessor _view;
        private Thread _thread;
        private volatile bool _stop;
        private ChromiumWebBrowser _browser;
        private CefEventFlags _modifiers = CefEventFlags.None;
        private bool _leftDown, _rightDown, _midDown;
        private long _eventsReceived; // 诊断用：累计收到的事件数
        private bool _firstEventLogged;

        public void Start(ChromiumWebBrowser browser)
        {
            _browser = browser ?? throw new ArgumentNullException(nameof(browser));
            _mmf = MemoryMappedFile.CreateOrOpen(MmfName, TotalSize, MemoryMappedFileAccess.ReadWrite);
            _view = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);

            // 写入容量字段（reader/writer 第一次访问时谁写都行）
            _view.Write(8, (uint)Capacity);

            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "JinguCheat.WebHost.InputReader"
            };
            _thread.Start();
        }

        private void Loop()
        {
            while (!_stop)
            {
                try { Drain(); }
                catch (Exception ex) { Console.WriteLine("InputReader drain error: " + ex.Message); }
                Thread.Sleep(1); // 1ms ≈ 1000 Hz polling，跟手必须够快
            }
        }

        private unsafe void Drain()
        {
            if (_view == null || _browser == null) return;

            byte* basePtr = null;
            try
            {
                _view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);

                // mousemove 折叠：拖拽期间 hook 高频上抛，但视觉只关心"最新位置"。
                // 折叠掉中间 move，只保留最后一条；button/wheel 全部按时序分发。
                int pendingMoveX = 0, pendingMoveY = 0;
                bool hasPendingMove = false;

                while (true)
                {
                    uint head = *(uint*)(basePtr + 0);
                    uint tail = *(uint*)(basePtr + 4);
                    if (head == tail) break;

                    byte* slot = basePtr + HeaderSize + tail * SlotSize;
                    uint type = *(uint*)(slot + 0);
                    int  x    = *(int*) (slot + 4);
                    int  y    = *(int*) (slot + 8);
                    uint btn  = *(uint*)(slot + 12);
                    int  dy   = *(int*) (slot + 20);

                    Thread.MemoryBarrier();
                    *(uint*)(basePtr + 4) = (tail + 1) % Capacity;

                    System.Threading.Interlocked.Increment(ref _eventsReceived);
                    if (!_firstEventLogged)
                    {
                        _firstEventLogged = true;
                        Console.WriteLine("[InputReader] First mouse event received (type=" + type +
                                          " x=" + x + " y=" + y + " btn=" + btn + ").");
                    }

                    if (type == TypeMove)
                    {
                        pendingMoveX = x;
                        pendingMoveY = y;
                        hasPendingMove = true;
                        continue;
                    }

                    // 非 move 事件：先把待发的 move 喂给 host 保证坐标顺序
                    if (hasPendingMove)
                    {
                        Dispatch(TypeMove, pendingMoveX, pendingMoveY, 0, 0);
                        hasPendingMove = false;
                    }

                    Dispatch(type, x, y, btn, dy);
                }

                if (hasPendingMove)
                    Dispatch(TypeMove, pendingMoveX, pendingMoveY, 0, 0);
            }
            finally
            {
                if (basePtr != null)
                    _view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }

        private void Dispatch(uint type, int x, int y, uint btn, int wheelDelta)
        {
            var host = _browser.GetBrowserHost();
            if (host == null) return;

            var ev = new MouseEvent(x, y, _modifiers);

            switch (type)
            {
                case TypeMove:
                    host.SendMouseMoveEvent(ev, false);
                    break;
                case TypeDown:
                    SetButtonState(btn, true);
                    UpdateModifiers();
                    ev = new MouseEvent(x, y, _modifiers);
                    host.SendMouseClickEvent(ev, MapButton(btn), false, 1);
                    break;
                case TypeUp:
                    SetButtonState(btn, false);
                    host.SendMouseClickEvent(ev, MapButton(btn), true, 1);
                    UpdateModifiers();
                    break;
                case TypeWheel:
                    host.SendMouseWheelEvent(ev, 0, wheelDelta);
                    break;
            }
        }

        private void SetButtonState(uint btn, bool down)
        {
            switch (btn)
            {
                case 0: _leftDown  = down; break;
                case 1: _rightDown = down; break;
                case 2: _midDown   = down; break;
            }
        }

        private void UpdateModifiers()
        {
            CefEventFlags m = CefEventFlags.None;
            if (_leftDown)  m |= CefEventFlags.LeftMouseButton;
            if (_rightDown) m |= CefEventFlags.RightMouseButton;
            if (_midDown)   m |= CefEventFlags.MiddleMouseButton;
            _modifiers = m;
        }

        private static MouseButtonType MapButton(uint btn)
        {
            switch (btn)
            {
                case 1: return MouseButtonType.Right;
                case 2: return MouseButtonType.Middle;
                default: return MouseButtonType.Left;
            }
        }

        public void Dispose()
        {
            _stop = true;
            try { _thread?.Join(500); } catch { }
            _thread = null;
            try { _view?.Dispose(); } catch { }
            try { _mmf?.Dispose(); } catch { }
            _view = null; _mmf = null;
        }
    }
}
