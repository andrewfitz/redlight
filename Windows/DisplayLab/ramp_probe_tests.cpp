#include "ramp_probe.h"
#include "calibration_metadata.h"

#include <algorithm>
#include <cstdlib>
#include <iostream>
#include <limits>
#include <sstream>

using namespace display_lab;

namespace {

void check(bool condition, const char* message) {
    if (!condition) {
        std::cerr << message << '\n';
        std::exit(1);
    }
}

void check_calibration_metadata() {
    check(validated_xy(0.3127f, 0.329f).has_value(), "Accept a nominal D65 white point");
    check(validated_xy(0.708f, 0.292f).has_value(), "Accept a spectral-edge primary");
    check(!validated_xy(0, 0) && !validated_xy(0.5f, 0) &&
        !validated_xy(-0.2f, 0.3f) && !validated_xy(0.8f, 0.5f),
        "Reject missing and out-of-range chromaticities");
    check(!validated_xy(std::numeric_limits<float>::quiet_NaN(), 0.3f) &&
        !validated_xy(0.3f, std::numeric_limits<float>::infinity()),
        "Reject nonfinite chromaticities");

    std::array<std::uint8_t, 128> header{};
    check(!parse_icc_header(header, 132), "Zeroed ICC header must not imply an association");
    header[3] = 132;
    header[8] = 4;
    header[9] = 0x32;
    std::copy_n("mntrRGB XYZ ", 12, header.begin() + 12);
    std::copy_n("acsp", 4, header.begin() + 36);
    const auto profile = parse_icc_header(header, 132);
    check(profile && profile->version_major == 4 && profile->version_minor == 3 &&
        profile->version_bugfix == 2 && profile->device_class == "mntr" &&
        profile->data_color_space == "RGB " && profile->connection_space == "XYZ " &&
        !profile->profile_id, "Read ICC header while treating a zero profile ID as unset");
    header[84] = 0xab;
    header[99] = 0x09;
    const auto identified = parse_icc_header(header, 132);
    check(identified && identified->profile_id == "ab000000000000000000000000000009",
        "Encode the v4 profile ID");
    header[8] = 2;
    const auto v2 = parse_icc_header(header, 132);
    check(v2 && !v2->profile_id, "Ignore the v2 reserved bytes");
    check(!parse_icc_header(header, 131) && !parse_icc_header(header, 133) &&
        !parse_icc_header(std::span{header}.first(127), 132), "Reject short or inconsistent ICC headers");
    header[12] = 0;
    check(!parse_icc_header(header, 132), "Reject invalid ICC class signatures");
}

Ramp filled(std::uint16_t value) {
    Ramp ramp{};
    ramp.fill(value);
    return ramp;
}

const Ramp baseline = filled(100);
const Ramp requested = filled(200);
const Ramp foreign = filled(300);

struct FakeEndpoint final : RampEndpoint {
    std::optional<Ramp> live = baseline;
    bool reject_write = false;
    bool false_write_return = false;
    bool quantize_write = false;
    bool reject_restore = false;
    bool change_context_before_apply = false;
    bool change_context_on_cleanup = false;
    bool replace_ramp_before_write = false;
    bool cancel_before_write = false;
    bool cancel_during_hold = false;
    bool change_ramp_during_hold = false;
    bool reset_during_hold = false;
    bool lose_readback_during_hold = false;
    int writes = 0;
    int checks = 0;
    int holds = 0;

    bool same_context() noexcept override {
        ++checks;
        if (checks == 1 && replace_ramp_before_write) {
            live = foreign;
        }
        return checks == 1 ? !change_context_before_apply : !change_context_on_cleanup;
    }
    std::optional<Ramp> read() noexcept override { return live; }
    bool write(const Ramp& ramp) noexcept override {
        ++writes;
        if (!(writes == 1 ? reject_write : reject_restore)) {
            live = writes == 1 && quantize_write ? foreign : ramp;
        }
        return writes != 1 || !false_write_return;
    }
    bool wait(Milliseconds duration) noexcept override {
        if (duration == Milliseconds::zero()) {
            return cancel_before_write;
        }
        ++holds;
        if (change_ramp_during_hold) {
            live = foreign;
        }
        if (reset_during_hold) {
            live = baseline;
        }
        if (lose_readback_during_hold) {
            live.reset();
        }
        return cancel_during_hold;
    }
};

}

