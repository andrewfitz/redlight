#include "swatches.h"

#include <windows.h>

#include <iostream>
#include <string_view>
#include <thread>
#include <vector>

namespace {

struct Display {
    HMONITOR handle{};
    MONITORINFOEXA info{};
};

constexpr int stop_hotkey = 1;

BOOL CALLBACK collect_monitor(HMONITOR monitor, HDC, LPRECT, LPARAM data) {
    auto& displays = *reinterpret_cast<std::vector<Display>*>(data);
    Display display{};
    display.handle = monitor;
    display.info.cbSize = sizeof(display.info);
    if (!GetMonitorInfoA(monitor, reinterpret_cast<MONITORINFO*>(&display.info))) {
        return FALSE;
    }
    displays.push_back(display);
    return TRUE;
}

void print_display(const Display& display) {
    const RECT& r = display.info.rcMonitor;
    std::cout << display.info.szDevice << '\t' << r.left << '\t' << r.top << '\t' << r.right
              << '\t' << r.bottom << '\t' << !!(display.info.dwFlags & MONITORINFOF_PRIMARY) << '\n';
}

LRESULT CALLBACK window_proc(HWND window, UINT message, WPARAM wparam, LPARAM lparam) {
    switch (message) {
    case WM_NCCREATE: {
        const auto& create = *reinterpret_cast<const CREATESTRUCTA*>(lparam);
        SetWindowLongPtrA(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(create.lpCreateParams));
        break;
    }
    case WM_PAINT: {
        PAINTSTRUCT paint{};
        HDC dc = BeginPaint(window, &paint);
        RECT client{};
        GetClientRect(window, &client);
        const auto* overlay = reinterpret_cast<const lab::Overlay*>(
            GetWindowLongPtrA(window, GWLP_USERDATA));
        if (overlay) {
            const auto tint = overlay->tint;
            SetDCBrushColor(dc, RGB(tint.red, tint.green, tint.blue));
            FillRect(dc, &client, static_cast<HBRUSH>(GetStockObject(DC_BRUSH)));
        } else {
            const auto brush = static_cast<HBRUSH>(GetStockObject(DC_BRUSH));
            for (std::size_t index = 0; index < lab::swatches.size(); ++index) {
                const auto row = static_cast<int>(index / lab::columns);
                const auto col = static_cast<int>(index % lab::columns);
                const RECT patch{client.right * col / lab::columns, client.bottom * row / lab::rows,
                                 client.right * (col + 1) / lab::columns, client.bottom * (row + 1) / lab::rows};
                const auto rgb = lab::swatches[index].rgb;
                SetDCBrushColor(dc, RGB(rgb.red, rgb.green, rgb.blue));
                FillRect(dc, &patch, brush);
            }
        }
        EndPaint(window, &paint);
        return 0;
    }
    case WM_DISPLAYCHANGE:
    case WM_DPICHANGED:
    case WM_CLOSE:
        PostQuitMessage(0);
        return 0;
    case WM_POWERBROADCAST:
        if (wparam == PBT_APMSUSPEND || wparam == PBT_APMRESUMEAUTOMATIC) {
            PostQuitMessage(0);
        }
        return TRUE;
    case WM_ERASEBKGND:
        return 1;
    case WM_MOUSEACTIVATE:
        return MA_NOACTIVATE;
    }
    return DefWindowProcA(window, message, wparam, lparam);
}

class LabWindow {
public:
    LabWindow(const RECT& rect, lab::Overlay* overlay, bool enabled = true) {
        if (!enabled) {
            return;
        }
        DWORD style = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (overlay) {
            style |= WS_EX_LAYERED | WS_EX_TRANSPARENT;
        }
        handle = CreateWindowExA(style, "RedlightOverlayLab", "Redlight Overlay Lab", WS_POPUP,
                                 rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top,
                                 nullptr, nullptr, GetModuleHandleA(nullptr), overlay);
    }

    LabWindow(const LabWindow&) = delete;
    LabWindow& operator=(const LabWindow&) = delete;

    ~LabWindow() {
        if (handle) {
            DestroyWindow(handle);
        }
    }

    bool show() const {
        return SetWindowPos(handle, HWND_TOPMOST, 0, 0, 0, 0,
                            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW) != FALSE;
    }

