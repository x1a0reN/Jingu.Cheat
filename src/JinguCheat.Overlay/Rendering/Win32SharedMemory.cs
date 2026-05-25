using System;
using System.Runtime.InteropServices;

namespace JinguCheat.Overlay.Rendering
{
    /// <summary>
    /// 跨进程命名共享内存的最小封装，全部 P/Invoke 实现。
    /// <para>
    /// 不使用 <c>System.IO.MemoryMappedFiles</c>：在 Unity China 精简 mscorlib
    /// 中整族都被 strip。直接走 <c>kernel32!CreateFileMappingW</c> +
    /// <c>MapViewOfFile</c> 也避开了 <c>SafeHandle</c> / <c>UnmanagedMemoryAccessor</c>
    /// 等被 strip 的类型。
    /// </para>
    /// </summary>
    internal sealed unsafe class Win32SharedMemory : IDisposable
    {
        private const uint PAGE_READWRITE = 0x04;
        private const uint FILE_MAP_READ  = 0x0004;
        private const uint FILE_MAP_WRITE = 0x0002;
        private const uint FILE_MAP_ALL_ACCESS = 0xF001F;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileMappingW(
            IntPtr hFile,
            IntPtr lpFileMappingAttributes,
            uint flProtect,
            uint dwMaximumSizeHigh,
            uint dwMaximumSizeLow,
            string lpName);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenFileMappingW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void* MapViewOfFile(
            IntPtr hFileMappingObject,
            uint dwDesiredAccess,
            uint dwFileOffsetHigh,
            uint dwFileOffsetLow,
            UIntPtr dwNumberOfBytesToMap);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnmapViewOfFile(void* lpBaseAddress);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        private IntPtr _mapping;
        private void* _viewPtr;
        private long _capacity;

        public IntPtr ViewPointer => new IntPtr(_viewPtr);
        public long Capacity => _capacity;

        /// <summary>CreateOrOpen 命名映射；若已存在则附加，否则新建。</summary>
        public static Win32SharedMemory CreateOrOpen(string name, long capacity)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            var sm = new Win32SharedMemory();
            uint hi = (uint)(capacity >> 32);
            uint lo = (uint)(capacity & 0xFFFFFFFF);

            sm._mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, IntPtr.Zero, PAGE_READWRITE, hi, lo, name);
            if (sm._mapping == IntPtr.Zero)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateFileMappingW failed");

            sm._viewPtr = MapViewOfFile(sm._mapping, FILE_MAP_ALL_ACCESS, 0, 0, new UIntPtr((ulong)capacity));
            if (sm._viewPtr == null)
            {
                int err = Marshal.GetLastWin32Error();
                CloseHandle(sm._mapping);
                sm._mapping = IntPtr.Zero;
                throw new System.ComponentModel.Win32Exception(err, "MapViewOfFile failed");
            }
            sm._capacity = capacity;
            return sm;
        }

        public void Dispose()
        {
            if (_viewPtr != null)
            {
                UnmapViewOfFile(_viewPtr);
                _viewPtr = null;
            }
            if (_mapping != IntPtr.Zero)
            {
                CloseHandle(_mapping);
                _mapping = IntPtr.Zero;
            }
            _capacity = 0;
        }
    }
}
