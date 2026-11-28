#include "calibration_metadata.h"

#include <algorithm>
#include <cmath>
#include <string_view>

namespace display_lab {

std::optional<Chromaticity> validated_xy(float x, float y) noexcept {
    // Permit float rounding at spectral-triangle edges, such as BT.2020 red.
    if (!std::isfinite(x) || !std::isfinite(y) || x < 0 || x > 1 || y <= 0 || y > 1 ||
        static_cast<double>(x) + y > 1.0 + 1e-7) {
        return std::nullopt;
    }
    return Chromaticity{x, y};
}

std::optional<IccHeader> parse_icc_header(std::span<const std::uint8_t> header,
                                          std::uint64_t file_size) {
    constexpr std::size_t header_size = 128;
    constexpr std::size_t tag_count_size = 4;
    if (header.size() < header_size || file_size < header_size + tag_count_size) {
        return std::nullopt;
    }
    constexpr std::string_view signature = "acsp";
    if (!std::equal(signature.begin(), signature.end(), header.begin() + 36)) {
        return std::nullopt;
    }
    std::uint32_t declared_size = 0;
    for (std::size_t index = 0; index < 4; ++index) {
        declared_size = (declared_size << 8) | header[index];
    }
    if (declared_size != file_size || (header[8] != 2 && header[8] != 4)) {
        return std::nullopt;
    }
    const auto fourcc = [&header](std::size_t offset) {
        std::string value;
        for (const auto byte : header.subspan(offset, 4)) {
            if (byte < 0x20 || byte > 0x7e) return std::string{};
            value += static_cast<char>(byte);
        }
        return value;
    };
    IccHeader result{header[8], static_cast<unsigned>(header[9] >> 4),
        static_cast<unsigned>(header[9] & 0xf), fourcc(12), fourcc(16), fourcc(20), std::nullopt};
    if (result.device_class.empty() || result.data_color_space.empty() || result.connection_space.empty()) {
        return std::nullopt;
    }
    // ICC v2 reserves these bytes. An all-zero v4 identifier is unset.
    const auto id = header.subspan(84, 16);
    if (result.version_major == 4 && std::any_of(id.begin(), id.end(), [](auto byte) { return byte != 0; })) {
        constexpr char hex[] = "0123456789abcdef";
        std::string encoded;
        encoded.reserve(32);
        for (const auto byte : id) {
            encoded += hex[byte >> 4];
            encoded += hex[byte & 0xf];
        }
        result.profile_id = encoded;
    }
    return result;
}

}
