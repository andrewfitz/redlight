#pragma once

#include <array>
#include <chrono>
#include <cstdint>
#include <istream>
#include <optional>

namespace display_lab {

using Ramp = std::array<std::uint16_t, 3 * 256>;
using Milliseconds = std::chrono::milliseconds;

std::optional<Ramp> read_fixture(std::istream& stream);

struct RampEndpoint {
    virtual ~RampEndpoint() = default;
    virtual bool same_context() noexcept = 0;
    virtual std::optional<Ramp> read() noexcept = 0;
    virtual bool write(const Ramp& ramp) noexcept = 0;
    virtual bool wait(Milliseconds remaining) noexcept = 0;
};

enum class Restore {
    not_needed,
    baseline_already_present,
    context_changed,
    unreadable,
    foreign_ramp,
    verified,
    verification_failed
};

struct ProbeResult {
    std::optional<Ramp> baseline;
    std::optional<Ramp> after_write;
    std::optional<Ramp> before_restore;
    std::optional<Ramp> after_restore;
    bool cancelled = false;
    bool context_changed_before_write = false;
    bool baseline_changed_before_write = false;
    std::optional<bool> set_return;
    std::optional<bool> restore_return;
    Milliseconds write_time{};
    Restore restore = Restore::not_needed;
};

ProbeResult probe(RampEndpoint& endpoint, const Ramp& requested, Milliseconds hold) noexcept;
const char* restore_name(Restore restore) noexcept;

}