int main() {
    check_calibration_metadata();
    std::string bytes(1536, '\0');
    bytes[0] = 0x34;
    bytes[1] = 0x12;
    bytes[512] = 0x78;
    bytes[513] = 0x56;
    bytes[1535] = static_cast<char>(0xff);
    std::istringstream fixture(bytes);
    const auto ramp = read_fixture(fixture);
    check(ramp && (*ramp)[0] == 0x1234 && (*ramp)[256] == 0x5678 &&
        (*ramp)[767] == 0xff00, "Fixture layout or byte order");
    std::istringstream short_fixture(bytes.substr(1));
    check(!read_fixture(short_fixture), "Short fixture accepted");
    std::istringstream long_fixture(bytes + '\0');
    check(!read_fixture(long_fixture), "Long fixture accepted");

    const Milliseconds hold{500};
    FakeEndpoint endpoint;
    auto result = probe(endpoint, requested, hold);
    check(result.set_return == true && result.after_write == requested &&
        result.restore == Restore::verified && endpoint.live == baseline &&
        endpoint.writes == 2 && endpoint.holds == 1, "Normal application and cleanup");

    endpoint = {};
    endpoint.reject_write = true;
    result = probe(endpoint, requested, hold);
    check(result.set_return == true && result.after_write == baseline &&
        result.restore == Restore::baseline_already_present && endpoint.writes == 1 &&
        endpoint.holds == 0, "Silent rejection must be distinguishable");

    endpoint = {};
    endpoint.false_write_return = true;
    result = probe(endpoint, requested, hold);
    check(result.set_return == false && result.restore == Restore::verified &&
        endpoint.live == baseline && endpoint.holds == 0,
        "Restore immediately despite API error when write actually took effect");

    endpoint = {};
    endpoint.quantize_write = true;
    result = probe(endpoint, requested, hold);
    check(result.after_write == foreign && result.restore == Restore::foreign_ramp &&
        endpoint.writes == 1 && endpoint.holds == 0, "Treat nonmatching readback as unowned");

    endpoint = {};
    endpoint.change_ramp_during_hold = true;
    result = probe(endpoint, requested, hold);
    check(result.restore == Restore::foreign_ramp && endpoint.live == foreign &&
        endpoint.writes == 1, "Preserve external calibration");

    endpoint = {};
    endpoint.reset_during_hold = true;
    result = probe(endpoint, requested, hold);
    check(result.restore == Restore::baseline_already_present && endpoint.live == baseline &&
        endpoint.writes == 1, "Avoid overwriting automatic reset");

    endpoint = {};
    endpoint.change_context_before_apply = true;
    result = probe(endpoint, requested, hold);
    check(result.context_changed_before_write && endpoint.writes == 0,
        "Abort before apply when context changed");

    endpoint = {};
    endpoint.change_context_on_cleanup = true;
    result = probe(endpoint, requested, hold);
    check(result.restore == Restore::context_changed && endpoint.writes == 1,
        "Skip restore when context changed");

    endpoint = {};
    endpoint.reject_restore = true;
    result = probe(endpoint, requested, hold);
    check(result.restore == Restore::verification_failed && endpoint.live == requested,
        "Flag silent restore rejection");

    endpoint = {};
    endpoint.lose_readback_during_hold = true;
    result = probe(endpoint, requested, hold);
    check(result.restore == Restore::unreadable && endpoint.writes == 1,
        "Skip restore without proof of current ramp");

    endpoint = {};
    endpoint.replace_ramp_before_write = true;
    result = probe(endpoint, requested, hold);
    check(result.baseline_changed_before_write && endpoint.writes == 0,
        "Preserve ramp changed before apply");

    endpoint = {};
    endpoint.cancel_before_write = true;
    result = probe(endpoint, requested, hold);
    check(result.cancelled && endpoint.writes == 0, "Cancel before first write");

    endpoint = {};
    endpoint.cancel_during_hold = true;
    result = probe(endpoint, requested, hold);
    check(result.cancelled && result.restore == Restore::verified && endpoint.live == baseline,
        "Restore on cancellation");

    endpoint = {};
    endpoint.live.reset();
    result = probe(endpoint, requested, hold);
    check(!result.baseline && endpoint.writes == 0, "Require readable baseline");

    endpoint = {};
    result = probe(endpoint, baseline, hold);
    check(result.baseline == baseline && !result.set_return && endpoint.writes == 0,
        "Avoid writing an already active ramp");
}
