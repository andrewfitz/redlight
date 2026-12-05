#include "windows_display.h"

#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string_view>
#include <system_error>

namespace {

using namespace display_lab;
constexpr Milliseconds default_hold{3000};
constexpr Milliseconds max_hold{15000};

void help() {
    std::cout << R"(Usage:
  redlight-display-lab list [--json]
  redlight-display-lab capabilities [--json]
  redlight-display-lab probe (--source GDI_NAME | --display KEY) --ramp FILE
      [--hold-ms 100..15000] [--allow-shared-source]
      [--restore] [--json]

Probe temporarily writes the 1536-byte RGB uint16 little-endian fixture and
attempts ownership-checked restoration. Default hold is 3000 ms. Ctrl+C ends
the hold early. JSON is written to stdout. Visible output requires independent
observation. See HARDWARE.md in the offline kit or Windows/DisplayLab/README.md
in the repository before running a probe.
)";
}

struct ProbeOptions {
    std::wstring source_name;
    std::wstring display_key;
    std::filesystem::path fixture;
    Milliseconds hold = default_hold;
    bool allow_shared_source = false;
};

Milliseconds parse_hold(std::wstring_view value) {
    if (value.empty() || value.size() > 5 ||
        value.find_first_not_of(L"0123456789") != std::wstring_view::npos) {
        throw std::invalid_argument("--hold-ms must be an integer from 100 to 15000");
    }
    const Milliseconds result{std::stol(std::wstring(value))};
    if (result < Milliseconds{100} || result > max_hold) {
        throw std::invalid_argument("--hold-ms must be an integer from 100 to 15000");
    }
    return result;
}

ProbeOptions parse_probe(int argc, wchar_t** argv) {
    ProbeOptions options;
    bool has_hold = false;
    for (int index = 2; index < argc; ++index) {
        const std::wstring_view option{argv[index]};
        const auto take_value = [&]() -> std::wstring {
            if (++index == argc || std::wstring_view{argv[index]}.empty() ||
                std::wstring_view{argv[index]}.starts_with(L"--")) {
                throw std::invalid_argument("Missing probe option value");
            }
            return argv[index];
        };
        if (option == L"--source" && options.source_name.empty()) {
            options.source_name = take_value();
        } else if (option == L"--display" && options.display_key.empty()) {
            options.display_key = take_value();
        } else if (option == L"--ramp" && options.fixture.empty()) {
            options.fixture = take_value();
        } else if (option == L"--hold-ms" && !has_hold) {
            has_hold = true;
            options.hold = parse_hold(take_value());
        } else if (option == L"--allow-shared-source") {
            options.allow_shared_source = true;
        } else if (option != L"--json" && option != L"--restore") {
            throw std::invalid_argument("Unknown or repeated probe option");
        }
    }
    if (options.source_name.empty() == options.display_key.empty() || options.fixture.empty()) {
        throw std::invalid_argument("Supply one of --source or --display, and --ramp");
    }
    return options;
}

const Display& select_display(const ProbeOptions& options, const Inventory& inventory) {
    const Display* selected = nullptr;
    for (const auto& candidate : inventory.displays) {
        const bool matches = options.display_key.empty()
            ? match_name(candidate.source_name, options.source_name)
            : match_name(display_key(candidate), options.display_key);
        if (!matches) continue;
        if (selected && (!options.display_key.empty() || !same_source(*selected, candidate))) {
            throw std::runtime_error("Selector matched more than one active display identity");
        }
        if (!selected) selected = &candidate;
    }
    if (!selected || selected->source_name.empty()) {
        throw std::runtime_error("Selected display has no active GDI source");
    }
    if (selected->clone_count > 1 && !options.allow_shared_source) {
        throw std::runtime_error("Selected source drives a clone group. It requires --allow-shared-source");
    }

    for (const auto& candidate : inventory.displays) {
        if (!same_source(candidate, *selected)) {
            if (match_name(candidate.source_name, selected->source_name)) {
                throw std::runtime_error("Selected GDI name maps to multiple source identities");
            }
            continue;
        }
        if (no_hardware_ramp(candidate, inventory.remote_session)) {
            throw std::runtime_error("Selected source drives an indirect, virtual, or remote output");
        }
        if (!is_physical_connector(candidate)) {
            throw std::runtime_error("Selected source has an unknown output connector");
        }
        if (!candidate.target_available || candidate.target_path.empty() || !candidate.source_mode ||
            !match_name(candidate.source_name, selected->source_name)) {
            throw std::runtime_error("Selected source or clone has incomplete display identity or mode");
        }
        if (!is_confirmed_sdr(candidate)) {
            throw std::runtime_error("Ramp probes require confirmed SDR with advanced color disabled");
        }
    }
    return *selected;
}

