using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace JinguCheat.WebHost
{
    /// <summary>
    /// WebHost 与游戏侧 WebRenderEngine 之间的命名共享内存协议。
    /// <para>
    /// MMF 名称：<c>Local\JinguCheat.WebUI.Frame</c>
    /// </para>
    /// <para>
    /// 内存布局（小端）：
    /// </para>
    /// <code>
    ///   [0..4)   uint sequence   ← 每次完整写入后 +1，读端用来检测新帧
    ///   [4..8)   uint width
    ///   [8..12)  uint height
    ///   [12..16) uint flags      ← bit0 = HasContent
    ///   [16..)   BGRA8 pixels    ← width*height*4 字节
    /// </code>
    /// <para>
    /// 写入流程：写元信息 → 写像素 → MemoryBarrier → sequence++
    /// 读端读到 sequence 变化即视为新帧。
    /// </para>
    /// </summary>
    internal sealed class WebHostMmfWriter : IDisposable
    {
        public const string MmfName = "Local\\JinguCheat.WebUI.Frame";
        public const int HeaderSize = 16;

        private readonly int _maxWidth;
        private readonly int _maxHeight;
        private readonly long _capacity;

        private MemoryMappedFile _mmf;
        private MemoryMappedViewAccessor _view;
        private uint _sequence;
        private readonly object _sync = new object();

        public WebHostMmfWriter(int maxWidth, int maxHeight)
        {
            _maxWidth = maxWidth;
            _maxHeight = maxHeight;
            _capacity = HeaderSize + (long)maxWidth * maxHeight * 4;
        }

        public void Open()
        {
            // 用 CreateOrOpen 让进程顺序无关：谁先起谁创建
            _mmf = MemoryMappedFile.CreateOrOpen(MmfName, _capacity, MemoryMappedFileAccess.ReadWrite);
            _view = _mmf.CreateViewAccessor(0, _capacity, MemoryMappedFileAccess.ReadWrite);

            // 头部清零
            _view.Write(0, (uint)0);
            _view.Write(4, (uint)0);
            _view.Write(8, (uint)0);
            _view.Write(12, (uint)0);
        }

        /// <summary>把 BGRA buffer 写入 MMF，递增 sequence 通知读端。</summary>
        public unsafe void WriteFrame(IntPtr bgra, int width, int height)
        {
            if (_view == null) return;
            if (width <= 0 || height <= 0) return;
            long pixelBytes = (long)width * height * 4;
            if (pixelBytes > _capacity - HeaderSize) return;

            lock (_sync)
            {
                byte* basePtr = null;
                try
                {
                    _view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);

                    // 1. 先写元信息（不含 sequence）
                    *(uint*)(basePtr + 4)  = (uint)width;
                    *(uint*)(basePtr + 8)  = (uint)height;
                    *(uint*)(basePtr + 12) = 1u; // HasContent

                    // 2. 拷贝像素
                    Buffer.MemoryCopy(
                        (void*)bgra,
                        basePtr + HeaderSize,
                        _capacity - HeaderSize,
                        pixelBytes);

                    Thread.MemoryBarrier();

                    // 3. 最后写 sequence —— 读端看到这个变化即视为整帧就绪
                    _sequence++;
                    *(uint*)basePtr = _sequence;
                }
                finally
                {
                    if (basePtr != null)
                        _view.SafeMemoryMappedViewHandle.ReleasePointer();
                }
            }
        }

        public void Dispose()
        {
            try { _view?.Dispose(); } catch { }
            try { _mmf?.Dispose(); } catch { }
            _view = null;
            _mmf = null;
        }
    }
}
