# Redlight for Windows

Redlight runs in the Windows notification area. The panel gives you a switch for each display, Auto and Manual modes, Color Temp, White Point, optional Saturation, Pause, and the Day, Warm, Sunset, Night and Late presets. Settings includes per-app rules, keyboard shortcuts, and the solar schedule.

## Install and try it

Download Setup for your PC's architecture (x64 or ARM64) from the [latest GitHub release](https://github.com/andrewfitz/redlight/releases/latest), which also carries the Mac app. To build a copy yourself, see [Build and verify](#build-and-verify).

Redlight supports Windows 11 version 24H2 (build 26100) and later. On an AMD or Intel PC, open the **win-x64 setup EXE**. On a Windows on Arm PC, open the **win-arm64 setup EXE**. Run it from your normal Windows account and follow the wizard. The installer includes the app, so installation works offline. Open **Redlight** from the Finish page or the Start menu. Click the sun in the notification area to open the controls.

If you are switching from a portable copy, turn off **Launch at login** in that copy if you enabled it, then choose **Settings → Quit** before opening the installer. Your display preferences carry over.

Installers are named `Redlight-<version>-win-<architecture>-setup.exe`. They are not code-signed, so the first time you open one, Windows SmartScreen shows **Windows protected your PC**. Choose **More info → Run anyway**. Check the file against the `.sha256` file beside it on the release page if you want to confirm the download. Windows blocks unsigned apps outright while [Smart App Control](https://support.microsoft.com/windows/smart-app-control-faq-285ea03d-fa88-4d56-882e-6698afdb7003) is on, with no per-app exception, so Redlight runs only after Smart App Control is turned off.

Run the newer installer to upgrade. Setup preserves preferences and the existing launch-at-login choice. Fresh installations start Redlight at login by default. You can change **Launch at login** in Redlight’s Settings. If Windows requires approval, open **Task Manager → Startup apps**, select **Redlight.Host** (the Redlight icon), and choose **Enable**. To remove the app, open **Windows Settings → Apps → Installed apps → Redlight → Uninstall**.

For portable use, extract the matching **win-x64** or **win-arm64** ZIP and open **RedlightShell.exe**. Installed and portable copies use the same preferences. For scripted deployment from the ZIP, run the following command in Windows PowerShell from the extracted folder.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Redlight.ps1
```

Add `-NoStartAtLogin` to opt out of login startup or `-AddToPath` to use the CLI from a new terminal. Setup removes the PATH entry it added during uninstall.

On first launch, turn on a display and choose **Manual → Warm** to see the effect. Adjust **Color Temp** and **White Point** independently. **Pause** temporarily removes the tint and dimming, and **Resume** reapplies your settings. Hold the assigned Pause shortcut to **Peek** until you release it. The tray icon shows eyes while Peek reveals the original colors. If a timer or an app rule already pauses the filter, the tray keeps showing the pause status. Click the sun icon to open or close the menu. Click elsewhere, press Escape, or press Alt+F4 to dismiss it. Right-click the icon for **Open Redlight**, **Settings**, and **Quit Redlight**. The filter keeps running. While the menu is open, the active display filter also covers the menu and its Settings pages. The sun icon shows more lines as the tint deepens. **Quit** in Settings stops the host and releases its display effects.

Per-app rules work as on the Mac: **Pause** hides the tint, **Hold** shows set levels, **Shift** adds to what Auto or Manual shows, and **Colored** keeps the tint in full color without Saturation, for apps that slow down under the saturation pass. From the CLI: `redlight.exe apps set <app-id> colored`.

In **Auto**, choose a location in Settings. You can enter coordinates or ask Windows for device location. Set **Deepest by** or **Clear by** if the schedule should accommodate your sleep times. Both apps use the shared Swift solar calculations, bedtime and wake curves, and learning model. The Windows host manages when learning runs, device-location refreshes, and per-app rules.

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

The CLI, panel, tray, and global shortcuts control a single background host in your desktop session. Use the CLI from the same installation or portable folder as the active host. The Stream Deck plugin discovers the CLI at the default installation path and uses a persistent connection for status and commands. Preferences live in `%LOCALAPPDATA%\Redlight\State`. Uninstall preserves your preferences.

### Updates

Settings looks for releases that match the Windows architecture. A Windows on Arm PC checks for ARM64 packages even if the running copy is x64. Use **Check for updates automatically** to control scheduled checks. You can still check from Settings or with `redlight.exe update`.

On a copy installed with Setup, **Update automatically** enables background download and verification. A normal **Quit** applies a staged update while that setting is on. With it off, **Check for updates** retrieves release information. Choose **Download version …** to download and verify an available update, then **Install version … and restart** to apply it and reopen Redlight. Each release carries an update manifest signed with Redlight's update key, and the installed updater checks that signature and the download's checksum before installing. Portable copies provide a release-page link for manual upgrades.

### Diagnostics and self-test

Run these commands from the same folder as the Redlight copy you’re checking.

```powershell
.\redlight.exe diagnostics --json
.\redlight.exe self-test --json
```

Both commands check Windows and .NET versions, package architecture, the local desktop, and the running host’s protocol and display reports. They also include graphics adapter names and driver versions when Windows exposes them. The diagnostics and self-test reports use display numbers and model names and omit device paths, account identifiers, app rules, and location. Both commands leave display effects and settings alone and work with the host closed. Open Redlight first to include host and display status. The host writes runtime errors to `host-error.log` in the preferences directory.

Diagnostics writes the report to standard output and returns exit code 0 when the report was produced, including when a check failed. Self-test returns 0 when the checks pass or 2 if any check fails. The display check requires an active local display source and at least one display with reported color and white point capability. A display can be idle or have some optional features unavailable and still pass. The checks do not exercise rendering or test restoration. Omit `--json` for a human-readable report.

### Emergency display reset

If the tray shows **Engine disconnected**, try **Reconnect**. If the host still fails to respond and the screen stays tinted, open **Redlight - Reset display** from Start, or press **Windows+R**, enter `redlight.exe reset --force`, and press **Enter**. For a portable copy, use the full quoted path to the extracted `redlight.exe` followed by `reset --force`.

The command works with Redlight closed. If the host is running, the command requests a graceful shutdown first. If the host hangs, the command can terminate a verified desktop owner from the same Redlight installation. The command recovers Redlight-owned HDR profile associations and checks each active SDR source on the unlocked local desktop. For SDR it prefers a matching captured calibration and otherwise applies a linear ramp, which may temporarily replace custom calibration. To recover only HDR profiles after a crash, close Redlight and run `redlight.exe restore-hdr`. Reconnect a display if its recovery is pending. Uninstall preserves the installation while a profile still needs recovery. Run it in PowerShell for per-display results or add `--json` for machine-readable results. The reset preserves your preferences. Check the per-display results for any calibration or profile that still needs recovery before reopening Redlight. Quit and uninstall restore only display state that Redlight still owns.

## Windows display behavior

| Feature | Windows implementation and limits |
| --- | --- |
| Per-display controls | The host enumerates active displays and reports which backend it can use. Mirrored displays that share a desktop source appear as one control marked “duplicated.” Its effect applies to the whole group. When Windows identifies every physical member as SDR and all active displays request the same effect, a duplicated group can use the desktop-wide transform. Unrelated sources with overlapping display coordinates remain unsupported. |
| SDR hardware gamma | Automatic output prefers the SDR gamma ramp for warmth and dimming on eligible displays. The ramp preserves black and composes the Mac tone curve with the captured calibration. Drivers can refuse or alter the ramp. Redlight tracks and verifies ownership before restoring the calibration, and yields to external ramp changes. |
| SDR per-display compositor | Available on eligible local SDR displays. It applies a pixel transform that preserves black unless inversion is active. It can provide saturation and inversion and serves as a fallback for warmth when hardware gamma is unavailable. Its white-point control scales channel gain linearly. |
| Tint overlays | DirectComposition and layered window tints approximate warmth and dimming. A warm overlay adds color to black pixels, raising the black floor, and may leave some blue at the warmest setting. The Windows desktop must be available. |
| Saturation and invert | The per-display compositor and HDR calibration profile support both. SDR hardware gamma can invert, while changing saturation requires a color-transform path. When every active display uses the same SDR settings, the desktop-wide Windows transform can apply warmth, white point, saturation and inversion to Start, Search, Quick Settings and ordinary windows together. |
| Kelvin | On SDR, the reading is an estimate from a supported ICC display profile or usable chromaticities reported by the graphics driver. It describes the requested color setting. A layered overlay limits opacity to retain desktop contrast, so it can leave more green or blue on screen at warm settings. Calibration and driver behavior also affect the panel output. Displays or settings without a valid correlated color temperature use percentages. |
| Platform integration | Windows provides a notification-area icon, Windows global hotkeys, executable-based foreground app rules, per-user startup, CLI, and release checks. Sidecar, Siri, Apple Shortcuts, Control Center and Sparkle are macOS features. |

In **Settings → Troubleshooting → Advanced display output**, you can change the gamma preference, always use the compositor on supported displays, select **Use layered tint only**, or restore automatic compositor selection. New profiles allow desktop-wide color transforms. On an existing profile, enable **Allow desktop-wide color transforms** for shell coverage when SDR gamma is unavailable. The display report shows the selected path, limitations and fallback reasons. Redlight attempts to restore its SDR calibration on lock, disconnect, suspend and sign-out. Windows can switch away before accepting the restoration. Redlight keeps the recovery record and checks the ramp when the local desktop or display returns.

Window-based effects can be bypassed by exclusive fullscreen, protected content, the secure desktop such as an elevation prompt, and Windows system surfaces that render above an overlay. Redlight suspends desktop effects when the interactive desktop is unavailable. Hardware paths and capture applications can apply effects at different stages. New profiles hide window-based filters from supported captures by default. Existing profiles keep their preference. Turn off **Hide the display filter from supported captures** to let supported capture apps include the window. If Windows refuses the preference, the effect continues and the display report shows the failure. Screenshots and recordings can differ from the physical display.

In **Settings → Troubleshooting → Other color effects**, use **Check for f.lux** to look for its process in the current Windows session and **Open Night light settings** to check the Windows tint. A running f.lux process can have its tint disabled. Check graphics and monitor utilities in their own settings. These effects can combine with Redlight and change the color you see.

### Using an HDR monitor

Enable **Use HDR** for the monitor in Windows Display settings. Open Redlight’s display settings to see its current mode, output path and available controls. The tray sliders, Auto, presets, app rules, Pause and Peek use the same settings as SDR. In a mixed setup Redlight selects an output path independently for each display.

| Selected path | Available effects |
| --- | --- |
| Windows HDR calibration profile | Color Temp, White Point, Saturation and Invert. Windows applies a per-display MHC2 profile through its hardware color pipeline. Redlight combines its settings with the original calibration. When Windows has no HDR profile, Redlight can use suitable luminance and color data from the graphics driver. |
| DirectComposition HDR tint overlay | Color Temp and White Point. The GPU blends a floating-point scRGB tint using the monitor’s configured SDR white level. |
| Layered tint overlay | Approximate warmth and dimming when hardware composition is unavailable or **Layered tint only** is selected. |

The display report explains when Windows denies profile changes or the GPU lacks a usable hardware transform. Profile selection is specific to the current user and the HDR association on that display. Redlight tracks the original selection across restarts and yields if another app or the user selects a different profile. Turning HDR off causes Redlight to reevaluate that display. The capture preference applies to window-based filters. Hardware profile effects can reach the panel after screen capture. [Windows hardware display color pipeline](https://learn.microsoft.com/en-us/windows/win32/wcs/display-calibration-mhc)

### Historical Windows VM results

The notification-area packages built from `2d97663` passed interactive tests on Windows 11 Pro 24H2, build 26100.9711. The guest used one Generic Non-PnP Monitor with the Red Hat VirtIO GPU DOD controller, driver 22.7.38.43. These observations predate the current automatic SDR backend selection and HDR implementation.

| Configuration | Observed result |
| --- | --- |
| ARM64 app on ARM64 Windows | The native panel, host and CLI passed. The overlay used by that build changed white to RGB (226, 125, 38). Pause and Quit restored white. |
| x64 app on ARM64 Windows | The same panel and default filter passed under emulation. Requesting the per-display compositor kept the layered filter active. |
| ARM64 per-display compositor on SDR | A changing color patch repainted while the filter ran. Black stayed black, inversion turned white to black, and zero saturation produced RGB (89, 89, 89). With capture exclusion enabled, the tested Windows capture read the original colors. |
| Physical x64 or ARM64 GPU and monitor | The current output paths and restoration still need physical qualification, including SDR gamma, HDR, exclusive fullscreen and multi-monitor docking. |

## Build and verify

The [Windows release runbook](Packaging/RELEASING.md) covers the shared macOS and Windows release, update signing and crash symbols.

The native build requires Swift, the .NET SDK version in the repository’s `global.json`, Visual Studio 2022 or newer with the C++ tools, CMake 3.27 or newer, and the Windows 11 10.0.26100.0 SDK. Run the validation script in PowerShell 7 on the matching host architecture. Supply an external build directory for the SDK outputs and self-contained packages. To update the WinUI dependencies, regenerate both Windows runtime graphs with `dotnet restore Windows/RedlightShell/RedlightShell.csproj --force-evaluate -p:RestoreLockedMode=false -p:Platform=x64`, then verify the changes to `Windows/RedlightShell/packages.lock.json`.

```powershell
.\Windows\Scripts\test-windows.ps1 -Architecture arm64 -BuildDirectory D:\RedlightBuild
```

Quit any running Redlight instance, then run the interactive suite with Windows PowerShell on an unlocked desktop against the packaged shell. It operates a dedicated test profile and exercises UI Automation, IPC, visible color swatches, restoration and relaunch.

```powershell
powershell.exe -NoProfile -STA -File Windows/Scripts/test-product.ps1 -Executable D:\RedlightBuild\package\RedlightShell.exe -Architecture ARM64 -EvidencePath D:\RedlightBuild\product.json
```

Replace the example executable path with the path to the packaged shell. The build script writes each run’s package under `Product/<run-id>` within the build directory. For an x64 package running under emulation, pass `-Architecture x64 -HostArchitecture ARM64`. Use the [physical display procedure](HARDWARE.md) to qualify a GPU and monitor. The [physical product test](PHYSICAL-PRODUCT.md) exercises the packaged app on a real HDR output. The [HDR profile lab](MhcLab/README.md) also supports isolated calibration experiments. The [Mac reference fixtures](Fixtures/README.md) cover the engineering background.

The interactive suite opens the popup by clicking the Redlight icon in Explorer. Pin Redlight in **Taskbar settings → Other system tray icons**, then add `-RequireTrayToggle` to require coverage of a second click while the popup is open. Add `-TrayScreenshotDirectory D:\RedlightBuild\tray` to capture the same controls in light and dark appearance with the filter off.

On a known-capable QA rig with one unmirrored SDR display, add `-RequireDesktopColorTransform` with the native package. Start with the `REDLIGHT_WINDOWS` renderer overrides unset. The harness requires the default warm state to use the desktop-wide color transform and verifies Windows’ independent matrix readback. Run retained tint, explicit compositor and display isolation checks separately. Ordinary physical runs continue to accept applicable fallbacks.

On a dedicated test desktop with no running Redlight instance, run the crash and reconnect check in unelevated Windows PowerShell. It requires the packaged app to select the **Windows desktop-wide color transform** for its active SDR display and to start with a neutral output. The explicit `-TerminateOwnedFixtureProcesses` option lets the fixture terminate only the shell and host it verifies for its temporary profile. The report records Explorer tray recovery, the transform during each interruption, saved levels after **Reconnect**, and neutral output after Settings **Quit**.

```powershell
powershell.exe -NoProfile -STA -File Windows/Scripts/test-crash-reconnect.ps1 -PackageDirectory D:\RedlightBuild\package -EvidencePath D:\RedlightBuild\crash-reconnect.json -TerminateOwnedFixtureProcesses
```

To exercise the SDR overlay path, run the focused suite with the expected tint backend. The focused test disables SDR gamma to isolate the overlay. The DirectComposition tint needs a usable hardware D3D11 adapter. The suite samples swatches, clicks the tray and an overlapping topmost window, toggles capture exclusion, switches the output preference, and verifies desktop restoration after terminating the active host. Use `-ExpectedTintBackend Layered` to verify fallback. Set `REDLIGHT_WINDOWS_GPU_TINT=0` to select the layered tint for a baseline comparison.

```powershell
powershell.exe -NoProfile -STA -File Windows/Scripts/test-product.ps1 -Executable D:\RedlightBuild\package\RedlightShell.exe -Architecture ARM64 -ExpectedTintBackend DirectComposition -TrayFilterOnly -EvidencePath D:\RedlightBuild\gpu-tint.json
```

On an unlocked Windows test desktop, the output test project can exercise the presenter on hardware, through WARP, or with simulated hardware device creation failure. Both GPU checks require a separate topmost process to receive a real mouse click through the tint. WARP is injected by the test assembly. The packaged app uses a hardware device for DirectComposition tint.

```powershell
dotnet run --project Windows/Redlight.Output.Tests -- --gpu-tint-hardware --capture-exclusion
dotnet run --project Windows/Redlight.Output.Tests -- --gpu-tint-warp --capture-exclusion
dotnet run --project Windows/Redlight.Output.Tests -- --gpu-tint-unavailable --capture-exclusion
```

The historical VM report used `Windows/Scripts/compare-tray-snapshots.py` to compare the older arrowed popup with a Mac reference. The current Windows popup uses a rounded rectangle, and fresh captures are needed to calibrate a comparison for its layout.

To test the installer, sign in to a disposable Windows account with no Redlight installation and run the following against the ZIP. The test exercises installation, upgrade, unrelated-file preservation, and uninstall.

```powershell
powershell.exe -NoProfile -File Windows/Scripts/test-install.ps1 -Archive D:\RedlightBuild\Redlight-2.0.0-win-arm64.zip -EvidencePath D:\RedlightBuild\installer.json
```

## Verify the product on a physical Windows PC

The [physical product check](PHYSICAL-PRODUCT.md) runs the packaged app on Windows 11 with the matching native AMD64 or ARM64 architecture. One monitor is sufficient. To build the kit, use Python 3.11 or later and a published product ZIP that supports the `diagnostics` and `self-test` commands and keep its SHA256 sidecar next to it.

```sh
python3 Windows/Scripts/physical/package-physical.py \
  --product-zip ../artifacts/windows/2.0.0/Redlight-2.0.0-win-x64.zip \
  --output ../artifacts/physical
```
