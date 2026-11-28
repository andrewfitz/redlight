#include "policy.h"

#include <windows.h>
#include <magnification.h>
#include <tlhelp32.h>
#include <wtsapi32.h>

#include <algorithm>
#include <charconv>
#include <cwchar>
#include <iostream>
#include <string_view>

namespace {

constexpr const char* color_filter_key = "Software\\Microsoft\\ColorFiltering";
HANDLE cleanup_finished = nullptr;
volatile LONG cancelled = 0;

BOOL WINAPI console_stop(DWORD signal) {
    if (signal != CTRL_C_EVENT && signal != CTRL_BREAK_EVENT && signal != CTRL_CLOSE_EVENT) {
        return FALSE;
    }
    InterlockedExchange(&cancelled, 1);
    if (signal == CTRL_CLOSE_EVENT) {
        WaitForSingleObject(cleanup_finished, 3500);
    }
    return TRUE;
}

bool interrupted() {
    return InterlockedCompareExchange(&cancelled, 0, 0) != 0;
}

bool same_name(HANDLE object, const wchar_t* expected) {
    wchar_t name[128]{};
    return object
        && GetUserObjectInformationW(object, UOI_NAME, name, sizeof(name), nullptr)
        && _wcsicmp(name, expected) == 0;
}

std::optional<DWORD> console_session() {
    DWORD session = 0;
    if (!ProcessIdToSessionId(GetCurrentProcessId(), &session)
        || session == 0 || session != WTSGetActiveConsoleSessionId()
        || GetSystemMetrics(SM_REMOTESESSION) || GetSystemMetrics(SM_REMOTECONTROL)) {
        return std::nullopt;
    }
    LPWSTR protocol = nullptr;
    DWORD bytes = 0;
    if (!WTSQuerySessionInformationW(WTS_CURRENT_SERVER_HANDLE, session, WTSClientProtocolType,
                                     &protocol, &bytes)) {
        return std::nullopt;
    }
    const bool local = protocol && bytes == sizeof(USHORT)
        && *reinterpret_cast<const USHORT*>(protocol) == 0;
    WTSFreeMemory(protocol);
    if (!local || !same_name(GetProcessWindowStation(), L"WinSta0")
        || !same_name(GetThreadDesktop(GetCurrentThreadId()), L"Default")) {
        return std::nullopt;
    }
    HDESK input = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    const bool default_input = same_name(input, L"Default");
    if (input) {
        CloseDesktop(input);
    }
    return default_input ? std::optional<DWORD>{session} : std::nullopt;
}

lab::Machine machine_type(USHORT machine) {
    switch (machine) {
    case IMAGE_FILE_MACHINE_UNKNOWN:
        return lab::Machine::unknown;
    case IMAGE_FILE_MACHINE_AMD64:
        return lab::Machine::x64;
    case IMAGE_FILE_MACHINE_ARM64:
        return lab::Machine::arm64;
    default:
        return lab::Machine::unsupported;
    }
}

bool native_architecture() {
#if defined(_M_ARM64EC)
    constexpr auto compiled = lab::Machine::unsupported;
#elif defined(_M_ARM64) || defined(__aarch64__)
    constexpr auto compiled = lab::Machine::arm64;
#elif defined(_M_X64) || defined(__x86_64__)
    constexpr auto compiled = lab::Machine::x64;
#else
    constexpr auto compiled = lab::Machine::unsupported;
#endif
    USHORT process = 0;
    USHORT machine = 0;
    return IsWow64Process2(GetCurrentProcess(), &process, &machine)
        && lab::native_process(compiled, machine_type(process), machine_type(machine));
}

bool all_outputs_sdr() {
    UINT32 path_count = 0;
    UINT32 mode_count = 0;
    constexpr UINT32 flags = QDC_ONLY_ACTIVE_PATHS;
    if (GetDisplayConfigBufferSizes(flags, &path_count, &mode_count) != ERROR_SUCCESS
        || !path_count || !mode_count) {
        return false;
    }
    std::array<DISPLAYCONFIG_PATH_INFO, 32> paths{};
    std::array<DISPLAYCONFIG_MODE_INFO, 128> modes{};
    if (path_count > paths.size() || mode_count > modes.size()) {
        return false;
    }
    if (QueryDisplayConfig(flags, &path_count, paths.data(), &mode_count, modes.data(), nullptr)
        != ERROR_SUCCESS || !path_count) {
        return false;
    }
    for (UINT32 i = 0; i < path_count; ++i) {
        const auto& target = paths[i].targetInfo;
        DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2 color{};
        color.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2;
        color.header.size = sizeof(color);
        color.header.adapterId = target.adapterId;
        color.header.id = target.id;
        if (!target.targetAvailable
            || DisplayConfigGetDeviceInfo(&color.header) != ERROR_SUCCESS
            || color.advancedColorActive
            || color.activeColorMode != DISPLAYCONFIG_ADVANCED_COLOR_MODE_SDR) {
            return false;
        }
    }
    return true;
}

bool magnifier_absent(DWORD session) {
    const HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snapshot == INVALID_HANDLE_VALUE) {
        return false;
    }
    PROCESSENTRY32W process{};
    process.dwSize = sizeof(process);
    BOOL found = Process32FirstW(snapshot, &process);
    bool absent = false;
    while (found) {
        if (_wcsicmp(process.szExeFile, L"Magnify.exe") == 0) {
            DWORD owner_session = 0;
            if (!ProcessIdToSessionId(process.th32ProcessID, &owner_session) || owner_session == session) {
                break;
            }
        }
        found = Process32NextW(snapshot, &process);
        if (!found) {
            absent = GetLastError() == ERROR_NO_MORE_FILES;
        }
    }
    CloseHandle(snapshot);
    return absent;
}

