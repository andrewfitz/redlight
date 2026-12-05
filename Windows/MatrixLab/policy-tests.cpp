#include "policy.h"

using namespace lab;

constexpr std::array<float, 5> transform(std::array<float, 5> input, const Matrix& matrix) {
    std::array<float, 5> output{};
    for (std::size_t out = 0; out < output.size(); ++out) {
        for (std::size_t in = 0; in < input.size(); ++in) {
            output[out] += input[in] * matrix[in * 5 + out];
        }
    }
    return output;
}

constexpr auto red = transform({1, 0, 0, 1, 1}, desaturate);
constexpr auto white = transform({1, 1, 1, 1, 1}, desaturate);
constexpr auto black = transform({0, 0, 0, 1, 1}, desaturate);
static_assert(red[0] == .625f && red[1] == .125f && red[2] == .125f);
static_assert(white[0] == 1 && white[1] == 1 && white[2] == 1);
static_assert(black[0] == 0 && black[1] == 0 && black[2] == 0);
static_assert(red[3] == 1 && red[4] == 1);
static_assert(restoration(true, desaturate, identity, desaturate) == Restore::write_baseline);
static_assert(restoration(true, identity, identity, desaturate) == Restore::already_baseline);
static_assert(restoration(true, Matrix{}, identity, desaturate) == Restore::leave_foreign);
static_assert(restoration(false, desaturate, identity, desaturate) == Restore::unknown);
static_assert(restoration(true, std::nullopt, identity, desaturate) == Restore::unknown);

static_assert(native_process(Machine::arm64, Machine::unknown, Machine::arm64));
static_assert(native_process(Machine::x64, Machine::unknown, Machine::x64));
static_assert(!native_process(Machine::x64, Machine::unknown, Machine::arm64));
static_assert(!native_process(Machine::x64, Machine::x64, Machine::arm64));
static_assert(!native_process(Machine::unsupported, Machine::unknown, Machine::unsupported));

int main() {}
