#include "ramp_probe.h"

#include <algorithm>

namespace display_lab {

std::optional<Ramp> read_fixture(std::istream& stream) {
    Ramp ramp{};
    std::array<unsigned char, 1536> bytes{};
    if (!stream.read(reinterpret_cast<char*>(bytes.data()), bytes.size())) {
        return std::nullopt;
    }
    if (stream.peek() != std::char_traits<char>::eof() || stream.bad()) {
        return std::nullopt;
    }
    for (std::size_t i = 0; i < ramp.size(); ++i) {
        ramp[i] = static_cast<std::uint16_t>(bytes[2 * i] | (bytes[2 * i + 1] << 8));
    }
    return ramp;
}

ProbeResult probe(RampEndpoint& endpoint, const Ramp& requested, Milliseconds hold) noexcept {
    using Clock = std::chrono::steady_clock;
    ProbeResult result;
    result.baseline = endpoint.read();
    if (!result.baseline || result.baseline == requested) {
        return result;
    }
    if (!endpoint.same_context()) {
        result.context_changed_before_write = true;
        return result;
    }
    if (endpoint.read() != result.baseline) {
        result.baseline_changed_before_write = true;
        return result;
    }
    if (endpoint.wait(Milliseconds::zero())) {
        result.cancelled = true;
        return result;
    }

    const auto start = Clock::now();
    result.set_return = endpoint.write(requested);
    const auto written_at = Clock::now();
    result.write_time = std::chrono::duration_cast<Milliseconds>(written_at - start);
    result.after_write = endpoint.read();
    // Count verification time against the hold, starting when the write returned.
    if (result.set_return == true && result.after_write == requested) {
        const auto deadline = written_at + hold;
        const auto remaining = std::chrono::ceil<Milliseconds>(deadline - Clock::now());
        result.cancelled = endpoint.wait(std::max(Milliseconds::zero(), remaining));
    }

    if (!endpoint.same_context()) {
        result.restore = Restore::context_changed;
        return result;
    }
    result.before_restore = endpoint.read();
    if (!result.before_restore) {
        result.restore = Restore::unreadable;
    } else if (result.before_restore == result.baseline) {
        result.restore = Restore::baseline_already_present;
    } else if (result.before_restore != requested) {
        result.restore = Restore::foreign_ramp;
    } else {
        result.restore_return = endpoint.write(*result.baseline);
        result.after_restore = endpoint.read();
        result.restore = result.after_restore == result.baseline
            ? Restore::verified : Restore::verification_failed;
    }
    return result;
}

const char* restore_name(Restore restore) noexcept {
    switch (restore) {
    case Restore::not_needed: return "notNeeded";
    case Restore::baseline_already_present: return "baselineAlreadyPresent";
    case Restore::context_changed: return "contextChanged";
    case Restore::unreadable: return "readbackUnavailable";
    case Restore::foreign_ramp: return "foreignRamp";
    case Restore::verified: return "verified";
    case Restore::verification_failed: return "verificationFailed";
    }
    return "unknown";
}

}
