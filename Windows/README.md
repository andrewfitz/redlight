# Windows development

The port targets Windows 11 24H2 and later. ARM64 and x64 (AMD64) ship together. The current tools support development and physical testing. The Windows application does not yet control a desktop filter.

## Build and test

Run the shared solar tests with `swift test --package-path Packages/RedlightCore`. On Windows, use [the validation script](Scripts/test-windows.ps1) to exercise the native toolchain and build targets for the host architecture. Set its build directory to a volume with room for the SDK outputs.

| Component | What to verify |
| --- | --- |
| [Swift and Win32 probe](ToolchainProbe/README.md) | A native Swift executable loads the matching DLL, checks its ABI, and identifies the process and host architectures. |
| [Display lab](DisplayLab/README.md) | Enumerate active outputs. Run opt-in, time-bounded ramp tests and record readback and restoration on a selected output. |
| [Overlay lab](OverlayLab/README.md) | Compare per-monitor swatches, overlay-only output, and a hybrid of a hardware ramp and an overlay. |
| [Fullscreen matrix lab](MatrixLab/README.md) | Check Magnification API eligibility. A separate, explicitly requested trial tests desaturation across the whole desktop. |
| [Mac reference ramps](Fixtures/README.md) | Generate digital targets from the production Mac compositor math and current presets. |
| [WinUI shell](RedlightShell/RedlightShell.csproj) | Launch the native disconnected window on each target architecture. |

The hosted workflow is configured to build and run software tests on both architectures. The validation script has passed locally in the ARM64 Windows guest. For the release matrix, run on clean Windows 11 24H2 and current-release clients of both architectures. Record the OS build and the actual process architecture. The available physical test PC is AMD64. The existing Windows VM is ARM64. A physical ARM64 panel is still needed for release validation. Test the physical display path on a Snapdragon PC and on an Intel or AMD PC following the [hardware procedure](HARDWARE.md).

## Initial architecture decisions

- **Packaging.** Use unpackaged WinUI with a self-contained deployment for the development build. The proposed release is a signed per-user installer carrying the matching Swift engine, CLI, WinUI runtime and native bridge in the same version. Validate installation and update on a clean VM before adopting an installer for release.
- **Process ownership.** Plan one display writer in the interactive user session. It owns the display notifications and tray. A separate WinUI process owns the flyout and settings. The disconnected shell can be tested independently. Measure memory and tray activation latency before deciding whether to keep the shell resident.
- **Native interop.** Share deterministic behavior in Swift. Keep Win32 and DXGI calls that involve device handles or COM lifetimes in a narrow native adapter. Test the C ABI on ARM64 and x64 with the toolchain probe.
- **Data and recovery.** Keep preferences per user. Quit or uninstall may restore only an output with a known baseline and matching session, topology, profile and last-owned ramp. Changing an untouched display would invalidate the release test.
- **Display feasibility.** A readback or a software swatch prediction is insufficient to certify visible output. Compare deep red, minimum white point and black detail on the panels before selecting the hardware or hybrid backend for a GPU and display mode.

See the [build and feasibility results](../planning/windows/2026-11-27-bootstrap-results.md) for measured coverage and the [stage plan](../planning/windows/2026-11-27-windows-native-port-plan.md) for dependencies and release criteria.
