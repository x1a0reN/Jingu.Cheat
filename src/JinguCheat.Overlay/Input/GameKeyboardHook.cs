using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using JinguCheat.Overlay.Bootstrap;

namespace JinguCheat.Overlay.Input
{
    /// <summary>
    /// 全局低级键盘钩子（<c>WH_KEYBOARD_LL</c>）。
    /// <para>
    /// Overlay 可见时：
    ///   - 把 KeyDown/KeyUp 写入 <see cref="KeyboardMmfWriter"/>；
    ///   - 同时调用 <c>ToUnicode</c> 把字符（含中文输入法 / 大写锁定 / 修饰键）转出来推送 Char 事件；
    ///   - <b>吃掉事件</b>（Toggle 热键 Home 除外，让游戏侧热键能切换 visible）。
    /// </para>
    /// <para>
    /// Overlay 隐藏时：直接 CallNextHookEx 放行，零损耗。
    /// </para>
    /// <para>
    /// 钩子线程必须有消息泵，所以与 <see cref="GameInputHook"/> 一样自建后台线程跑
    /// GetMessage 循环，Dispose 时 PostThreadMessage(WM_QUIT) 优雅退出。
    /// </para>
    /// </summary>
    internal sealed class GameKeyboardHook : IDisposable
    {
        private static readonly TaggedLogger Log = new TaggedLogger("GameKeyboardHook");

        // ----- Win32 imports -----
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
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
        private static extern short GetKeyState(int nVirtKey);
        [DllImport("user32.dll")]
        private static extern bool GetKeyboardState(byte[] lpKeyState);
        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);
        [DllImport("user32.dll")]
        private static extern int ToUnicode(uint wVirtKey, uint wScanCode, byte[] lpKeyState,
            [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pwszBuff,
            int cchBuff, uint wFlags);

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int pt_x; public int pt_y; }

        private const int  WH_KEYBOARD_LL  = 13;
        private const uint WM_QUIT         = 0x0012;
        private const uint WM_KEYDOWN      = 0x0100;
        private const uint WM_KEYUP        = 0x0101;
        private const uint WM_SYSKEYDOWN   = 0x0104;
        private const uint WM_SYSKEYUP     = 0x0105;

        // 不拦截的功能键（只转发，不吃，让游戏热键也能切换 visible）
        // Toggle 由 OverlayManager 通过 ToggleKey 注入
        public uint ToggleKey { get; set; } = 0x24; // VK_HOME 默认

        // ----- runtime -----
        private LowLevelKeyboardProc _proc;
        private IntPtr _hookHandle;
        private Thread _thread;
        private uint _threadId;
        private KeyboardMmfWriter _writer;
        private volatile bool _stopRequested;
        private readonly byte[] _keyState = new byte[256];

        public Func<bool> IsActive { get; set; } = () => false;

        public bool Start(KeyboardMmfWriter writer)
        {
            if (_thread != null) return true;
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _proc = HookProc;
            _thread = new Thread(ThreadProc)
            {
                IsBackground = true,
                Name = "JinguCheat.KeyboardHook"
            };
            _thread.Start();
            return true;
        }

        private void ThreadProc()
        {
            _threadId = GetCurrentThreadId();
            IntPtr hMod = GetModuleHandleW(null);
            _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, hMod, 0);
            if (_hookHandle == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                Log.Error("SetWindowsHookEx(WH_KEYBOARD_LL) failed err=" + err);
                return;
            }
            Log.Info("WH_KEYBOARD_LL installed.");

            while (!_stopRequested)
            {
                int r = GetMessage(out MSG msg, IntPtr.Zero, 0, 0);
                if (r == 0 || r == -1) break;
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            try { UnhookWindowsHookEx(_hookHandle); } catch { }
            _hookHandle = IntPtr.Zero;
            Log.Info("Keyboard hook thread exited.");
        }

        private unsafe IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0 || lParam == IntPtr.Zero)
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            bool active;
            try { active = IsActive(); } catch { active = false; }
            if (!active)
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            // KBDLLHOOKSTRUCT 内存布局：
            //   DWORD vkCode;       // offset 0
            //   DWORD scanCode;     // 4
            //   DWORD flags;        // 8
            //   DWORD time;         // 12
            //   ULONG_PTR dwExtraInfo; // 16
            uint* p = (uint*)lParam;
            uint vkCode   = p[0];
            uint scanCode = p[1];

            uint msg = (uint)wParam.ToInt64();
            bool isDown = (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN);
            bool isUp   = (msg == WM_KEYUP   || msg == WM_SYSKEYUP);
            if (!isDown && !isUp)
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            // Toggle 热键不能吃 —— 让 OverlayManager 主线程的 HotkeySystem 能收到，
            // 否则一旦 panel visible，按 Home 又被我们吃掉就退不出来了
            if (vkCode == ToggleKey)
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            uint modifiers = BuildModifiers();

            // 推送 KeyDown/KeyUp 到 panel
            _writer.PushKey(isDown, vkCode, modifiers);

            // KeyDown 时尝试解出可见字符（含中文 / 标点 / 大写）推送一条 Char 事件
            // 这样浏览器里 input 框能收到 input event
            if (isDown)
            {
                try
                {
                    if (GetKeyboardState(_keyState))
                    {
                        var sb = new StringBuilder(8);
                        int n = ToUnicode(vkCode, scanCode, _keyState, sb, sb.Capacity, 0);
                        if (n > 0)
                        {
                            for (int i = 0; i < sb.Length; i++)
                            {
                                ushort ch = sb[i];
                                if (ch >= 0x20 || ch == 0x09 /* Tab */ || ch == 0x0D /* Enter */ || ch == 0x08 /* Backspace */)
                                {
                                    _writer.PushChar(ch, modifiers);
                                }
                            }
                        }
                    }
                }
                catch { /* swallow */ }
            }

            return new IntPtr(1); // 吃掉，避免穿透到游戏
        }

        private uint BuildModifiers()
        {
            uint m = 0;
            if ((GetKeyState(0x10) & 0x8000) != 0) m |= KeyboardMmfWriter.ModShift;
            if ((GetKeyState(0x11) & 0x8000) != 0) m |= KeyboardMmfWriter.ModCtrl;
            if ((GetKeyState(0x12) & 0x8000) != 0) m |= KeyboardMmfWriter.ModAlt;
            return m;
        }

        public void Dispose()
        {
            if (_thread == null) return;
            _stopRequested = true;
            try { PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
            _thread = null;
        }
    }
}
