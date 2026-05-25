using System;
using System.Runtime.InteropServices;
using System.Threading;
using JinguCheat.Overlay.Bootstrap;
using JinguCheat.Overlay.Core;

namespace JinguCheat.Overlay.Rendering
{
    /// <summary>
    /// Web 渲染引擎：从 <c>JinguCheat.WebHost.exe</c> 辅助进程读取离屏渲染的 BGRA 帧。
    /// <para>
    /// CefSharp 内部依赖 <c>System.ModuleHandle</c>、<c>System.Drawing.Common</c>
    /// 等被 Unity China 精简版 strip 的类型，不能直接在游戏 Mono 运行时里加载。
    /// 解法是把 CefSharp 移到独立子进程（完整 .NET Framework 4.7.2），子进程
    /// 通过 Win32 命名共享内存把每帧 BGRA 推送给我们；我们读出来再丢给 native overlay 渲染。
    /// </para>
    /// <para>
    /// 这里不使用 <c>System.IO.MemoryMappedFiles</c>（精简版整族被 strip），
    /// 改走 <see cref="Win32SharedMemory"/> 的 P/Invoke 实现。
    /// </para>
    /// </summary>
    public class WebRenderEngine : IWebRenderEngine
    {
        private static readonly TaggedLogger Logger = new TaggedLogger("WebRenderEngine");

        public const string MmfName = "Local\\JinguCheat.WebUI.Frame";
        public const int HeaderSize = 16;

        private IntPtr _frameBuffer = IntPtr.Zero;
        private int _frameBufferSize;
        private readonly object _frameLock = new object();
        private bool _disposed;
        private bool _initialized;

        private readonly FrameRateLimiter _frameRateLimiter = new FrameRateLimiter();
        private WebHostLauncher _launcher;
        private Win32SharedMemory _shared;
        private long _sharedCapacity;
        private uint _lastSeenSequence;

        public int Width { get; private set; }
        public int Height { get; private set; }
        public bool HasNewFrame { get; private set; }

        public bool Initialize(string htmlPath, int width, int height)
        {
            if (_initialized) return true;
            Width = width;
            Height = height;
            AllocateFrameBuffer();

            _sharedCapacity = HeaderSize + (long)width * height * 4;

            try
            {
                _shared = Win32SharedMemory.CreateOrOpen(MmfName, _sharedCapacity);
                Logger.Info("MMF created/opened: " + MmfName + " capacity=" + _sharedCapacity);
            }
            catch (Exception ex)
            {
                Logger.Exception("CreateOrOpen MMF failed; Web UI 不可见", ex);
                _initialized = true;
                return true;
            }

            try
            {
                _launcher = new WebHostLauncher();
                _launcher.Start(htmlPath, width, height);
                Logger.Info("WebHost child process launched.");
            }
            catch (Exception ex)
            {
                Logger.Exception("Launch WebHost failed; placeholder frame only.", ex);
            }

            _initialized = true;
            return true;
        }

        public void Resize(int width, int height)
        {
            var (cw, ch) = ResolutionHelper.ClampResolution(width, height);
            if (cw == Width && ch == Height) return;
            Width = cw;
            Height = ch;
            AllocateFrameBuffer();
            // 当前实现不支持运行时改 WebHost 渲染尺寸（MMF capacity 已固定）
        }

        public IntPtr GetFrameBuffer()
        {
            lock (_frameLock)
            {
                HasNewFrame = false;
                return _frameBuffer;
            }
        }

        public bool ShouldUpdateFrame()
        {
            TryPullFromMmf();
            return _frameRateLimiter.ShouldUpdateFrame(HasNewFrame);
        }

        public void MarkFrameConsumed() => _frameRateLimiter.MarkUpdated();

        public void SendMouseEvent(MouseEventType type, int x, int y, int delta) { /* TODO */ }
        public void SendKeyEvent(KeyEventType type, int keyCode) { /* TODO */ }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _launcher?.Dispose(); } catch { }
            try { _shared?.Dispose(); } catch { }
            _launcher = null;
            _shared = null;

            lock (_frameLock)
            {
                if (_frameBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_frameBuffer);
                    _frameBuffer = IntPtr.Zero;
                }
            }
        }

        private unsafe void TryPullFromMmf()
        {
            if (_shared == null || _shared.ViewPointer == IntPtr.Zero) return;
            try
            {
                byte* p = (byte*)_shared.ViewPointer;
                uint seq = *(uint*)p;
                if (seq == _lastSeenSequence || seq == 0) return;

                uint w = *(uint*)(p + 4);
                uint h = *(uint*)(p + 8);
                uint flags = *(uint*)(p + 12);
                if ((flags & 1u) == 0 || w == 0 || h == 0) return;

                long pixelBytes = (long)w * h * 4;
                if (pixelBytes > _sharedCapacity - HeaderSize) return;

                lock (_frameLock)
                {
                    if (pixelBytes > _frameBufferSize) return; // 尺寸不匹配先忽略
                    Buffer.MemoryCopy(
                        p + HeaderSize,
                        (void*)_frameBuffer,
                        _frameBufferSize,
                        pixelBytes);
                    HasNewFrame = true;
                }

                _lastSeenSequence = seq;
            }
            catch (Exception ex)
            {
                Logger.Exception("Pull MMF frame failed", ex);
            }
        }

        private void AllocateFrameBuffer()
        {
            int requiredSize = Width * Height * 4;
            lock (_frameLock)
            {
                if (requiredSize > _frameBufferSize)
                {
                    if (_frameBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_frameBuffer);
                    _frameBuffer = Marshal.AllocHGlobal(requiredSize);
                    _frameBufferSize = requiredSize;
                    unsafe
                    {
                        byte* p = (byte*)_frameBuffer;
                        for (int i = 0; i < requiredSize; i++) p[i] = 0;
                    }
                }
            }
        }
    }
}
