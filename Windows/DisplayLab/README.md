# Redlight Display Lab

A Windows 11 24H2 display inventory and bounded SDR ramp probe. Build with CMake 3.24+, Visual Studio 2022 C++ desktop tools, and the Windows SDK 10.0.26100 or later. Install the Visual Studio ARM64 C++ build tools to build for ARM64.

```powershell
cmake -S Windows/DisplayLab -B out/display-lab-x64 -G "Visual Studio 17 2022" -A x64
cmake --build out/display-lab-x64 --config Release
ctest --test-dir out/display-lab-x64 -C Release --output-on-failure

cmake -S Windows/DisplayLab -B out/display-lab-arm64 -G "Visual Studio 17 2022" -A ARM64
cmake --build out/display-lab-arm64 --config Release
ctest --test-dir out/display-lab-arm64 -C Release --output-on-failure
```

Run each test binary on a matching machine. CTest uses a fake ramp endpoint. On non-Windows hosts the CMake project builds and tests just the portable fixture parser and cleanup logic.

```powershell
$lab = './out/display-lab-x64/Release/redlight-display-lab.exe'
& $lab list --json
& $lab capabilities --json
```

Both commands return the same read-only inventory. The inventory lists active DisplayConfig targets, connector types, source and target identifiers, clone groups, color mode, and DXGI metadata where a single output can be matched by desktop source and adapter LUID. Driver version and some other fields can be unavailable. A device path is the preferred Windows key. The fallback key is session-scoped, and adapter LUIDs, GDI source names and clone groups can change. EDID manufacturer and product IDs are model-level hints and can be shared by identical panels. Windows keys are independent of macOS display IDs.

`dxgi.chromaticity` reports the driver-provided CIE x/y coordinates for red, green, blue, and white, with `null` for missing or invalid coordinate pairs. Drivers may report default color-space values. `profileAssociation` reports the GDI source's associated profile status, file size, and basic ICC v2/v4 header fields where readable. A profile can lack an ICC identifier or use a different format. The JSON omits the profile path, filename, timestamps, and descriptive tags. Clone members share the source-level association. Record both fields with fixed-exposure or colorimeter observations when comparing Kelvin targets across panels. Neither the nominal white point nor the profile association establishes measured Kelvin or proves which calibration is active in every Windows color mode. [DXGI output descriptor](https://learn.microsoft.com/windows/win32/api/dxgi1_6/ns-dxgi1_6-dxgi_output_desc1) · [ICC.1 specification](https://www.color.org/specifications/ICC.1-2022-05.pdf)

`system.processArchitecture` reports the compiled executable architecture. `system.nativeArchitecture` reports the native Windows architecture. The two raw machine codes from `IsWow64Process2` appear as `wow64ProcessMachine` and `wow64NativeMachine`, or as `null` if the query fails. A raw process machine code of zero can also occur when Windows on ARM runs an x64 executable.

`unverified` means the output is eligible for an SDR probe based on inventory alone. `noHardwareRamp` is reported for recognized indirect, virtual, Miracast, or non-console outputs. Missing identifiers, unknown connectors, and HDR, wide-color, or unknown color mode block a probe. Clone targets use the same GDI source. Use the source name or display key from inventory as the selector.

```powershell
& $lab probe --source '\\.\DISPLAY2' --ramp '<fixture-file>' --hold-ms 3000
& $lab probe --display '<key-from-list>' --ramp '<fixture-file>' --hold-ms 1000 --restore
```

Probe requires an explicit selector and a 1536-byte fixture containing 256 little-endian unsigned 16-bit samples each for red, green and blue, in that order. Restoration is always attempted when applicable. A known SDR clone group requires `--allow-shared-source` and the single write affects the entire source. The probe never uses a system-wide GDI device context. One lab probe can run at a time per Windows session.

Use an external SDR test display with a separate usable recovery display when trying extremes or inversion. Keep the operating terminal on the recovery display. The default hold is 3000 ms and `--hold-ms` accepts 100–15000 ms. I/O and driver calls can extend total run time. Ctrl+C or Ctrl+Break ends the hold and proceeds to cleanup. Keep the terminal open until the JSON result arrives. If a force-kill, crash, sign-out, or shutdown interrupts the process, its cleanup may never run. If a probe leaves an unusable ramp, use the unaffected screen to stop the experiment, disconnect/reconnect the tested display or restart Windows, and verify the current Windows or vendor calibration before continuing.

The probe captures a readable baseline and checks the active desktop, topology, display modes, and ICC association/file metadata before writing and again before attempting restore. It writes the baseline back only when live readback still matches the exact requested ramp. An already-restored baseline is left alone. A third ramp, including a possible quantized or partially applied request, is left untouched since the probe cannot distinguish it from another calibration client's write. A changed context or readback failure can also leave a changed ramp. GDI has no atomic compare-and-restore primitive, so another client can still win a race in the interval between the checks and the write. The lab does not make registry changes or write an ICC profile.

The JSON result includes the API return values, write latency, apply and restore status, and each available 768-element ramp in fixture channel order. `visibleOutput` is always `unmeasured`. Observe the display independently with fixed-exposure video or a colorimeter. Matching readback can coexist with absent optical change, and GDI can report success for a rejected ramp. [Microsoft GDI gamma ramp documentation](https://learn.microsoft.com/windows/win32/api/wingdi/nf-wingdi-setdevicegammaramp)

| Exit | Meaning |
| --- | --- |
| 0 | Inventory succeeded, or the requested ramp matched and the baseline was preserved/restored |
| 2 | Invalid arguments or fixture |
| 3 | Display/setup error, write error, or unverified apply |
| 4 | Restore skipped for safety or could not be verified |
| 130 | Cancelled, with no unresolved restore issue |
