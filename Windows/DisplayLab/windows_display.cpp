#include "windows_display.h"

#include <dxgi1_6.h>
#include <sdkddkver.h>

#include <algorithm>
#include <atomic>
#include <iomanip>
#include <sstream>
#include <system_error>
#include <tuple>

namespace display_lab {
namespace {

bool same_luid(LUID first, LUID second) noexcept {
    return first.HighPart == second.HighPart && first.LowPart == second.LowPart;
}

template<class Info>
Info device_info(DISPLAYCONFIG_DEVICE_INFO_TYPE type, LUID adapter, UINT32 id) {
    Info result{};
    result.header.type = type;
    result.header.size = sizeof(result);
    result.header.adapterId = adapter;
    result.header.id = id;
    return result;
}

template<class Interface>
struct ComHandle {
    Interface* ptr = nullptr;
    ComHandle() = default;
    ComHandle(const ComHandle&) = delete;
    ComHandle& operator=(const ComHandle&) = delete;
    ~ComHandle() { if (ptr) ptr->Release(); }
    Interface* operator->() const { return ptr; }
};

std::string driver_version(IDXGIAdapter1& adapter) {
    LARGE_INTEGER version{};
    if (FAILED(adapter.CheckInterfaceSupport(__uuidof(IDXGIDevice), &version))) {
        return {};
    }
    std::ostringstream out;
    const auto number = static_cast<std::uint64_t>(version.QuadPart);
    out << ((number >> 48) & 0xffff) << '.' << ((number >> 32) & 0xffff)
        << '.' << ((number >> 16) & 0xffff) << '.' << (number & 0xffff);
    return out.str();
}

void enrich_dxgi(Inventory& inventory) {
    auto& errors = inventory.dxgi_errors;
    auto& displays = inventory.displays;
    ComHandle<IDXGIFactory1> factory;
    const auto factory_status = CreateDXGIFactory1(IID_PPV_ARGS(&factory.ptr));
    if (FAILED(factory_status)) {
        errors.emplace_back("CreateDXGIFactory1", factory_status);
        return;
    }
    for (UINT adapter_index = 0;; ++adapter_index) {
        ComHandle<IDXGIAdapter1> adapter;
        const auto adapter_status = factory->EnumAdapters1(adapter_index, &adapter.ptr);
        if (adapter_status == DXGI_ERROR_NOT_FOUND) break;
        if (FAILED(adapter_status)) {
            errors.emplace_back("EnumAdapters1", adapter_status);
            break;
        }
        DXGI_ADAPTER_DESC1 adapter_desc{};
        const auto desc_status = adapter->GetDesc1(&adapter_desc);
        if (FAILED(desc_status)) {
            errors.emplace_back("IDXGIAdapter1::GetDesc1", desc_status);
            continue;
        }
        const auto version = driver_version(*adapter.ptr);
        for (auto& display : displays) {
            if (same_luid(display.target_adapter, adapter_desc.AdapterLuid)) {
                display.adapter_name = adapter_desc.Description;
                display.driver_version = version;
            }
        }
        for (UINT output_index = 0;; ++output_index) {
            ComHandle<IDXGIOutput> output;
            const auto output_status = adapter->EnumOutputs(output_index, &output.ptr);
            if (output_status == DXGI_ERROR_NOT_FOUND) break;
            if (FAILED(output_status)) {
                errors.emplace_back("EnumOutputs", output_status);
                break;
            }
            DXGI_OUTPUT_DESC output_desc{};
            const auto output_desc_status = output->GetDesc(&output_desc);
            if (FAILED(output_desc_status)) {
                errors.emplace_back("IDXGIOutput::GetDesc", output_desc_status);
                continue;
            }
            ComHandle<IDXGIOutput6> output6;
            DXGI_OUTPUT_DESC1 desc{};
            const auto output6_status = output->QueryInterface(IID_PPV_ARGS(&output6.ptr));
            const auto desc1_status = SUCCEEDED(output6_status) ? output6->GetDesc1(&desc) : output6_status;
            if (FAILED(desc1_status)) {
                errors.emplace_back(SUCCEEDED(output6_status) ? "IDXGIOutput6::GetDesc1" :
                    "IDXGIOutput::QueryInterface(IDXGIOutput6)", desc1_status);
            }
            for (auto& display : displays) {
                // A DXGI output is keyed by its desktop source. With clones these
                // values cannot be attributed to an individual physical target.
                if (display.clone_count != 1 ||
                    !same_luid(display.source_adapter, adapter_desc.AdapterLuid) ||
                    !match_name(display.source_name, output_desc.DeviceName)) continue;
                display.output_index = output_index;
                display.dxgi_attached = output_desc.AttachedToDesktop != FALSE;
                display.dxgi_rotation = output_desc.Rotation;
                display.dxgi_bounds = output_desc.DesktopCoordinates;
                if (SUCCEEDED(desc1_status)) {
                    display.color_space = desc.ColorSpace;
                    display.dxgi_bits_per_color = desc.BitsPerColor;
                    display.min_luminance = desc.MinLuminance;
                    display.max_luminance = desc.MaxLuminance;
                    display.full_frame_luminance = desc.MaxFullFrameLuminance;
                    display.red_primary = validated_xy(desc.RedPrimary[0], desc.RedPrimary[1]);
                    display.green_primary = validated_xy(desc.GreenPrimary[0], desc.GreenPrimary[1]);
                    display.blue_primary = validated_xy(desc.BluePrimary[0], desc.BluePrimary[1]);
                    display.white_point = validated_xy(desc.WhitePoint[0], desc.WhitePoint[1]);
                }
            }
        }
    }
    if (!factory->IsCurrent()) {
        errors.emplace_back("IDXGIFactory1::IsCurrent", DXGI_ERROR_ACCESS_LOST);
    }
}

Display describe_path(const DISPLAYCONFIG_PATH_INFO& path,
    const std::vector<DISPLAYCONFIG_MODE_INFO>& modes) {
    Display display;
    const auto& source = path.sourceInfo;
    const auto& target = path.targetInfo;
    display.source_adapter = source.adapterId;
    display.source_id = source.id;
    display.target_adapter = target.adapterId;
    display.target_id = target.id;
    display.refresh_rate = target.refreshRate;
    display.output_technology = target.outputTechnology;
    display.rotation = target.rotation;
    display.scaling = target.scaling;
    display.scanline_ordering = target.scanLineOrdering;
    display.target_available = target.targetAvailable != FALSE;
    const bool virtual_mode = (path.flags & DISPLAYCONFIG_PATH_SUPPORT_VIRTUAL_MODE) != 0;
    const UINT32 source_mode_index = virtual_mode ? source.sourceModeInfoIdx : source.modeInfoIdx;
    const UINT32 target_mode_index = virtual_mode ? target.targetModeInfoIdx : target.modeInfoIdx;
    if (source_mode_index < modes.size() &&
        modes[source_mode_index].infoType == DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE &&
        same_luid(modes[source_mode_index].adapterId, source.adapterId) &&
        modes[source_mode_index].id == source.id) {
        display.source_mode = modes[source_mode_index].sourceMode;
    }
    if (target_mode_index < modes.size() &&
        modes[target_mode_index].infoType == DISPLAYCONFIG_MODE_INFO_TYPE_TARGET &&
        same_luid(modes[target_mode_index].adapterId, target.adapterId) &&
        modes[target_mode_index].id == target.id) {
        display.target_mode = modes[target_mode_index].targetMode;
    }

    auto source_name = device_info<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(
        DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, source.adapterId, source.id);
    display.source_name_status = DisplayConfigGetDeviceInfo(&source_name.header);
    if (display.source_name_status == ERROR_SUCCESS) {
        display.source_name = source_name.viewGdiDeviceName;
    }

    auto name = device_info<DISPLAYCONFIG_TARGET_DEVICE_NAME>(
        DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, target.adapterId, target.id);
    display.target_name_status = DisplayConfigGetDeviceInfo(&name.header);
    if (display.target_name_status == ERROR_SUCCESS) {
        display.target_path = name.monitorDevicePath;
        display.friendly_name = name.monitorFriendlyDeviceName;
        display.connector_instance = name.connectorInstance;
        if (name.flags.edidIdsValid) {
            display.edid_manufacturer_id = name.edidManufactureId;
            display.edid_product_code = name.edidProductCodeId;
        }
    }

    auto adapter_name = device_info<DISPLAYCONFIG_ADAPTER_NAME>(
        DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME, target.adapterId, 0);
    if (DisplayConfigGetDeviceInfo(&adapter_name.header) == ERROR_SUCCESS) {
        display.adapter_path = adapter_name.adapterDevicePath;
    }

    auto color = device_info<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2>(
        DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2, target.adapterId, target.id);
    display.advanced_color_status = DisplayConfigGetDeviceInfo(&color.header);
    if (display.advanced_color_status == ERROR_SUCCESS) {
        display.advanced_color_active = color.advancedColorActive != 0;
        display.advanced_color_supported = color.advancedColorSupported != 0;
        display.hdr_supported = color.highDynamicRangeSupported != 0;
        display.active_color_mode = color.activeColorMode;
    } else {
        auto legacy = device_info<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>(
            DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO, target.adapterId, target.id);
        if (DisplayConfigGetDeviceInfo(&legacy.header) == ERROR_SUCCESS) {
            display.advanced_color_active = legacy.advancedColorEnabled != 0;
            display.advanced_color_supported = legacy.advancedColorSupported != 0;
            if (!*display.advanced_color_active) {
                display.active_color_mode = DISPLAYCONFIG_ADVANCED_COLOR_MODE_SDR;
            }
        }
    }
    return display;
}

auto source_mode_key(const std::optional<DISPLAYCONFIG_SOURCE_MODE>& mode) {
    using Key = std::tuple<UINT32, UINT32, DISPLAYCONFIG_PIXELFORMAT, LONG, LONG>;
    return mode ? std::optional<Key>{{mode->width, mode->height,
        mode->pixelFormat, mode->position.x, mode->position.y}} : std::nullopt;
}

auto target_mode_key(const std::optional<DISPLAYCONFIG_TARGET_MODE>& mode) {
    using Key = std::tuple<UINT64, UINT32, UINT32, UINT32, UINT32, UINT32, UINT32, UINT32, UINT32>;
    if (!mode) return std::optional<Key>{};
    const auto& signal = mode->targetVideoSignalInfo;
    return std::optional<Key>{{signal.pixelRate, signal.activeSize.cx, signal.activeSize.cy,
        signal.totalSize.cx, signal.totalSize.cy, signal.hSyncFreq.Numerator,
        signal.hSyncFreq.Denominator, signal.vSyncFreq.Numerator, signal.vSyncFreq.Denominator}};
}

bool same_path(const Display& first, const Display& second) {
    return same_source(first, second) && same_luid(first.target_adapter, second.target_adapter) &&
        first.target_id == second.target_id && match_name(first.target_path, second.target_path) &&
        match_name(first.source_name, second.source_name) &&
        match_name(first.adapter_path, second.adapter_path) &&
        first.connector_instance == second.connector_instance &&
        first.output_technology == second.output_technology &&
        first.target_available == second.target_available &&
        first.edid_manufacturer_id == second.edid_manufacturer_id &&
        first.edid_product_code == second.edid_product_code &&
        first.active_color_mode == second.active_color_mode &&
        first.advanced_color_active == second.advanced_color_active &&
        first.refresh_rate.Numerator == second.refresh_rate.Numerator &&
        first.refresh_rate.Denominator == second.refresh_rate.Denominator &&
        first.rotation == second.rotation && first.scaling == second.scaling &&
        first.scanline_ordering == second.scanline_ordering &&
        source_mode_key(first.source_mode) == source_mode_key(second.source_mode) &&
        target_mode_key(first.target_mode) == target_mode_key(second.target_mode);
}

std::system_error win32_error(DWORD code, const char* operation) {
    return std::system_error(static_cast<int>(code), std::system_category(), operation);
}

bool in_console_session() noexcept {
    DWORD session_id = 0;
    return ProcessIdToSessionId(GetCurrentProcessId(), &session_id) &&
        session_id == WTSGetActiveConsoleSessionId() && GetSystemMetrics(SM_REMOTESESSION) == 0;
}

bool on_default_input_desktop() noexcept {
    if (!in_console_session()) return false;
    BOOL thread_desktop_receives_input = FALSE;
    const auto thread_desktop = GetThreadDesktop(GetCurrentThreadId());
    if (!thread_desktop || !GetUserObjectInformationW(thread_desktop, UOI_IO,
            &thread_desktop_receives_input, sizeof(thread_desktop_receives_input), nullptr) ||
        !thread_desktop_receives_input) return false;
    const auto desktop = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    if (!desktop) return false;
    wchar_t name[32]{};
    const auto read = GetUserObjectInformationW(desktop, UOI_NAME, name, sizeof(name), nullptr);
    CloseDesktop(desktop);
    return read && CompareStringOrdinal(name, -1, L"Default", -1, TRUE) == CSTR_EQUAL;
}

using DeviceContext = std::unique_ptr<std::remove_pointer_t<HDC>, decltype(&DeleteDC)>;

DeviceContext source_dc(const std::wstring& source) {
    DeviceContext dc{CreateDCW(source.c_str(), nullptr, nullptr, nullptr), DeleteDC};
    if (!dc) throw win32_error(GetLastError(), "CreateDCW");
    return dc;
}

struct Profile {
    std::wstring path;
    DWORD modified_low{};
    DWORD modified_high{};
    DWORD size_low{};
    DWORD size_high{};
    bool operator==(const Profile&) const = default;
};

std::wstring profile_path(HDC dc) {
    std::wstring path;
    DWORD size = MAX_PATH;
    path.resize(size);
    if (!GetICMProfileW(dc, &size, path.data())) {
        const auto first_error = GetLastError();
        if (first_error != ERROR_INSUFFICIENT_BUFFER || size <= path.size()) {
            throw win32_error(first_error, "GetICMProfileW");
        }
        path.resize(size);
        if (!GetICMProfileW(dc, &size, path.data())) {
            throw win32_error(GetLastError(), "GetICMProfileW");
        }
    }
    const auto terminator = path.find(L'\0');
    if (terminator == 0 || terminator == std::wstring::npos) {
        throw win32_error(ERROR_INVALID_DATA, "GetICMProfileW (invalid path)");
    }
    path.resize(terminator);
    return path;
}

Profile current_profile(HDC dc) {
    Profile profile;
    profile.path = profile_path(dc);
    WIN32_FILE_ATTRIBUTE_DATA attributes{};
    if (!GetFileAttributesExW(profile.path.c_str(), GetFileExInfoStandard, &attributes)) {
        throw win32_error(GetLastError(), "GetFileAttributesExW (ICC profile)");
    }
    profile.modified_low = attributes.ftLastWriteTime.dwLowDateTime;
    profile.modified_high = attributes.ftLastWriteTime.dwHighDateTime;
    profile.size_low = attributes.nFileSizeLow;
    profile.size_high = attributes.nFileSizeHigh;
    return profile;
}

ProfileAssociation describe_profile(const std::wstring& source) {
    ProfileAssociation result;
    if (source.empty()) return result;
    std::wstring path;
    try {
        const auto dc = source_dc(source);
        path = profile_path(dc.get());
    } catch (const std::system_error& error) {
        result.status = "associationUnavailable";
        result.windows_status = static_cast<DWORD>(error.code().value());
        return result;
    }

    const auto raw = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE |
        FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (raw == INVALID_HANDLE_VALUE) {
        result.status = "fileUnavailable";
        result.windows_status = GetLastError();
        return result;
    }
    const std::unique_ptr<std::remove_pointer_t<HANDLE>, decltype(&CloseHandle)> file{raw, CloseHandle};
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file.get(), &size)) {
        result.status = "fileSizeUnavailable";
        result.windows_status = GetLastError();
        return result;
    }
    result.file_size = static_cast<std::uint64_t>(size.QuadPart);
    std::array<std::uint8_t, 128> bytes{};
    DWORD read = 0;
    if (!ReadFile(file.get(), bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr)) {
        result.status = "headerReadFailed";
        result.windows_status = GetLastError();
        return result;
    }
    result.icc_header = parse_icc_header(std::span{bytes}.first(read), *result.file_size);
    result.status = result.icc_header ? "iccHeaderAvailable" : "unrecognizedHeader";
    return result;
}