bool accessibility_inactive() {
    HIGHCONTRASTW contrast{};
    contrast.cbSize = sizeof(contrast);
    if (!SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(contrast), &contrast, 0)
        || (contrast.dwFlags & HCF_HIGHCONTRASTON)) {
        return false;
    }
    DWORD active = 0;
    DWORD size = sizeof(active);
    const LSTATUS result = RegGetValueA(HKEY_CURRENT_USER, color_filter_key, "Active",
                                        RRF_RT_REG_DWORD, nullptr, &active, &size);
    return result == ERROR_FILE_NOT_FOUND || result == ERROR_PATH_NOT_FOUND
        || (result == ERROR_SUCCESS && active == 0);
}

class Magnification {
    // Declared before the function pointer members so they resolve against the loaded DLL.
    HMODULE module = LoadLibraryExW(L"Magnification.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);

public:
    using StartStop = BOOL(WINAPI*)();
    using ColorEffect = BOOL(WINAPI*)(PMAGCOLOREFFECT);
    using Transform = BOOL(WINAPI*)(float*, int*, int*);

    const ColorEffect read = symbol<ColorEffect>("MagGetFullscreenColorEffect");
    const ColorEffect write = symbol<ColorEffect>("MagSetFullscreenColorEffect");
    const Transform transform = symbol<Transform>("MagGetFullscreenTransform");

    bool start() {
        const auto initialize = symbol<StartStop>("MagInitialize");
        uninitialize = symbol<StartStop>("MagUninitialize");
        initialized = read && write && transform && initialize && uninitialize && initialize();
        return initialized;
    }

    ~Magnification() {
        if (initialized) {
            uninitialize();
        }
        if (module) {
            FreeLibrary(module);
        }
    }

private:
    StartStop uninitialize = nullptr;
    bool initialized = false;

    template <class Function>
    Function symbol(const char* name) const {
        return module ? reinterpret_cast<Function>(GetProcAddress(module, name)) : nullptr;
    }
};

std::optional<lab::Matrix> read_matrix(const Magnification& mag) {
    MAGCOLOREFFECT effect{};
    if (!mag.read(&effect)) {
        return std::nullopt;
    }
    lab::Matrix matrix{};
    for (std::size_t i = 0; i < matrix.size(); ++i) {
        matrix[i] = effect.transform[i / 5][i % 5];
    }
    return matrix;
}

bool write_matrix(const Magnification& mag, const lab::Matrix& matrix) {
    MAGCOLOREFFECT effect{};
    for (std::size_t i = 0; i < matrix.size(); ++i) {
        effect.transform[i / 5][i % 5] = matrix[i];
    }
    return mag.write(&effect) != FALSE;
}

void print_matrix(const char* state, const std::optional<lab::Matrix>& matrix) {
    std::cout << state << '=';
    if (matrix) {
        for (std::size_t i = 0; i < matrix->size(); ++i) {
            std::cout << (i ? "," : "") << (*matrix)[i];
        }
    } else {
        std::cout << "unavailable";
    }
    std::cout << std::endl;
}

bool unit_magnification(const Magnification& mag) {
    float level = 0;
    int x = 0;
    int y = 0;
    return mag.transform(&level, &x, &y) && level == 1.0f && x == 0 && y == 0;
}

const char* block_reason(const Magnification& mag, DWORD session) {
    if (!all_outputs_sdr()) {
        return "sdr_not_confirmed_for_every_target";
    }
    if (!magnifier_absent(session)) {
        return "magnifier_present_or_unknown";
    }
    if (!accessibility_inactive()) {
        return "accessibility_filter_active_or_query_failed";
    }
    if (!unit_magnification(mag)) {
        return "fullscreen_zoom_active_or_unknown";
    }
    return nullptr;
}

int refuse(const char* reason) {
    std::cout << "result=refused reason=" << reason << std::endl;
    return 2;
}

struct ProbeLock {
    const HANDLE handle = CreateMutexW(nullptr, FALSE, L"Local\\RedlightMatrixLab");
    const bool acquired = handle && WaitForSingleObject(handle, 0) == WAIT_OBJECT_0;
    ~ProbeLock() {
        if (acquired) {
            ReleaseMutex(handle);
        }
        if (handle) {
            CloseHandle(handle);
        }
    }
};

struct ConsoleStop {
    const bool ready = init();
    static bool init() {
        cleanup_finished = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!cleanup_finished) {
            return false;
        }
        if (!SetConsoleCtrlHandler(console_stop, TRUE)) {
            CloseHandle(cleanup_finished);
            return false;
        }
        return true;
    }
    ~ConsoleStop() {
        if (ready) {
            SetEvent(cleanup_finished);
            SetConsoleCtrlHandler(console_stop, FALSE);
            // Keep the event valid until process exit for an in-flight console-close callback.
        }
    }
};

