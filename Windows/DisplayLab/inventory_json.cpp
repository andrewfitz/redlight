#include "windows_display.h"

#include <cmath>
#include <ostream>

namespace display_lab {
namespace {

template<class Number>
void optional_number(std::ostream& out, const std::optional<Number>& value) {
    if (value) out << +*value;
    else out << "null";
}

void optional_float(std::ostream& out, const std::optional<float>& value) {
    if (value && std::isfinite(*value)) out << *value;
    else out << "null";
}

void optional_bool(std::ostream& out, const std::optional<bool>& value) {
    out << (value ? json_bool(*value) : "null");
}

void nullable_string(std::ostream& out, const auto& value) {
    out << (value.empty() ? "null" : json_string(value));
}

void optional_xy(std::ostream& out, const std::optional<Chromaticity>& value) {
    if (value) out << "{\"x\":" << value->x << ",\"y\":" << value->y << '}';
    else out << "null";
}

void profile_json(std::ostream& out, const ProfileAssociation& profile) {
    out << "{\"scope\":\"gdiSource\",\"status\":\"" << profile.status << "\",\"win32Status\":";
    optional_number(out, profile.windows_status);
    out << ",\"fileBytes\":";
    optional_number(out, profile.file_size);
    out << ",\"iccHeader\":";
    if (const auto& header = profile.icc_header) {
        out << "{\"version\":\"" << header->version_major << '.' << header->version_minor << '.'
            << header->version_bugfix << "\",\"deviceClass\":" << json_string(header->device_class)
            << ",\"dataColorSpace\":" << json_string(header->data_color_space)
            << ",\"connectionSpace\":" << json_string(header->connection_space)
            << ",\"profileId\":" << (header->profile_id ? json_string(*header->profile_id) : "null")
            << '}';
    } else {
        out << "null";
    }
    out << '}';
}

const char* color_mode(const Display& display) {
    if (!display.active_color_mode) return "unknown";
    switch (*display.active_color_mode) {
    case DISPLAYCONFIG_ADVANCED_COLOR_MODE_SDR: return "sdr";
    case DISPLAYCONFIG_ADVANCED_COLOR_MODE_WCG: return "wideColorGamut";
    case DISPLAYCONFIG_ADVANCED_COLOR_MODE_HDR: return "hdr";
    default: return "unknown";
    }
}

const char* ramp_capability(const Display& display, bool remote_session) {
    if (no_hardware_ramp(display, remote_session)) return "noHardwareRamp";
    if (display.source_name.empty() || display.target_path.empty() || !display.target_available || !display.source_mode ||
        !is_physical_connector(display) || !is_confirmed_sdr(display)) return "unavailableByDefault";
    return "unverified";
}

const char* architecture(USHORT machine) {
    switch (machine) {
    case IMAGE_FILE_MACHINE_I386: return "x86";
    case IMAGE_FILE_MACHINE_AMD64: return "x64";
    case IMAGE_FILE_MACHINE_ARM64: return "arm64";
    default: return "unknown";
    }
}

const char* compiled_architecture() {
#if defined(_M_ARM64EC) || defined(__arm64ec__)
    return "arm64ec";
#elif defined(_M_ARM64) || defined(__aarch64__)
    return "arm64";
#elif defined(_M_X64) || defined(__x86_64__)
    return "x64";
#elif defined(_M_IX86) || defined(__i386__)
    return "x86";
#else
    return "unknown";
#endif
}

void system_json(std::ostream& out) {
    auto version = OSVERSIONINFOW{};
    version.dwOSVersionInfoSize = sizeof(version);
    using GetVersion = LONG (WINAPI*)(OSVERSIONINFOW*);
    const auto module = GetModuleHandleW(L"ntdll.dll");
    const auto rtl_get_version = module
        ? reinterpret_cast<GetVersion>(GetProcAddress(module, "RtlGetVersion")) : nullptr;
    USHORT process_machine = IMAGE_FILE_MACHINE_UNKNOWN;
    USHORT native_machine = IMAGE_FILE_MACHINE_UNKNOWN;
    const bool machine_query_ok = IsWow64Process2(GetCurrentProcess(), &process_machine, &native_machine) != FALSE;
    out << "\"system\":{\"osVersion\":";
    if (rtl_get_version && rtl_get_version(&version) == 0) {
        out << "{\"major\":" << version.dwMajorVersion << ",\"minor\":" << version.dwMinorVersion
            << ",\"build\":" << version.dwBuildNumber << '}';
    } else {
        out << "null";
    }
    // Prism can return UNKNOWN for x64 on ARM64. The compiler target identifies the process ISA.
    out << ",\"nativeArchitecture\":\"" << architecture(machine_query_ok ? native_machine : IMAGE_FILE_MACHINE_UNKNOWN)
        << "\",\"processArchitecture\":" << json_string(compiled_architecture());
    out << ",\"wow64ProcessMachine\":";
    optional_number(out, machine_query_ok ? std::optional{process_machine} : std::nullopt);
    out << ",\"wow64NativeMachine\":";
    optional_number(out, machine_query_ok ? std::optional{native_machine} : std::nullopt);
    out << '}';
}

void dxgi_json(std::ostream& out, const Display& display) {
    if (!display.output_index) {
        out << "null";
        return;
    }
    out << "{\"outputIndex\":" << *display.output_index << ",\"attachedToDesktop\":";
    optional_bool(out, display.dxgi_attached);
    out << ",\"rotation\":";
    optional_number(out, display.dxgi_rotation);
    out << ",\"desktopBounds\":";
    if (const auto& bounds = display.dxgi_bounds) {
        out << "{\"left\":" << bounds->left << ",\"top\":" << bounds->top
            << ",\"right\":" << bounds->right << ",\"bottom\":" << bounds->bottom << '}';
    } else {
        out << "null";
    }
    out << ",\"colorSpace\":";
    optional_number(out, display.color_space);
    out << ",\"bitsPerColor\":";
    optional_number(out, display.dxgi_bits_per_color);
    out << ",\"minLuminanceNits\":";
    optional_float(out, display.min_luminance);
    out << ",\"maxLuminanceNits\":";
    optional_float(out, display.max_luminance);
    out << ",\"maxFullFrameLuminanceNits\":";
    optional_float(out, display.full_frame_luminance);
    out << ",\"chromaticity\":{\"red\":";
    optional_xy(out, display.red_primary);
    out << ",\"green\":";
    optional_xy(out, display.green_primary);
    out << ",\"blue\":";
    optional_xy(out, display.blue_primary);
    out << ",\"whitePoint\":";
    optional_xy(out, display.white_point);
    out << "}}";
}

void display_json(std::ostream& out, const Display& display, bool remote_session) {
    out << "{\"key\":" << json_string(display_key(display))
        << ",\"keyScope\":\"" << (display.target_path.empty() ? "session" : "devicePath") << '"'
        << ",\"gdiSource\":";
    nullable_string(out, display.source_name);
    out << ",\"sourceAdapterLuid\":" << json_string(luid_string(display.source_adapter))
        << ",\"sourceId\":" << display.source_id
        << ",\"targetAdapterLuid\":" << json_string(luid_string(display.target_adapter))
        << ",\"targetId\":" << display.target_id
        << ",\"cloneGroup\":" << json_string(luid_string(display.source_adapter) +
            ":" + std::to_string(display.source_id))
        << ",\"cloneCount\":" << display.clone_count
        << ",\"targetAvailable\":" << json_bool(display.target_available)
        << ",\"targetDevicePath\":";
    nullable_string(out, display.target_path);
    out << ",\"friendlyName\":";
    nullable_string(out, display.friendly_name);
    out << ",\"outputTechnology\":" << display.output_technology
        << ",\"connectorInstance\":" << display.connector_instance
        << ",\"edidManufacturerId\":";
    optional_number(out, display.edid_manufacturer_id);
    out << ",\"edidProductCode\":";
    optional_number(out, display.edid_product_code);
    out << ",\"adapterDevicePath\":";
    nullable_string(out, display.adapter_path);
    out << ",\"adapterName\":";
    nullable_string(out, display.adapter_name);
    out << ",\"driverVersion\":";
    nullable_string(out, display.driver_version);
    out << ",\"sourceMode\":";
    if (const auto& mode = display.source_mode) {
        out << "{\"width\":" << mode->width << ",\"height\":" << mode->height
            << ",\"desktopX\":" << mode->position.x << ",\"desktopY\":" << mode->position.y
            << ",\"pixelFormat\":" << mode->pixelFormat << "}";
    } else {
        out << "null";
    }
    out << ",\"targetMode\":";
    if (const auto& mode = display.target_mode) {
        const auto& signal = mode->targetVideoSignalInfo;
        out << "{\"width\":" << signal.activeSize.cx << ",\"height\":" << signal.activeSize.cy
            << ",\"totalWidth\":" << signal.totalSize.cx << ",\"totalHeight\":" << signal.totalSize.cy
            << ",\"pixelRate\":" << signal.pixelRate << "}";
    } else {
        out << "null";
    }
    out << ",\"rotation\":" << display.rotation << ",\"scaling\":" << display.scaling
        << ",\"scanlineOrdering\":" << display.scanline_ordering
        << ",\"refreshRate\":{\"numerator\":" << display.refresh_rate.Numerator
        << ",\"denominator\":" << display.refresh_rate.Denominator << "}"
        << ",\"colorMode\":\"" << color_mode(display) << "\",\"advancedColorActive\":";
    optional_bool(out, display.advanced_color_active);
    out << ",\"advancedColorSupported\":";
    optional_bool(out, display.advanced_color_supported);
    out << ",\"hdrSupported\":";
    optional_bool(out, display.hdr_supported);

    out << ",\"rampCapability\":\"" << ramp_capability(display, remote_session)
        << "\",\"displayConfigStatus\":{\"sourceName\":" << display.source_name_status
        << ",\"targetName\":" << display.target_name_status
        << ",\"advancedColor2\":" << display.advanced_color_status
        << "},\"dxgi\":";
    dxgi_json(out, display);
    out << ",\"profileAssociation\":";
    profile_json(out, display.profile);
    out << '}';
}

}

std::ostream& inventory_json(std::ostream& out, const Inventory& inventory) {
    system_json(out);
    out << ",\"remoteSession\":" << json_bool(inventory.remote_session) << ",\"dxgiErrors\":[";
    bool comma = false;
    for (const auto& [operation, status] : inventory.dxgi_errors) {
        if (comma) out << ',';
        comma = true;
        out << "{\"operation\":" << json_string(operation) << ",\"hresult\":" << status << '}';
    }
    out << "],\"displays\":[";
    comma = false;
    for (const auto& display : inventory.displays) {
        if (comma) out << ',';
        comma = true;
        display_json(out, display, inventory.remote_session);
    }
    return out << ']';
}

}