    HWND handle{};
};

int fail(const char* operation) {
    const DWORD error = GetLastError();
    std::cerr << operation << " failed (Win32 " << error << ")\n";
    return 1;
}

int message_loop() {
    MSG message{};
    while (true) {
        const BOOL result = GetMessageA(&message, nullptr, 0, 0);
        if (result == -1) {
            return fail("GetMessage");
        }
        if (!result || (message.message == WM_HOTKEY && message.wParam == stop_hotkey)) {
            return 0;
        }
        DispatchMessageA(&message);
    }
}

bool ready_to_show(const Display& display, ULONGLONG deadline) {
    const RECT& rect = display.info.rcMonitor;
    MONITORINFOEXA current{};
    current.cbSize = sizeof(current);
    return GetTickCount64() < deadline
        && MonitorFromRect(&rect, MONITOR_DEFAULTTONULL) == display.handle
        && GetMonitorInfoA(display.handle, reinterpret_cast<MONITORINFO*>(&current))
        && std::string_view(current.szDevice) == display.info.szDevice
        && EqualRect(&rect, &current.rcMonitor);
}

int show_probe(std::string_view mode, const Display& display, lab::Overlay overlay,
               bool exclude_capture, bool desktop, ULONGLONG deadline) {
    WNDCLASSA registration{};
    registration.hInstance = GetModuleHandleA(nullptr);
    registration.lpfnWndProc = window_proc;
    registration.lpszClassName = "RedlightOverlayLab";
    if (!RegisterClassA(&registration)) {
        return fail("RegisterClass");
    }

    // A new window or a reordered topmost window cannot be allowed to follow a display change.
    // Configure windows while hidden and check configuration before exposing either one.
    const RECT& rect = display.info.rcMonitor;
    LabWindow swatches(rect, nullptr, !desktop);
    if (!desktop && !swatches.handle) {
        return fail("Creating swatch window");
    }
    if (mode == "swatches") {
        if (!ready_to_show(display, deadline)) {
            std::cerr << "Display changed or the time limit elapsed during setup\n";
            return 1;
        }
        return swatches.show() ? message_loop() : fail("Showing swatch window");
    }

    LabWindow tint(rect, &overlay);
    if (!tint.handle) {
        return fail("Creating overlay window");
    }
    if (!SetLayeredWindowAttributes(tint.handle, 0, overlay.alpha, LWA_ALPHA)) {
        return fail("SetLayeredWindowAttributes");
    }
    if (exclude_capture) {
        if (!SetWindowDisplayAffinity(tint.handle, WDA_EXCLUDEFROMCAPTURE)) {
            return fail("SetWindowDisplayAffinity");
        }
        DWORD readback = 0;
        if (!GetWindowDisplayAffinity(tint.handle, &readback)) {
            return fail("GetWindowDisplayAffinity");
        }
        if (readback != WDA_EXCLUDEFROMCAPTURE) {
            std::cerr << "Overlay capture affinity did not match the requested value\n";
            return 1;
        }
    }

    if (!ready_to_show(display, deadline)) {
        std::cerr << "Display changed or the time limit elapsed during setup\n";
        return 1;
    }
    if (!desktop && !swatches.show()) {
        return fail("Showing swatch window");
    }
    if (!ready_to_show(display, deadline)) {
        std::cerr << "Display changed or the time limit elapsed during setup\n";
        return 1;
    }
    return tint.show() ? message_loop() : fail("Showing overlay window");
}

}  // namespace

int run_windows(std::string_view mode, const char* display_name, int seconds, lab::Overlay overlay,
                bool exclude_capture, bool desktop) {
    if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)) {
        return fail("SetProcessDpiAwarenessContext");
    }

    std::vector<Display> displays;
    if (!EnumDisplayMonitors(nullptr, nullptr, collect_monitor, reinterpret_cast<LPARAM>(&displays))) {
        return fail("EnumDisplayMonitors or GetMonitorInfo");
    }
    if (mode == "list") {
        std::cout << "gdi_name\tleft\ttop\tright\tbottom\tprimary\n";
        for (const auto& display : displays) {
            print_display(display);
        }
        return displays.empty() ? 1 : 0;
    }

    const Display* selected = nullptr;
    for (const auto& display : displays) {
        if (std::string_view(display.info.szDevice) == display_name) {
            if (selected) {
                std::cerr << "Multiple desktop rectangles matched the requested GDI name\n";
                return 2;
            }
            selected = &display;
        }
    }
    if (!selected) {
        std::cerr << "No desktop rectangle matched the requested GDI name. Run list.\n";
        return 2;
    }

    // Registering a thread hotkey and peeking for a message ensure the UI thread has a queue
    // before the watchdog posts to it. No visible window is created until the watchdog starts.
    MSG message{};
    PeekMessageA(&message, nullptr, 0, 0, PM_NOREMOVE);
    if (!RegisterHotKey(nullptr, stop_hotkey, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_F10)) {
        return fail("RegisterHotKey (Ctrl+Shift+F10)");
    }
    const HANDLE done = CreateEventA(nullptr, TRUE, FALSE, nullptr);
    if (!done) {
        return fail("CreateEvent");
    }

    std::cout << "mode=" << mode << " duration_seconds=" << seconds
              << " alpha=" << static_cast<int>(overlay.alpha)
              << " rgb=" << static_cast<int>(overlay.tint.red) << ','
              << static_cast<int>(overlay.tint.green) << ',' << static_cast<int>(overlay.tint.blue)
              << " capture=" << (exclude_capture ? "exclude" : "include")
              << " substrate=" << (desktop ? "desktop" : "swatches") << '\n';
    std::cout << "gdi_name\tleft\ttop\tright\tbottom\tprimary\n";
    print_display(*selected);
    std::cout << "Stop with Ctrl+Shift+F10 or Ctrl+C.\n" << std::flush;

    const DWORD thread_id = GetCurrentThreadId();
    const auto deadline = GetTickCount64() + static_cast<ULONGLONG>(seconds) * 1000;
    std::thread watchdog([=] {
        const auto now = GetTickCount64();
        const auto timeout = deadline > now ? static_cast<DWORD>(deadline - now) : 0;
        if (WaitForSingleObject(done, timeout) != WAIT_OBJECT_0) {
            PostThreadMessageA(thread_id, WM_QUIT, 0, 0);
            if (WaitForSingleObject(done, 1000) != WAIT_OBJECT_0) {
                TerminateProcess(GetCurrentProcess(), 3);
            }
        }
    });
    const int result = show_probe(mode, *selected, overlay, exclude_capture, desktop, deadline);
    SetEvent(done);
    watchdog.join();
    CloseHandle(done);
    UnregisterHotKey(nullptr, stop_hotkey);
    if (!result) {
        std::cout << "Probe windows closed.\n";
    }
    return result;
}