std::atomic<bool> cancelled = false;
std::atomic<bool> cleanup_complete = true;
constexpr DWORD exit_grace_ms = 3500;

BOOL WINAPI console_handler(DWORD event) {
    switch (event) {
    case CTRL_C_EVENT:
    case CTRL_BREAK_EVENT:
        cancelled = true;
        return TRUE;
    case CTRL_CLOSE_EVENT:
    case CTRL_LOGOFF_EVENT:
    case CTRL_SHUTDOWN_EVENT:
        cancelled = true;
        for (DWORD elapsed = 0; elapsed < exit_grace_ms && !cleanup_complete; elapsed += 25) {
            Sleep(25);
        }
        return TRUE;
    default:
        return FALSE;
    }
}

class ConsoleCancellation {
public:
    ConsoleCancellation() {
        cancelled = false;
        cleanup_complete = false;
        DWORD console_pid = 0;
        if (!GetConsoleProcessList(&console_pid, 1)) {
            cleanup_complete = true;
            throw win32_error(GetLastError(), "Probe requires an attached console");
        }
        // Clear any inherited ignore-Ctrl+C state for this short-lived process.
        SetConsoleCtrlHandler(nullptr, FALSE);
        if (!SetConsoleCtrlHandler(console_handler, TRUE)) {
            cleanup_complete = true;
            throw win32_error(GetLastError(), "SetConsoleCtrlHandler");
        }
    }
    ~ConsoleCancellation() {
        cleanup_complete = true;
        SetConsoleCtrlHandler(console_handler, FALSE);
    }
    ConsoleCancellation(const ConsoleCancellation&) = delete;
    ConsoleCancellation& operator=(const ConsoleCancellation&) = delete;
};

