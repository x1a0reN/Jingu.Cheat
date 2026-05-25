using System;
using System.IO.MemoryMappedFiles;
using System.Threading;
using CefSharp;
using CefSharp.OffScreen;

namespace JinguCheat.WebHost
{
    /// <summary>
    /// 跨进程键盘事件队列读端。和游戏侧 <c>KeyboardMmfWriter</c> 配对。
    /// <para>
    /// 协议：256 槽 × 16B + 16B 头。
    /// </para>
    /// <para>
    /// 行为：
    ///   - <c>TypeKeyDown / TypeKeyUp</c> → CefSharp <c>SendKeyEvent(RawKeyDown / KeyUp)</c>
    ///   - <c>TypeChar</c>             → CefSharp <c>SendKeyEvent(Char)</c>
    /// </para>
    /// </summary>
    internal sealed class KeyboardMmfReader : IDisposable
    {
        public const string MmfName = "Local\\JinguCheat.WebUI.KeyInput";
        public const int Capacity = 256;
        public const int SlotSize = 16;
        public const int HeaderSize = 16;
        public const int TotalSize = HeaderSize + Capacity * SlotSize;

        public const uint TypeKeyDown = 1;
        public const uint TypeKeyUp   = 2;
        public const uint TypeChar    = 3;

        public const uint ModShift = 1u << 0;
        public const uint ModCtrl  = 1u << 1;
        public const uint ModAlt   = 1u << 2;

        private MemoryMappedFile _mmf;
        private MemoryMappedViewAccessor _view;
        private Thread _thread;
        private volatile bool _stop;
        private ChromiumWebBrowser _browser;

        public void Start(ChromiumWebBrowser browser)
        {
            _browser = browser ?? throw new ArgumentNullException(nameof(browser));
            _mmf = MemoryMappedFile.CreateOrOpen(MmfName, TotalSize, MemoryMappedFileAccess.ReadWrite);
            _view = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            _view.Write(8, (uint)Capacity);

            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "JinguCheat.WebHost.KeyboardReader"
            };
            _thread.Start();
        }

        private void Loop()
        {
            while (!_stop)
            {
                try { Drain(); }
                catch (Exception ex) { Console.WriteLine("KeyboardReader drain error: " + ex.Message); }
                Thread.Sleep(1);
            }
        }

        private unsafe void Drain()
        {
            if (_view == null || _browser == null) return;

            byte* basePtr = null;
            try
            {
                _view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
                while (true)
                {
                    uint head = *(uint*)(basePtr + 0);
                    uint tail = *(uint*)(basePtr + 4);
                    if (head == tail) return;

                    byte* slot = basePtr + HeaderSize + tail * SlotSize;
                    uint type = *(uint*)(slot + 0);
                    uint code = *(uint*)(slot + 4);
                    uint mods = *(uint*)(slot + 8);

                    Thread.MemoryBarrier();
                    *(uint*)(basePtr + 4) = (tail + 1) % Capacity;

                    Dispatch(type, code, mods);
                }
            }
            finally
            {
                if (basePtr != null)
                    _view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }

        private void Dispatch(uint type, uint code, uint mods)
        {
            var host = _browser.GetBrowserHost();
            if (host == null) return;

            CefEventFlags flags = CefEventFlags.None;
            if ((mods & ModShift) != 0) flags |= CefEventFlags.ShiftDown;
            if ((mods & ModCtrl)  != 0) flags |= CefEventFlags.ControlDown;
            if ((mods & ModAlt)   != 0) flags |= CefEventFlags.AltDown;

            var ev = new KeyEvent
            {
                Modifiers = flags,
                IsSystemKey = false,
                WindowsKeyCode = (int)code,
                NativeKeyCode = 0,
            };

            switch (type)
            {
                case TypeKeyDown:
                    ev.Type = KeyEventType.RawKeyDown;
                    host.SendKeyEvent(ev);
                    break;
                case TypeKeyUp:
                    ev.Type = KeyEventType.KeyUp;
                    host.SendKeyEvent(ev);
                    break;
                case TypeChar:
                    ev.Type = KeyEventType.Char;
                    // CefSharp Char 事件用 WindowsKeyCode 装 UTF-16 字符值
                    ev.WindowsKeyCode = (int)code;
                    host.SendKeyEvent(ev);
                    break;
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
