using System;
using System.Runtime.InteropServices;
using System.Threading;
using JinguCheat.Overlay.Core;

namespace JinguCheat.Overlay.Bridge
{
    /// <summary>
    /// 共享内存桥接实现。
    /// 使用 Marshal.AllocHGlobal 分配双缓冲共享内存，供 C# 写入端和 Native 读取端通信。
    /// </summary>
    public sealed class SharedMemoryBridge : ISharedMemoryBridge
    {
        private IntPtr _memoryPtr = IntPtr.Zero;
        private uint _totalSize;
        private uint _singleBufferSize;
        private int _writeIndex;
        private bool _disposed;

        /// <summary>
        /// 获取共享内存基地址指针，用于通过 P/Invoke 传递给 Native DLL。
        /// </summary>
        public IntPtr GetPointer() => _memoryPtr;

        /// <summary>
        /// 获取共享内存总大小。
        /// </summary>
        public uint TotalSize => _totalSize;

        /// <inheritdoc/>
        public bool Initialize(int maxWidth, int maxHeight)
        {
            if (_memoryPtr != IntPtr.Zero)
                return true; // 已初始化

            if (maxWidth <= 0 || maxHeight <= 0)
                return false;

            _singleBufferSize = (uint)(maxWidth * maxHeight * 4);
            _totalSize = OverlaySharedConstants.DataOffset + _singleBufferSize * 2;

            try
            {
                _memoryPtr = Marshal.AllocHGlobal((int)_totalSize);
            }
            catch (OutOfMemoryException)
            {
                _memoryPtr = IntPtr.Zero;
                return false;
            }

            // 清零整个内存区域
            unsafe
            {
                byte* ptr = (byte*)_memoryPtr.ToPointer();
                for (uint i = 0; i < _totalSize; i++)
                {
                    ptr[i] = 0;
                }
            }

            // 写入头部信息
            unsafe
            {
                OverlaySharedHeader* header = (OverlaySharedHeader*)_memoryPtr.ToPointer();
                header->Magic = OverlaySharedConstants.Magic;
                header->Version = OverlaySharedConstants.Version;
                header->TotalSize = _totalSize;
                header->SingleBufferSize = _singleBufferSize;
            }

            _writeIndex = 0;

            // 初始化控制区：writeIndex=0, readIndex=0
            unsafe
            {
                OverlaySharedControl* control = (OverlaySharedControl*)((byte*)_memoryPtr.ToPointer() + 64);
                control->WriteIndex = 0;
                control->ReadIndex = 0;
                control->Command = (uint)Core.OverlayCommand.None;
                control->RenderStateValue = (uint)Core.RenderState.Uninitialized;
                control->FrameWidth = 0;
                control->FrameHeight = 0;
                control->FrameStride = 0;
                control->FrameSequence = 0;
                control->Visible = 0;
            }

            return true;
        }

        /// <inheritdoc/>
        public void WriteFrame(IntPtr bgraData, int width, int height, int stride)
        {
            if (_memoryPtr == IntPtr.Zero || bgraData == IntPtr.Zero)
                return;

            if (width <= 0 || height <= 0 || stride <= 0)
                return;

            uint frameSize = (uint)(height * stride);
            if (frameSize > _singleBufferSize)
                return;

            unsafe
            {
                byte* basePtr = (byte*)_memoryPtr.ToPointer();

                // 1. 写入像素数据到 Buffer[writeIndex]
                uint bufferOffset = OverlaySharedConstants.DataOffset + (uint)_writeIndex * _singleBufferSize;
                byte* destPtr = basePtr + bufferOffset;
                Buffer.MemoryCopy(
                    bgraData.ToPointer(),
                    destPtr,
                    _singleBufferSize,
                    frameSize);

                // 2. 更新帧元信息
                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);
                control->FrameWidth = (uint)width;
                control->FrameHeight = (uint)height;
                control->FrameStride = (uint)stride;

                // 3. 递增帧序列号
                control->FrameSequence++;

                // 4. 内存屏障确保上面的写入对其他线程可见
                Thread.MemoryBarrier();

                // 5. 原子写入 readIndex = writeIndex（通知读取端新帧可用）
                Interlocked.Exchange(ref *(int*)&control->ReadIndex, _writeIndex);

                // 6. 切换 writeIndex 到另一个缓冲区
                _writeIndex = 1 - _writeIndex;
                control->WriteIndex = (uint)_writeIndex;
            }
        }

        /// <inheritdoc/>
        public void SetCommand(Core.OverlayCommand command)
        {
            if (_memoryPtr == IntPtr.Zero)
                return;

            unsafe
            {
                OverlaySharedControl* control = (OverlaySharedControl*)((byte*)_memoryPtr.ToPointer() + 64);

                // 原子写入命令
                Interlocked.Exchange(ref *(int*)&control->Command, (int)command);

                // 同步更新 visible 标志
                if (command == Core.OverlayCommand.Show)
                    Interlocked.Exchange(ref *(int*)&control->Visible, 1);
                else if (command == Core.OverlayCommand.Hide)
                    Interlocked.Exchange(ref *(int*)&control->Visible, 0);
            }
        }

        /// <inheritdoc/>
        public Core.RenderState ReadState()
        {
            if (_memoryPtr == IntPtr.Zero)
                return Core.RenderState.Uninitialized;

            unsafe
            {
                OverlaySharedControl* control = (OverlaySharedControl*)((byte*)_memoryPtr.ToPointer() + 64);

                // 原子读取渲染状态
                int state = Interlocked.CompareExchange(ref *(int*)&control->RenderStateValue, 0, 0);
                return (Core.RenderState)(uint)state;
            }
        }

        /// <summary>
        /// 释放非托管共享内存。
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            if (_memoryPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_memoryPtr);
                _memoryPtr = IntPtr.Zero;
            }
        }
    }
}
