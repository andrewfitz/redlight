#pragma once

#include <array>
#include <optional>

namespace lab {

using Matrix = std::array<float, 25>;

constexpr Matrix identity{
    1, 0, 0, 0, 0,
    0, 1, 0, 0, 0,
    0, 0, 1, 0, 0,
    0, 0, 0, 1, 0,
    0, 0, 0, 0, 1
};

// A 50% mix with grayscale, using binary-exact RGB weights 1/4, 5/8, 1/8.
constexpr Matrix desaturate{
    .625f, .125f, .125f, 0, 0,
    .3125f, .8125f, .3125f, 0, 0,
    .0625f, .0625f, .5625f, 0, 0,
    0, 0, 0, 1, 0,
    0, 0, 0, 0, 1
};

constexpr bool matches(const Matrix& a, const Matrix& b) {
    for (std::size_t i = 0; i < a.size(); ++i) {
        if (a[i] != b[i]) {
            return false;
        }
    }
    return true;
}

enum class Machine { unknown, x64, arm64, unsupported };

constexpr bool native_process(Machine compiled, Machine process, Machine native) {
    return process == Machine::unknown && compiled == native
        && (compiled == Machine::x64 || compiled == Machine::arm64);
}

enum class Restore { write_baseline, already_baseline, leave_foreign, unknown };

constexpr Restore restoration(bool same_context, const std::optional<Matrix>& live,
                              const Matrix& baseline, const Matrix& request) {
    if (!same_context || !live) {
        return Restore::unknown;
    }
    if (matches(*live, baseline)) {
        return Restore::already_baseline;
    }
    return matches(*live, request) ? Restore::write_baseline : Restore::leave_foreign;
}

}  // namespace lab
