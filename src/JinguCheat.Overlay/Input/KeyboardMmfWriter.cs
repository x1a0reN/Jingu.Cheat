using System;
using System.Threading;
using JinguCheat.Overlay.Bootstrap;
using JinguCheat.Overlay.Rendering;

namespace JinguCheat.Overlay.Input
{
    /// <summary>
    /// 跨进程键盘事件队列写入端，对端是 <c>JinguCheat.WebHost</c>。
    /// <para>
    /// MMF 名称：<c>Local\JinguCheat.WebUI.KeyInput</c>，固定容量 256 槽 × 16 字节 + 16 字节头 = 4112B。
    /// </para>
    /// <para>布局：</para>
    /// <code>
    /// 头 16 字节：
    ///   [0..4)   uint head        writer 即将写入的槽下标
    ///   [4..8)   uint tail        reader 即将读取的槽下标
    ///   [8..12)  uint capacity    = 256
    ///   [12..16) uint reserved
    ///
    /// 接 256 个 16 字节槽，每槽：
    ///   [0..4)   uint type        1=KeyDown 2=KeyUp 3=Char
    ///   [4..8)   uint keyCode     Windows VK_xxx (KeyDown/Up) 或 UTF-16 字符 (Char)
    ///   [8..12)  uint modifiers   bit0=Shift bit1=Ctrl bit2=Alt
    ///   [12..16) uint sequence    递增（仅诊断）
    /// </code>
    /// </summary>
    internal sealed class KeyboardMmfWriter : IDisposable
    {
        public const string MmfName = "Local\\JinguCheat.WebUI.KeyInput";
        public const int Capacity = 256;
        public const int SlotSize = 16;
        public const int HeaderSize = 16;
        public const int TotalSize = HeaderSize + Capacity * SlotSize;

        public const uint TypeKeyDown = 1;
        public const uint TypeKeyUp   = 2;
        public const uint TypeChar    = 3;

        // modifiers bits
        public const uint ModShift = 1u << 0;
        public const uint ModCtrl  = 1u << 1;
        public const uint ModAlt   = 1u << 2;

        private static readonly TaggedLogger Log = new TaggedLogger("KeyboardMmfWriter");

        private Win32SharedMemory _shared;
        private uint _sequence;
        private readonly object _sync = new object();

        public bool Open()
        {
            try
            {
                _shared = Win32SharedMemory.CreateOrOpen(MmfName, TotalSize);
                unsafe
                {
                    byte* p = (byte*)_shared.ViewPointer;
                    *(uint*)(p + 0)  = 0;
                    *(uint*)(p + 4)  = 0;
                    *(uint*)(p + 8)  = Capacity;
                    *(uint*)(p + 12) = 0;
                }
                Log.Info("Opened keyboard MMF: " + MmfName);
                return true;
            }
            catch (Exception ex)
            {
                Log.Exception("Open keyboard MMF failed", ex);
                return false;
            }
        }

        public void PushKey(bool down, uint vkCode, uint modifiers)
            => Push(down ? TypeKeyDown : TypeKeyUp, vkCode, modifiers);

        public void PushChar(uint utf16, uint modifiers)
            => Push(TypeChar, utf16, modifiers);

        private unsafe void Push(uint type, uint code, uint modifiers)
        {
            if (_shared == null || _shared.ViewPointer == IntPtr.Zero) return;

            lock (_sync)
            {
                byte* p = (byte*)_shared.ViewPointer;
                uint head = *(uint*)(p + 0);
                uint tail = *(uint*)(p + 4);
                uint nextHead = (head + 1) % Capacity;

                if (nextHead == tail)
                {
                    tail = (tail + 1) % Capacity;
                    *(uint*)(p + 4) = tail;
                }

                byte* slot = p + HeaderSize + head * SlotSize;
                *(uint*)(slot + 0)  = type;
                *(uint*)(slot + 4)  = code;
                *(uint*)(slot + 8)  = modifiers;
                *(uint*)(slot + 12) = ++_sequence;

                Thread.MemoryBarrier();
                *(uint*)(p + 0) = nextHead;
            }
        }

        public void Dispose()
        {
            try { _shared?.Dispose(); } catch { }
            _shared = null;
        }
    }
}