int status(const Magnification& mag, DWORD session) {
    const auto baseline = read_matrix(mag);
    print_matrix("current", baseline);
    if (!baseline || !lab::matches(*baseline, lab::identity)) {
        return refuse("fullscreen_matrix_nonidentity_or_unknown");
    }
    if (const auto reason = block_reason(mag, session)) {
        return refuse(reason);
    }
    std::cout << "result=identity preflight=eligible writes=0\n";
    return 0;
}

int probe(const Magnification& mag, DWORD session, int hold_ms) {
    DWORD input_mode = 0;
    if (!GetConsoleMode(GetStdHandle(STD_INPUT_HANDLE), &input_mode) || !(input_mode & ENABLE_PROCESSED_INPUT)) {
        return refuse("interactive_console_with_processed_input_required");
    }
    const ProbeLock lock;
    if (!lock.acquired) {
        return refuse("another_probe_or_lock_unavailable");
    }
    const ConsoleStop stop;
    if (!stop.ready) {
        return refuse("console_cancellation_unavailable");
    }

    std::cout << "scope=desktop-wide effect=desaturate hold_ms=" << hold_ms
              << " Ctrl+C cancels" << std::endl;
    if (const auto reason = block_reason(mag, session)) {
        return refuse(reason);
    }
    const auto baseline = read_matrix(mag);
    if (!baseline || !lab::matches(*baseline, lab::identity)) {
        print_matrix("current", baseline);
        return refuse("fullscreen_matrix_nonidentity_or_unknown");
    }
    if (interrupted() || console_session() != session) {
        return refuse("context_changed_before_apply");
    }

    const auto deadline = GetTickCount64() + static_cast<ULONGLONG>(hold_ms);
    const bool apply_succeeded = write_matrix(mag, lab::desaturate);
    if (!apply_succeeded) {
        // A failed setter gives us no ownership claim even if the slot now matches the request.
        const auto current = console_session() == session ? read_matrix(mag) : std::nullopt;
        const bool baseline_unchanged = current && lab::matches(*current, *baseline);
        SetEvent(cleanup_finished);
        print_matrix("baseline", baseline);
        print_matrix("current", current);
        std::cout << "result=apply_failed restore="
                  << (baseline_unchanged ? "already_baseline" : "skipped_owner_unconfirmed") << std::endl;
        return baseline_unchanged ? 3 : 4;
    }

    const auto applied = read_matrix(mag);
    const bool verified_apply = applied && lab::matches(*applied, lab::desaturate);
    const char* stop_reason = "timeout";
    if (!verified_apply) {
        stop_reason = "apply_readback_mismatch_or_unavailable";
    } else {
        while (GetTickCount64() < deadline) {
            if (interrupted()) {
                stop_reason = "console_cancel";
                break;
            }
            if (console_session() != session || !unit_magnification(mag)
                || !accessibility_inactive() || !magnifier_absent(session)) {
                stop_reason = "session_or_accessibility_changed";
                break;
            }
            if (!all_outputs_sdr()) {
                stop_reason = "sdr_no_longer_confirmed";
                break;
            }
            const auto current = read_matrix(mag);
            if (!current || !lab::matches(*current, lab::desaturate)) {
                stop_reason = "matrix_changed_or_unavailable";
                break;
            }
            const auto now = GetTickCount64();
            if (now < deadline) {
                Sleep(static_cast<DWORD>(std::min<ULONGLONG>(deadline - now, 75)));
            }
        }
    }

    const bool same_context = console_session() == session;
    const auto before_restore = same_context ? read_matrix(mag) : std::nullopt;
    auto final = before_restore;
    const char* restore_status = "unknown";
    const char* restore_api = "not_called";
    int exit_code = 4;
    switch (lab::restoration(same_context, before_restore, *baseline, lab::desaturate)) {
    case lab::Restore::write_baseline:
        restore_api = write_matrix(mag, *baseline) ? "ok" : "failed";
        final = read_matrix(mag);
        if (final && lab::matches(*final, *baseline)) {
            restore_status = "verified";
            exit_code = verified_apply ? 0 : 3;
        } else {
            restore_status = "restore_readback_mismatch_or_unavailable";
        }
        break;
    case lab::Restore::already_baseline:
        restore_status = "already_baseline";
        exit_code = verified_apply ? 0 : 3;
        break;
    case lab::Restore::leave_foreign:
        restore_status = "skipped_foreign_matrix";
        break;
    case lab::Restore::unknown:
        restore_status = "skipped_context_or_readback_unavailable";
        break;
    }

    // Let a console-close handler return only once restoration has been attempted.
    // Emit evidence afterwards so a slow output pipe cannot delay the baseline write.
    SetEvent(cleanup_finished);
    print_matrix("baseline", baseline);
    print_matrix("apply_readback", applied);
    print_matrix("pre_restore", before_restore);
    print_matrix("final", final);
    std::cout << "result=" << (exit_code == 0 ? "completed" : "incomplete")
              << " stop=" << stop_reason << " restore=" << restore_status
              << " restore_api=" << restore_api << std::endl;
    return exit_code;
}

}  // namespace