class ProbeMutex {
public:
    ProbeMutex() {
        // One probe per session even when multiple source names expose a shared LUT.
        mutex_ = CreateMutexW(nullptr, TRUE, L"Local\\RedlightDisplayLabRampProbe");
        const auto status = GetLastError();
        if (!mutex_) throw win32_error(status, "CreateMutexW");
        if (status == ERROR_ALREADY_EXISTS) {
            CloseHandle(mutex_);
            throw win32_error(ERROR_BUSY, "Another display lab ramp probe is active");
        }
    }
    ~ProbeMutex() {
        ReleaseMutex(mutex_);
        CloseHandle(mutex_);
    }
    ProbeMutex(const ProbeMutex&) = delete;
    ProbeMutex& operator=(const ProbeMutex&) = delete;

private:
    HANDLE mutex_{};
};

class WindowsRampEndpoint final : public RampEndpoint {
public:
    WindowsRampEndpoint(const Inventory& inventory, const Display& display)
        : source_(display.source_name), original_(inventory),
          dc_(source_dc(source_)), profile_(current_profile(dc_.get())) {}

    bool same_context() noexcept override {
        try {
            if (!on_default_input_desktop()) return false;
            const auto fresh = enumerate_displays(false);
            if (fresh.remote_session != original_.remote_session ||
                fresh.displays.size() != original_.displays.size() ||
                !std::is_permutation(fresh.displays.begin(), fresh.displays.end(),
                    original_.displays.begin(), same_path)) return false;
            auto dc = source_dc(source_);
            if (current_profile(dc.get()) != profile_) return false;
            dc_ = std::move(dc);
            return true;
        } catch (...) {
            return false;
        }
    }

