using System;
using System.Threading;
using JinguCheat.Overlay.Bootstrap;
using JinguCheat.Overlay.Rendering;

namespace JinguCheat.Overlay.Input
{
    /// <summary>
    /// 跨进程鼠标事件队列写入端，对端是 <c>JinguCheat.WebHost</c>。
    /// <para>
    /// MMF 名称：<c>Local\JinguCheat.WebUI.Input</c>，固定容量 256 槽 × 32 字节 + 16 字节头 = 8208B。
    /// </para>
    /// <para>布局：</para>
    /// <code>
    /// 头 16 字节：
    ///   [0..4)   uint head        writer 即将写入的槽下标
    ///   [4..8)   uint tail        reader 即将读取的槽下标
    ///   [8..12)  uint capacity    = 256
    ///   [12..16) uint reserved
    ///
    /// 接 256 个 32 字节槽，每槽：
    ///   [0..4)   uint type        1=Move 2=Down 3=Up 4=Wheel
    ///   [4..8)   int  x           客户区 x（panel 坐标系）
    ///   [8..12)  int  y           客户区 y
    ///   [12..16) uint button      0=Left 1=Right 2=Middle
    ///   [16..20) int  deltaX
    ///   [20..24) int  deltaY      wheel: 鼠标滚轮纵向滚动量
    ///   [24..28) uint modifiers   保留
    ///   [28..32) uint sequence    递增（仅诊断用）
    /// </code>
    /// <para>
    /// 不使用 <c>System.IO.MemoryMappedFiles</c>（Unity China 精简版被 strip），
    /// 走 <see cref="Win32SharedMemory"/> 的 P/Invoke 实现。
    /// </para>
    /// </summary>
    internal sealed class InputMmfWriter : IDisposable
    {
        public const string MmfName = "Local\\JinguCheat.WebUI.Input";
        public const int Capacity = 256;
        public const int SlotSize = 32;
        public const int HeaderSize = 16;
        public const int TotalSize = HeaderSize + Capacity * SlotSize;

        public const uint TypeMove   = 1;
        public const uint TypeDown   = 2;
        public const uint TypeUp     = 3;
        public const uint TypeWheel  = 4;

        private static readonly TaggedLogger Log = new TaggedLogger("InputMmfWriter");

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
                Log.Info("Opened input MMF: " + MmfName);
                return true;
            }
            catch (Exception ex)
            {
                Log.Exception("Open input MMF failed", ex);
                return false;
            }
        }

        public void PushMove(int x, int y)              => Push(TypeMove,  x, y, 0,           0, 0);
        public void PushButton(int x, int y, int btn, bool down)
                                                        => Push(down ? TypeDown : TypeUp, x, y, (uint)btn, 0, 0);
        public void PushWheel(int x, int y, int wheelDelta)
                                                        => Push(TypeWheel, x, y, 0,           0, wheelDelta);

        private unsafe void Push(uint type, int x, int y, uint button, int dx, int dy)
        {
            if (_shared == null || _shared.ViewPointer == IntPtr.Zero) return;

            lock (_sync)
            {
                byte* p = (byte*)_shared.ViewPointer;
                uint head = *(uint*)(p + 0);
                uint tail = *(uint*)(p + 4);
                uint nextHead = (head + 1) % Capacity;

                // 队列满（writer 追上 reader）：丢最老一条事件，move tail
                if (nextHead == tail)
                {
                    tail = (tail + 1) % Capacity;
                    *(uint*)(p + 4) = tail;
                }

                byte* slot = p + HeaderSize + head * SlotSize;
                *(uint*)(slot + 0)  = type;
                *(int*) (slot + 4)  = x;
                *(int*) (slot + 8)  = y;
                *(uint*)(slot + 12) = button;
                *(int*) (slot + 16) = dx;
                *(int*) (slot + 20) = dy;
                *(uint*)(slot + 24) = 0;
                *(uint*)(slot + 28) = ++_sequence;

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
