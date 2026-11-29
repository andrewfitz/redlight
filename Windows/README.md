# Redlight for Windows

Redlight runs in the Windows notification area. The panel gives you a switch for each display, Auto and Manual modes, Color Temp, White Point, optional Saturation, Pause, Peek, and the Day, Warm, Sunset, Night and Late presets. Settings includes per-app rules, keyboard shortcuts, and the solar schedule.

## Install and try it

Use Windows 11 version 24H2 (build 26100) or later. Choose the **win-x64** ZIP for an AMD or Intel PC and **win-arm64** for a Windows on Arm PC. Extract the entire archive. Open **Install-Redlight.cmd** to install for the current user, then open **Redlight** from Start. For portable use, open **RedlightShell.exe** inside the extracted folder. Both modes use the same preferences.

On first launch, turn on a display and choose **Manual → Warm** to see the effect. Adjust **Color Temp** and **White Point** independently. **Pause** temporarily removes the tint and dimming, and **Resume** reapplies your settings. **Peek** removes the tint and dimming for four seconds. Click the sun icon to open or close the menu. Clicking elsewhere or pressing Escape also dismisses it. The filter keeps running. While the menu is open, the active display filter also covers the menu and its Settings pages. The sun icon shows more lines as the tint deepens. **Quit** in Settings stops the host and releases its display effects.

In **Auto**, choose a location in Settings. You can enter coordinates or ask Windows for device location. Set **Deepest by** or **Clear by** if the schedule should accommodate your sleep times. The Windows host calls the same Swift routines as the Mac app for the sun position, bedtime and wake ramps, and learned settings.

When Saturation is off, press and hold its slider to preview a change on a supported display. Releasing the slider restores the previous output. In Auto, drag either end of a channel’s range to adjust its limits. When the limits meet, drag left or right to reopen the range, or focus the marker and press Enter to edit it.

### Keyboard shortcuts

Open **Settings → Keyboard shortcuts** to record a binding or apply the suggested shortcuts. Tap your Pause shortcut to pause or resume. Hold it to peek at the original screen until you release it. Hold a Color Temp or White Point adjustment shortcut to repeat it. The on-screen indicator shows the new value.

### Command line

Run these examples in PowerShell from the installed or extracted folder. An installation lives in `%LOCALAPPDATA%\Programs\Redlight`.

```powershell
.\redlight.exe on
.\redlight.exe preset warm
.\redlight.exe color 70
.\redlight.exe whitepoint 80
.\redlight.exe display list --json
.\redlight.exe pause 5
.\redlight.exe resume
.\redlight.exe --help
```

The CLI, panel, tray, and global shortcuts control a single background host in your desktop session. Preferences live in `%LOCALAPPDATA%\Redlight\State`. To upgrade, run setup from a freshly extracted ZIP. To uninstall, use Windows **Settings → Apps → Installed apps**. Uninstall preserves your preferences.

### Updates

Settings shows newer releases for the running architecture. A signed per-user installation can download a publisher-verified update in the background and install it after a normal Quit. Turn **Update automatically** off to choose when to upgrade. Portable and unsigned builds provide a release-page link and manual installation.

### Diagnostics and self-test

Run these commands from the same folder as the Redlight copy you’re checking.

```powershell
.\redlight.exe diagnostics --json
.\redlight.exe self-test --json
```

Both commands check Windows and .NET versions, package architecture, the local desktop, and the running host’s protocol and display reports. They also include graphics adapter names and driver versions when Windows exposes them. The report uses display numbers and model names and omits device paths, account identifiers, app rules, and location. Both commands leave display effects and settings alone and work with the host closed. Open Redlight first to include host and display status.

Diagnostics writes the report to standard output and returns exit code 0 when the report was produced, including when a check failed. Self-test returns 0 when the checks pass or 2 if any check fails. The display check requires an active local display source and at least one display with reported color and white point capability. A display can be idle or have some optional features unavailable and still pass. The checks do not exercise rendering or test restoration. Omit `--json` for a human-readable report.

### Emergency display reset

If a Redlight display effect makes the desktop unreadable, press **Windows+R**, enter `"%LOCALAPPDATA%\Programs\Redlight\redlight.exe" reset --force`, and press **Enter**. For a portable copy, use the full path to the extracted `redlight.exe`.

The command works with Redlight closed. If the engine is running, it shuts down before the reset. The command recovers Redlight-owned HDR profile associations and checks each active SDR source on the unlocked local desktop. For SDR it prefers a matching captured calibration and otherwise applies a linear ramp, which may temporarily replace custom calibration. To recover only HDR profiles after a crash, close Redlight and run `redlight.exe restore-hdr`. Reconnect a display if its recovery is pending. Setup retains the installation while a profile still needs recovery. Run it in PowerShell for per-display results or add `--json` for machine-readable results. Redlight keeps your preferences and resumes normal operation when you reopen it. Quit and uninstall restore only display state that Redlight still owns.

