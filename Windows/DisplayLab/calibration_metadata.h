#pragma once

#include <array>
#include <cstdint>
#include <optional>
#include <span>
#include <string>

namespace display_lab {

struct Chromaticity {
    float x;
    float y;
};

std::optional<Chromaticity> validated_xy(float x, float y) noexcept;

struct IccHeader {
    unsigned version_major;
    unsigned version_minor;
    unsigned version_bugfix;
    std::string device_class;
    std::string data_color_space;
    std::string connection_space;
    std::optional<std::string> profile_id;
};

std::optional<IccHeader> parse_icc_header(std::span<const std::uint8_t> header,
                                          std::uint64_t file_size);

}