int main(int argc, char** argv) {
    if (argc == 1 || (argc == 2 && std::string_view(argv[1]) == "--help")) {
        std::cout << "redlight-matrix-lab status\n"
                  << "redlight-matrix-lab probe --desktop-wide --accessibility-off <250..5000-ms>\n";
        return 0;
    }
    const bool read_only = argc == 2 && std::string_view(argv[1]) == "status";
    int hold_ms = 0;
    if (!read_only) {
        if (argc != 5 || std::string_view(argv[1]) != "probe"
            || std::string_view(argv[2]) != "--desktop-wide"
            || std::string_view(argv[3]) != "--accessibility-off") {
            return refuse("invalid_usage");
        }
        const std::string_view duration = argv[4];
        const auto end = duration.data() + duration.size();
        const auto parsed = std::from_chars(duration.data(), end, hold_ms);
        if (parsed.ec != std::errc{} || parsed.ptr != end || hold_ms < 250 || hold_ms > 5000) {
            return refuse("invalid_hold_ms");
        }
    }
    if (!native_architecture()) {
        return refuse("native_x64_or_arm64_required");
    }
    const auto session = console_session();
    if (!session) {
        return refuse("active_local_default_desktop_required");
    }
    Magnification mag;
    if (!mag.start()) {
        return refuse("mag_initialize_failed");
    }
    return read_only ? status(mag, *session) : probe(mag, *session, hold_ms);
}