## Windows display behavior

| Feature | Windows implementation and limits |
| --- | --- |
| Per-display controls | The host enumerates active displays and reports which Windows backend it can use for each one. A mirrored output may share a single source with another display. |
| Color and white point | The per-display DirectComposition tint and layered fallback approximate warmth and dimming. An optional SDR gamma-ramp path uses the Mac tone curve and checks ownership before restoring calibration. Drivers can reject ramp updates. |
| Saturation and invert | Available on eligible native color-transform paths. Settings reports the active output path and its capabilities. The optional desktop-wide transform requires all active displays to use the same settings. |
| Kelvin | Uses a supported Windows color profile or usable SDR display chromaticities. Generic virtual displays can lack enough information for a Kelvin reading. Percent controls remain available. |
| HDR and capture | An SDR VM can test digital output and restoration. HDR tone mapping, exclusive fullscreen, protected content, physical panel appearance, and which capture apps include the tint depend on the active graphics path. The Mac guarantee for screenshots and recordings is specific to macOS. |
| Platform integration | Windows provides its own notification icon, Windows global hotkeys, executable-based foreground app rules, per-user startup, CLI, and update checks. Sidecar, Siri, Apple Shortcuts, Control Center and Sparkle belong to the Mac build. |

Redlight uses the per-display compositor automatically for saturation and inversion on eligible native SDR displays. Ordinary color and whitepoint adjustments use DirectComposition on eligible local SDR displays with a hardware device and fall back to the layered tint when needed. Under **Settings → Advanced display output**, you can always use the compositor on supported displays, use layered tint only, or restore automatic compositor use. New profiles on Windows 10 version 2004 and later hide the tint and compositor filter from supported captures by default. Existing profiles keep their capture preference. Turn off **Hide the display filter from supported captures** to include the filter. Windows can reject a capture preference. In that case the filter keeps running and the display report explains the failure. Capture apps, hardware gamma, HDR and exclusive fullscreen can use different output paths.

### Using an HDR monitor

Enable **Use HDR** for the monitor in Windows Display settings. Open Redlight’s display settings to see its current mode, output path and available controls. The tray sliders, Auto, presets, app rules, Pause and Peek use the same settings as SDR. In a mixed setup Redlight selects an output path independently for each display.

| Selected path | Available effects |
| --- | --- |
| Windows HDR calibration profile | Color Temp, White Point, Saturation and Invert. Windows applies a per-display MHC2 profile through its hardware color pipeline. Redlight combines its settings with the original calibration. When Windows has no HDR profile, Redlight can use suitable luminance and color data from the graphics driver. |
| DirectComposition HDR tint overlay | Color Temp and White Point. The GPU blends a floating-point scRGB tint using the monitor’s configured SDR white level. |
| Layered tint overlay | Approximate warmth and dimming when hardware composition is unavailable or **Layered tint only** is selected. |

