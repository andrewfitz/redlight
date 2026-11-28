#include "swatches.h"

#include <iostream>

using lab::blend;

static_assert(blend(100, 255, 0) == 100);
static_assert(blend(100, 255, 255) == 255);
static_assert(blend(0, 0, 191) == 0);
static_assert(blend(255, 0, 191) == 64);
static_assert(blend(0, 109, 179) == 77);
static_assert(blend(255, 109, 179) == 153);
static_assert(blend(255, 0, 179) == 76);
static_assert(blend(4, 0, 191) == 1);
static_assert(blend(128, 255, 128) == 192);

int main() {
    for (int tint = 0; tint <= 255; ++tint) {
        for (int alpha = 0; alpha <= 255; ++alpha) {
            for (int input = 0; input <= 255; ++input) {
                const auto output = blend(input, tint, alpha);
                if (output != blend(tint, input, 255 - alpha)
                    || (input > 0 && output < blend(input - 1, tint, alpha))) {
                    std::cerr << "Blend invariant failed at " << input << ',' << tint << ',' << alpha << '\n';
                    return 1;
                }
            }
        }
    }
}
