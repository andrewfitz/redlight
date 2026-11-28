#pragma once

#include <array>

namespace lab {

struct Rgb {
    unsigned char red;
    unsigned char green;
    unsigned char blue;
};

struct Swatch {
    const char* name;
    Rgb rgb;
};

inline constexpr int columns = 4;
inline constexpr int rows = 3;
inline constexpr std::array<Swatch, columns * rows> swatches{{
    {"black", {0, 0, 0}}, {"gray-8", {8, 8, 8}}, {"gray-16", {16, 16, 16}}, {"gray-32", {32, 32, 32}},
    {"gray-64", {64, 64, 64}}, {"gray-128", {128, 128, 128}}, {"gray-192", {192, 192, 192}},
    {"white", {255, 255, 255}},
    {"red", {255, 0, 0}}, {"green", {0, 255, 0}}, {"blue", {0, 0, 255}}, {"gray-4", {4, 4, 4}},
}};

struct Overlay {
    unsigned char alpha = 0;
    Rgb tint{};
};

constexpr unsigned char blend(unsigned char input, unsigned char tint, unsigned char alpha) {
    return static_cast<unsigned char>(((255 - alpha) * input + alpha * tint + 127) / 255);
}

constexpr Rgb composite(Rgb input, Overlay overlay) {
    return {blend(input.red, overlay.tint.red, overlay.alpha),
            blend(input.green, overlay.tint.green, overlay.alpha),
            blend(input.blue, overlay.tint.blue, overlay.alpha)};
}

}  // namespace lab
