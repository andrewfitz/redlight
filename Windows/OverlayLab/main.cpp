#include "swatches.h"

#include <charconv>
#include <cstring>
#include <fstream>
#include <iostream>
#include <string_view>

#ifdef _WIN32
int run_windows(std::string_view mode, const char* display, int seconds, lab::Overlay overlay,
                bool exclude_capture, bool desktop);
#endif

namespace {

int parse(const char* text, int min, int max) {
    int value = 0;
    const auto end = text + std::strlen(text);
    const auto result = std::from_chars(text, end, value);
    return result.ec == std::errc{} && result.ptr == end && value >= min && value <= max ? value : -1;
}

bool read_overlay(char** args, lab::Overlay& overlay, int minimum_alpha) {
    const auto alpha = parse(args[0], minimum_alpha, 255);
    const auto red = parse(args[1], 0, 255);
    const auto green = parse(args[2], 0, 255);
    const auto blue = parse(args[3], 0, 255);
    if (alpha < 0 || red < 0 || green < 0 || blue < 0) {
        return false;
    }
    overlay = {static_cast<unsigned char>(alpha),
               {static_cast<unsigned char>(red), static_cast<unsigned char>(green),
                static_cast<unsigned char>(blue)}};
    return true;
}

void print_rgb(lab::Rgb rgb) {
    std::cout << static_cast<int>(rgb.red) << ',' << static_cast<int>(rgb.green) << ','
              << static_cast<int>(rgb.blue);
}

using Ramp = std::array<unsigned char, 3 * 256 * 2>;

bool read_ramp(const char* file, Ramp& ramp) {
    std::ifstream stream(file, std::ios::binary);
    stream.read(reinterpret_cast<char*>(ramp.data()), ramp.size());
    return stream && stream.peek() == std::char_traits<char>::eof() && !stream.bad();
}

int sample_ramp(const Ramp* ramp, int channel, unsigned char index) {
    if (!ramp) {
        return 257 * index;
    }
    const auto position = 2 * (256 * channel + index);
    return (*ramp)[position] | ((*ramp)[position + 1] << 8);
}

void predict(lab::Overlay overlay, const Ramp* ramp) {
    std::cout << "swatch,row,column,input_r,input_g,input_b,modeled_r,modeled_g,modeled_b,modeled_lut_r16,modeled_lut_g16,modeled_lut_b16\n";
    for (std::size_t index = 0; index < lab::swatches.size(); ++index) {
        const auto& patch = lab::swatches[index];
        std::cout << patch.name << ',' << index / lab::columns << ',' << index % lab::columns << ',';
        print_rgb(patch.rgb);
        std::cout << ',';
        const auto composed = lab::composite(patch.rgb, overlay);
        print_rgb(composed);
        std::cout << ',' << sample_ramp(ramp, 0, composed.red)
                  << ',' << sample_ramp(ramp, 1, composed.green)
                  << ',' << sample_ramp(ramp, 2, composed.blue) << '\n';
    }
}

void usage() {
    std::cout << R"(Usage
  redlight-overlay-lab predict <alpha> <red> <green> <blue> [lut.ramp]
Windows only
  redlight-overlay-lab list
  redlight-overlay-lab swatches <GDI-name> <seconds>
  redlight-overlay-lab overlay-only <GDI-name> <seconds> <alpha> <red> <green> <blue> <include|exclude> [--desktop]
  redlight-overlay-lab hybrid <GDI-name> <seconds> <alpha> <red> <green> <blue> <include|exclude> [--desktop]

Seconds 1–60. Visible alpha 1–255. RGB 0–255.
Hybrid requires a separate, bounded DisplayLab run on the same output.
Use Ctrl+Shift+F10 or Ctrl+C to quit early.
)";
}

}  // namespace

int main(int argc, char** argv) {
    const std::string_view mode = argc > 1 ? argv[1] : "--help";
    if (argc <= 2 && (mode == "--help" || mode == "-h")) {
        usage();
        return 0;
    }

    lab::Overlay overlay{};
    if (mode == "predict" && (argc == 6 || argc == 7) && read_overlay(argv + 2, overlay, 0)) {
        Ramp ramp{};
        if (argc == 7 && !read_ramp(argv[6], ramp)) {
            std::cerr << "Expected a 1536-byte little-endian RGB LUT fixture.\n";
            return 2;
        }
        predict(overlay, argc == 7 ? &ramp : nullptr);
        return std::cout ? 0 : 1;
    }
#ifdef _WIN32
    if (mode == "list" && argc == 2) {
        return run_windows(mode, nullptr, 0, overlay, false, false);
    }
    if (argc >= 4) {
        const int seconds = parse(argv[3], 1, 60);
        if (seconds > 0 && mode == "swatches" && argc == 4) {
            return run_windows(mode, argv[2], seconds, overlay, false, false);
        }
        if (seconds > 0 && (mode == "overlay-only" || mode == "hybrid") && (argc == 9 || (argc == 10 && std::string_view(argv[9]) == "--desktop"))
            && read_overlay(argv + 4, overlay, 1)) {
            const std::string_view capture = argv[8];
            if (capture == "include" || capture == "exclude") {
                return run_windows(mode, argv[2], seconds, overlay, capture == "exclude", argc == 10);
            }
        }
    }
#endif
    usage();
    return 2;
}