The display report explains when Windows denies profile changes or the GPU lacks a usable hardware transform. Profile selection is specific to the current user and the HDR association on that display. Redlight tracks the original selection across restarts and yields if another app or the user selects a different profile. Turning HDR off causes Redlight to reevaluate that display. The capture preference applies to window-based filters. Hardware profile effects can reach the panel after screen capture. [Windows hardware display color pipeline](https://learn.microsoft.com/en-us/windows/win32/wcs/display-calibration-mhc)

The verification report records the Windows profile round trips, renderer tests, package hashes and remaining physical checks. [HDR verification report](../planning/windows/2026-11-28-hdr-validation.md)

### Tested configurations for 2.0.0

The notification-area packages built from `2d97663` passed interactive tests on Windows 11 Pro 24H2, build 26100.9711. The guest used one Generic Non-PnP Monitor with the Red Hat VirtIO GPU DOD controller, driver 22.7.38.43.

| Configuration | Observed result |
| --- | --- |
| ARM64 app on ARM64 Windows | The native panel, host and CLI passed. The default filter changed a white patch to RGB (226, 125, 38). Pause and Quit restored white. |
| x64 app on ARM64 Windows | The same panel and default filter passed under emulation. Requesting the per-display compositor kept the layered filter active. |
| ARM64 per-display compositor on SDR | A changing color patch repainted while the filter ran. Black stayed black, inversion turned white to black, and zero saturation produced RGB (89, 89, 89). With capture exclusion enabled, the tested Windows capture read the original colors. |
| Physical x64 or ARM64 GPU and monitor | Physical output and restoration await hardware results. HDR, exclusive fullscreen, and multi-monitor docking also await qualification. |

The [Windows product validation report](../planning/windows/2026-11-27-product-validation.md) records the tested software, digital output, performance, and hardware coverage for these builds.

## Build and verify

The native build requires Swift, the .NET 10 SDK, Visual Studio 2022 or newer with the C++ tools, CMake 3.27 or newer, and the Windows 11 10.0.26100.0 SDK. Run the validation script in PowerShell 7 on the matching host architecture. Supply an external build directory for the SDK outputs and self-contained packages.

```powershell
.\Windows\Scripts\test-windows.ps1 -Architecture arm64 -BuildDirectory D:\RedlightBuild
```

Quit any running Redlight instance, then run the interactive suite with Windows PowerShell on an unlocked desktop against the packaged shell. It operates a dedicated test profile and exercises UI Automation, IPC, visible color swatches, restoration and relaunch.

```powershell
powershell.exe -NoProfile -STA -File Windows/Scripts/test-product.ps1 -Executable D:\RedlightBuild\package\RedlightShell.exe -Architecture ARM64 -EvidencePath D:\RedlightBuild\product.json
```

Replace the example executable path with the path to the packaged shell. The build script writes each run’s package under `Product/<run-id>` within the build directory. For an x64 package running under emulation, pass `-Architecture x64 -HostArchitecture ARM64`. Use the [physical display procedure](HARDWARE.md) to qualify a GPU and monitor. The [physical product test](PHYSICAL-PRODUCT.md) exercises the packaged app on a real HDR output. The [HDR profile lab](MhcLab/README.md) also supports isolated calibration experiments. The [Mac reference fixtures](Fixtures/README.md), [original feasibility results](../planning/windows/2026-11-27-bootstrap-results.md), and [staged port plan](../planning/windows/2026-11-27-windows-native-port-plan.md) cover the engineering background.

The interactive suite opens the popup by clicking the Redlight icon in Explorer. Pin Redlight in **Taskbar settings → Other system tray icons**, then add `-RequireTrayToggle` to require coverage of a second click while the popup is open. Add `-TrayScreenshotDirectory D:\RedlightBuild\tray` to capture the same controls in light and dark appearance with the filter off.

Automatic output selects the DirectComposition tint on an eligible local SDR desktop with a usable hardware D3D11 adapter. To verify the selection, run the focused suite with the expected backend. The suite samples swatches, clicks the tray and an overlapping topmost window, toggles capture exclusion, switches the output preference, and verifies desktop restoration after terminating the active host. Use `-ExpectedTintBackend Layered` to verify fallback. Set `REDLIGHT_WINDOWS_GPU_TINT=0` to select the layered tint for a baseline comparison.

```powershell
powershell.exe -NoProfile -STA -File Windows/Scripts/test-product.ps1 -Executable D:\RedlightBuild\package\RedlightShell.exe -Architecture ARM64 -ExpectedTintBackend DirectComposition -TrayFilterOnly -EvidencePath D:\RedlightBuild\gpu-tint.json
```

On an unlocked Windows test desktop, the output test project can exercise the presenter on hardware, through WARP, or with simulated hardware device creation failure. Both GPU checks require a separate topmost process to receive a real mouse click through the tint. WARP is injected by the test assembly. The packaged app uses a hardware device for DirectComposition tint.

```powershell
dotnet run --project Windows/Redlight.Output.Tests -- --gpu-tint-hardware --capture-exclusion
dotnet run --project Windows/Redlight.Output.Tests -- --gpu-tint-warp --capture-exclusion
dotnet run --project Windows/Redlight.Output.Tests -- --gpu-tint-unavailable --capture-exclusion
```

To compare the menu with the Mac reference, capture one display in Manual with the factory Night preset, Saturation disabled, the Windows taskbar at the bottom, and the tint excluded from the capture. Crop to the popup bounds including its arrow. Generate the matching Mac reference with the popover snapshot tests. On a machine with Python 3.10+ and ImageMagick 7, run this for each appearance. The check compares the menu height, seven control rows, and sixteen surface colors in logical points.

```sh
python3 Windows/Scripts/compare-tray-snapshots.py one-display-light.png windows-night-light.png
python3 Windows/Scripts/compare-tray-snapshots.py one-display-dark.png windows-night-dark.png
```

To test the installer, sign in to a disposable Windows account with no Redlight installation and run the following against the ZIP. The test exercises installation, upgrade, unrelated-file preservation, and uninstall.

```powershell
powershell.exe -NoProfile -File Windows/Scripts/test-install.ps1 -Archive D:\RedlightBuild\Redlight-2.0.0-win-arm64.zip -EvidencePath D:\RedlightBuild\installer.json
```

## Verify the product on a physical AMD64 PC

The [physical product check](PHYSICAL-PRODUCT.md) runs the packaged x64 app on an AMD or Intel Windows 11 PC with one monitor. To build the kit, use a published product ZIP that supports the `diagnostics` and `self-test` commands and keep its SHA256 sidecar next to it.

```sh
python3 Windows/Scripts/physical/package-physical.py \
  --product-zip ../artifacts/windows/2.0.0/Redlight-2.0.0-win-x64.zip \
  --output ../artifacts/physical
```
