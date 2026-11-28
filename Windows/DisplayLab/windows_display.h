#pragma once

#include "calibration_metadata.h"
#include "ramp_probe.h"

#include <windows.h>
#include <iosfwd>
#include <memory>
#include <string>
#include <vector>

namespace display_lab {

struct ProfileAssociation {
    const char* status = "gdiSourceUnavailable";
    std::optional<DWORD> windows_status;
    std::optional<std::uint64_t> file_size;
    std::optional<IccHeader> icc_header;
};

struct Display {
    LUID source_adapter{};
    UINT32 source_id{};
    LUID target_adapter{};
    UINT32 target_id{};
    std::wstring source_name;
    std::wstring target_path;
    std::wstring friendly_name;
    std::wstring adapter_path;
    std::wstring adapter_name;
    std::string driver_version;
    std::optional<UINT> output_index;
    std::optional<bool> dxgi_attached;
    std::optional<int> dxgi_rotation;
    std::optional<RECT> dxgi_bounds;
    std::optional<int> color_space;
    std::optional<UINT> dxgi_bits_per_color;
    std::optional<float> min_luminance;
    std::optional<float> max_luminance;
    std::optional<float> full_frame_luminance;
    std::optional<Chromaticity> red_primary;
    std::optional<Chromaticity> green_primary;
    std::optional<Chromaticity> blue_primary;
    std::optional<Chromaticity> white_point;
    ProfileAssociation profile;
    std::optional<DISPLAYCONFIG_SOURCE_MODE> source_mode;
    std::optional<DISPLAYCONFIG_TARGET_MODE> target_mode;
    DISPLAYCONFIG_RATIONAL refresh_rate{};
    int rotation{};
    int scaling{};
    int output_technology{};
    int scanline_ordering{};
    UINT32 connector_instance{};
    bool target_available{};
    std::optional<UINT16> edid_manufacturer_id;
    std::optional<UINT16> edid_product_code;
    LONG source_name_status{};
    LONG target_name_status{};
    LONG advanced_color_status{};
    std::optional<bool> advanced_color_active;
    std::optional<bool> advanced_color_supported;
    std::optional<bool> hdr_supported;
    std::optional<int> active_color_mode;
    std::size_t clone_count{};
};

struct Inventory {
    std::vector<Display> displays;
    std::vector<std::pair<std::string, HRESULT>> dxgi_errors;
    bool remote_session{};
};

Inventory enumerate_displays(bool with_dxgi);
std::ostream& inventory_json(std::ostream& out, const Inventory& inventory);
std::string json_string(const std::string& value);
std::string json_string(const std::wstring& value);
const char* json_bool(bool value) noexcept;
std::string luid_string(LUID luid);
std::wstring display_key(const Display& display);
bool match_name(const std::wstring& first, const std::wstring& second) noexcept;
bool same_source(const Display& first, const Display& second) noexcept;
bool is_physical_connector(const Display& display) noexcept;
bool is_confirmed_sdr(const Display& display) noexcept;
bool no_hardware_ramp(const Display& display, bool remote_session) noexcept;
std::unique_ptr<RampEndpoint> open_ramp_endpoint(const Inventory& inventory, const Display& display);

}
