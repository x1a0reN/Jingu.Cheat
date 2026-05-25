#include "kiero_intern.hpp"

namespace kiero {
namespace _ {

static LRESULT CALLBACK dummy_window_proc(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam) {
    return DefWindowProcA(hwnd, message, wparam, lparam);
}

void create_dummy_win32_window(DummyWin32Window* window) {
    ZeroMemory(window, sizeof(DummyWin32Window));
    window->wc.cbSize = sizeof(WNDCLASSEXA);
    window->wc.lpfnWndProc = dummy_window_proc;
    window->wc.hInstance = GetModuleHandleA(nullptr);
    window->wc.lpszClassName = "JinguKieroDummyWindow";
    RegisterClassExA(&window->wc);
    window->hwnd = CreateWindowExA(
        0,
        window->wc.lpszClassName,
        "JinguKieroDummyWindow",
        WS_OVERLAPPEDWINDOW,
        0, 0, 100, 100,
        nullptr,
        nullptr,
        window->wc.hInstance,
        nullptr
    );
}

void destroy_dummy_win32_window(DummyWin32Window* window) {
    if (window->hwnd) {
        DestroyWindow(window->hwnd);
        window->hwnd = nullptr;
    }
    if (window->wc.lpszClassName) {
        UnregisterClassA(window->wc.lpszClassName, window->wc.hInstance);
    }
}

} // namespace _
} // namespace kiero