    std::optional<Ramp> read() noexcept override {
        Ramp ramp{};
        if (!GetDeviceGammaRamp(dc_.get(), ramp.data())) return std::nullopt;
        return ramp;
    }
    bool write(const Ramp& ramp) noexcept override {
        auto writable = ramp;
        return SetDeviceGammaRamp(dc_.get(), writable.data()) != FALSE;
    }
    bool wait(Milliseconds remaining) noexcept override {
        const auto deadline = std::chrono::steady_clock::now() + remaining;
        while (!cancelled) {
            const auto now = std::chrono::steady_clock::now();
            if (now >= deadline) break;
            const auto left = std::chrono::ceil<Milliseconds>(deadline - now);
            Sleep(static_cast<DWORD>(std::min(left, Milliseconds{25}).count()));
        }
        return cancelled;
    }

private:
    ProbeMutex lock_;
    ConsoleCancellation cancellation_;
    std::wstring source_;
    Inventory original_;
    DeviceContext dc_;
    Profile profile_;
};

}

Inventory enumerate_displays(bool with_dxgi) {
    Inventory inventory;
    inventory.remote_session = !in_console_session();
    constexpr UINT32 flags = QDC_ONLY_ACTIVE_PATHS | QDC_VIRTUAL_MODE_AWARE | QDC_VIRTUAL_REFRESH_RATE_AWARE;
    constexpr int retries = 5;
    for (int attempt = 0; attempt < retries; ++attempt) {
        UINT32 path_count = 0;
        UINT32 mode_count = 0;
        const auto size_status = GetDisplayConfigBufferSizes(flags, &path_count, &mode_count);
        if (size_status != ERROR_SUCCESS) {
            throw win32_error(size_status, "GetDisplayConfigBufferSizes");
        }
        if (path_count == 0) return inventory;
        std::vector<DISPLAYCONFIG_PATH_INFO> paths(path_count);
        std::vector<DISPLAYCONFIG_MODE_INFO> modes(mode_count);
        const auto status = QueryDisplayConfig(flags, &path_count, paths.data(),
            &mode_count, modes.data(), nullptr);
        if (status == ERROR_INSUFFICIENT_BUFFER) continue;
        if (status != ERROR_SUCCESS) throw win32_error(status, "QueryDisplayConfig");
        modes.resize(mode_count);
        inventory.displays.reserve(path_count);
        for (UINT32 index = 0; index < path_count; ++index) {
            inventory.displays.push_back(describe_path(paths[index], modes));
        }
        for (auto& display : inventory.displays) {
            display.clone_count = std::count_if(inventory.displays.begin(), inventory.displays.end(),
                [&display](const auto& other) { return same_source(display, other); });
        }
        if (with_dxgi) {
            enrich_dxgi(inventory);
            for (auto& display : inventory.displays) {
                display.profile = describe_profile(display.source_name);
            }
        }
        return inventory;
    }
    throw win32_error(ERROR_RETRY, "Display topology kept changing during QueryDisplayConfig");
}