void ramp_json(std::ostream& out, const std::optional<Ramp>& ramp) {
    if (!ramp) {
        out << "null";
        return;
    }
    out << '[';
    for (std::size_t index = 0; index < ramp->size(); ++index) {
        if (index) out << ',';
        out << (*ramp)[index];
    }
    out << ']';
}

const char* stringify(std::optional<bool> value) {
    return value ? json_bool(*value) : "null";
}

const char* apply_status(const ProbeResult& result, const Ramp& requested) {
    if (!result.baseline) return "baselineUnavailable";
    if (result.baseline == requested) return "alreadyPresent";
    if (result.context_changed_before_write) return "contextChanged";
    if (result.baseline_changed_before_write) return "baselineChanged";
    if (!result.set_return) return "cancelledBeforeWrite";
    if (!*result.set_return) return "apiError";
    if (!result.after_write) return "readbackUnavailable";
    return result.after_write == requested ? "readbackMatched" : "readbackMismatch";
}

int run_probe(const ProbeOptions& options) {
    std::ifstream file(options.fixture, std::ios::binary);
    const auto requested = read_fixture(file);
    if (!requested) throw std::invalid_argument("Cannot read a 1536-byte ramp fixture");
    const auto inventory = enumerate_displays(false);
    const auto& display = select_display(options, inventory);

    ProbeResult result;
    {
        auto endpoint = open_ramp_endpoint(inventory, display);
        result = probe(*endpoint, *requested, options.hold);
    }
    auto& out = std::cout;
    out << "{\"schemaVersion\":1,\"command\":\"probe\",\"key\":" << json_string(display_key(display))
        << ",\"gdiSource\":" << json_string(display.source_name)
        << ",\"cloneCount\":" << display.clone_count << ",\"holdMs\":" << options.hold.count()
        << ",\"cancelled\":" << json_bool(result.cancelled)
        << ",\"applyStatus\":\"" << apply_status(result, *requested)
        << "\",\"setReturn\":" << stringify(result.set_return)
        << ",\"applyApiMs\":" << (result.set_return ? std::to_string(result.write_time.count()) : "null")
        << ",\"restoreStatus\":\"" << restore_name(result.restore)
        << "\",\"restoreReturn\":" << stringify(result.restore_return)
        << ",\"visibleOutput\":\"unmeasured\",\"baseline\":";
    ramp_json(out, result.baseline);
    out << ",\"requested\":";
    ramp_json(out, requested);
    out << ",\"afterWrite\":";
    ramp_json(out, result.after_write);
    out << ",\"beforeRestore\":";
    ramp_json(out, result.before_restore);
    out << ",\"afterRestore\":";
    ramp_json(out, result.after_restore);
    out << "}\n";

    if (result.restore == Restore::context_changed || result.restore == Restore::foreign_ramp ||
        result.restore == Restore::unreadable || result.restore == Restore::verification_failed) return 4;
    if (result.cancelled) return 130;
    if (result.baseline == requested || (result.set_return == true && result.after_write == requested)) {
        return 0;
    }
    return 3;
}

int error_json(const std::exception& error, int status, std::optional<int> code = std::nullopt) {
    const auto text = error.what();
    const auto length = MultiByteToWideChar(CP_ACP, 0, text, -1, nullptr, 0);
    std::wstring message;
    if (length > 0) {
        message.resize(length);
        if (MultiByteToWideChar(CP_ACP, 0, text, -1, message.data(), length)) {
            message.pop_back();
        } else {
            message.clear();
        }
    }
    std::cout << "{\"schemaVersion\":1,\"error\":" << json_string(message)
        << ",\"systemCode\":" << (code ? std::to_string(*code) : "null") << "}\n";
    return status;
}

}

int wmain(int argc, wchar_t** argv) {
    try {
        const std::wstring_view command = argc >= 2 ? argv[1] : L"--help";
        if (command == L"--help" || command == L"-h") {
            help();
            return 0;
        }
        if (command == L"list" || command == L"capabilities") {
            if (argc > 3 || (argc == 3 && std::wstring_view{argv[2]} != L"--json")) {
                throw std::invalid_argument("List and capabilities accept only --json");
            }
            const auto inventory = enumerate_displays(true);
            std::cout << "{\"schemaVersion\":1,\"command\":" << json_string(std::wstring(command)) << ',';
            inventory_json(std::cout, inventory) << "}\n";
            return 0;
        }
        if (command == L"probe") return run_probe(parse_probe(argc, argv));
        throw std::invalid_argument("Unknown command. See --help");
    } catch (const std::invalid_argument& error) {
        return error_json(error, 2);
    } catch (const std::system_error& error) {
        return error_json(error, 3, error.code().value());
    } catch (const std::exception& error) {
        return error_json(error, 3);
    }
}