std::unique_ptr<RampEndpoint> open_ramp_endpoint(const Inventory& inventory, const Display& display) {
    if (!on_default_input_desktop()) {
        throw win32_error(ERROR_ACCESS_DENIED, "Probe requires the active local user's desktop");
    }
    return std::make_unique<WindowsRampEndpoint>(inventory, display);
}

bool match_name(const std::wstring& first, const std::wstring& second) noexcept {
    return CompareStringOrdinal(first.c_str(), -1, second.c_str(), -1, TRUE) == CSTR_EQUAL;
}

bool same_source(const Display& first, const Display& second) noexcept {
    return same_luid(first.source_adapter, second.source_adapter) && first.source_id == second.source_id;
}

bool is_physical_connector(const Display& display) noexcept {
    switch (display.output_technology) {
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HD15:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_SVIDEO:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_COMPOSITE_VIDEO:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_COMPONENT_VIDEO:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DVI:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HDMI:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_LVDS:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_D_JPN:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_SDI:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EXTERNAL:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EXTERNAL:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_SDTVDONGLE:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_USB_TUNNEL:
    case DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL:
        return true;
    default:
        return false;
    }
}

bool is_confirmed_sdr(const Display& display) noexcept {
    return display.active_color_mode == DISPLAYCONFIG_ADVANCED_COLOR_MODE_SDR &&
        display.advanced_color_active == false;
}

bool no_hardware_ramp(const Display& display, bool remote_session) noexcept {
    return remote_session ||
        display.output_technology == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_MIRACAST ||
        display.output_technology == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_WIRED ||
        display.output_technology == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_VIRTUAL;
}

std::string luid_string(LUID luid) {
    std::ostringstream out;
    out << std::hex << std::setfill('0') << std::setw(8) << static_cast<DWORD>(luid.HighPart)
        << ':' << std::setw(8) << luid.LowPart;
    return out.str();
}

std::wstring display_key(const Display& display) {
    if (!display.target_path.empty()) {
        auto key = display.target_path;
        for (auto& ch : key) {
            if (ch >= L'A' && ch <= L'Z') ch += L'a' - L'A';
        }
        return key;
    }
    const auto luid = luid_string(display.target_adapter);
    return L"session:" + std::wstring(luid.begin(), luid.end()) + L":" + std::to_wstring(display.target_id);
}

const char* json_bool(bool value) noexcept { return value ? "true" : "false"; }

std::string json_string(const std::string& value) {
    std::string out = "\"";
    constexpr char hex[] = "0123456789abcdef";
    for (const unsigned char ch : value) {
        if (ch == '"' || ch == '\\') {
            out += '\\';
            out += static_cast<char>(ch);
        } else if (ch < 0x20) {
            out += "\\u00";
            out += hex[ch >> 4];
            out += hex[ch & 0xf];
        } else {
            out += static_cast<char>(ch);
        }
    }
    return out + '"';
}

std::string json_string(const std::wstring& value) {
    if (value.empty()) return "\"\"";
    const auto length = static_cast<int>(value.size());
    const auto bytes = WideCharToMultiByte(CP_UTF8, 0, value.data(), length, nullptr, 0, nullptr, nullptr);
    if (bytes <= 0) return "null";
    std::string utf8(static_cast<std::size_t>(bytes), '\0');
    if (!WideCharToMultiByte(CP_UTF8, 0, value.data(), length, utf8.data(), bytes, nullptr, nullptr)) return "null";
    return json_string(utf8);
}

}
