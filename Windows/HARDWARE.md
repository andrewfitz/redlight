# Physical Windows verification

To test the published Redlight product on a physical AMD64 PC with one monitor, use the [product check](PHYSICAL-PRODUCT.md). Build its portable kit from an existing published ZIP and SHA256 sidecar. Run from the repository root and set the product path to the release you want to test.

```sh
python3 Windows/Scripts/physical/package-physical.py \
  --product-zip ../artifacts/windows/2.0.0/Redlight-2.0.0-win-x64.zip \
  --output ../artifacts/physical
```

## Stage 0A physical display lab

Use the ARM64 kit on a physical Snapdragon Windows PC and the x64 kit on a physical AMD or Intel Windows PC. Run the probes on Windows 11 24H2 or newer as a standard user from local PowerShell. The kit is portable and runs offline. Inventory works with one monitor. For paired swatch trials, use two physical monitors in Extend mode and keep a terminal and a static test patch on the second monitor. Leave that monitor untouched during the trials.

These packages contain cross-built executables and macOS reference data. Physical ramp acceptance, isolation, optical output, capture behavior, and restoration still require measurements on both machines. A successful write, matching readback, or modeled result gives no optical measurement.

## Verify and inventory

In PowerShell, run `[System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture`. Choose `redlight-stage0a-arm64.zip` for `Arm64` or `redlight-stage0a-x64.zip` for `X64`. You can also use Windows Settings → System → About → System type. Extract the matching ZIP to a new folder, open PowerShell there, and verify every file in the checksum list before running either probe.

```powershell
Get-Content .\SHA256SUMS.txt | ForEach-Object {
    $expected, $path = $_ -split '  ', 2
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash -ne $expected) {
        throw "Checksum mismatch: $path"
    }
}
New-Item -ItemType Directory -Force evidence | Out-Null
Get-CimInstance Win32_OperatingSystem |
    Select-Object Caption, Version, BuildNumber |
    Out-File evidence\host.txt
Get-CimInstance Win32_Processor |
    Select-Object Name, Architecture |
    Out-File -Append evidence\host.txt
Get-CimInstance Win32_VideoController |
    Select-Object Name, DriverVersion |
    Out-File -Append evidence\host.txt
.\redlight-overlay-lab.exe list | Tee-Object evidence\overlay-list.txt
.\redlight-display-lab.exe list --json | Tee-Object evidence\display-list.json
```

Record connections and monitor settings, including dock or indirect display adapters, resolution, refresh rate, SDR/HDR, Auto Color Management, ICC profile, Night light, panel mode and brightness. DisplayLab records the ICC association status and basic profile and DXGI color metadata where available. Start in SDR with other gamma clients and Night light off. Record any departures. Establish which desktop source is the target and which is the control using both inventories. If two targets share a source, use Extend mode for the isolation run.

## Paired swatches

Use the same external panel and settings for the Mac and Windows references if possible. Show the patch values from `fixtures/manifest.json` on the Mac and measure with Redlight set to each matching target. Record display calibration and Redlight settings. Match the four-by-three grid below and measure at the center of each cell. Use a colorimeter or lock camera position, exposure and white balance. Before applying effects, record limits and units for reference deviation, black lift and near-black separation. Record digital predictions separately from camera or meter readings. If the Mac reference is unavailable, save the Windows measurements and leave the reference comparison untested.

| Row | Column 0 | Column 1 | Column 2 | Column 3 |
| --- | --- | --- | --- | --- |
| 0 | Black | Gray 8 | Gray 16 | Gray 32 |
| 1 | Gray 64 | Gray 128 | Gray 192 | White |
| 2 | Red | Green | Blue | Gray 4 |

Choose the exact GDI name reported by both probes. In each console used for the trial, set the same variable. The example name below must be replaced with the actual target.

```powershell
$target = '\\.\DISPLAY2'
.\redlight-overlay-lab.exe swatches $target 20
```

1. Measure both monitors before applying effects. Recheck the same static control patch during and after each run. End the run if the control changes unexpectedly. OverlayLab closes when the timer expires, or with **Ctrl+Shift+F10** or foreground **Ctrl+C**.
2. For the raw ramp, run the swatches on the target from one terminal. From the other, explicitly opt in to a bounded DisplayLab ramp on that source. Start with identity and run each fixture individually. Check readback, optical response, latency, and the baseline after every run. Reserve inversion and extreme for when the other console and control display are confirmed usable.

   This command explicitly opts in to a gamma write. Substitute the fixture and use a different log file for each attempt.

   ```powershell
   .\redlight-display-lab.exe probe --source $target --ramp fixtures/identity.ramp --hold-ms 10000 |
       Tee-Object evidence\raw-identity.json
   ```

   **Ctrl+C** requests early cleanup in the foreground ramp console. Let cleanup finish and confirm the baseline independently. DisplayLab checks ownership and topology before restoring. Ramp writes require confirmed SDR, with advanced color off, on a local hardware source. An `alreadyPresent` result means the requested ramp was already the baseline. Reserve `--allow-shared-source` for a separate clone trial, since both monitors on a shared source may change. Record skipped configurations as untested, with the reason.

   If a ramp remains active after cleanup, stop the trials. From the control display, reconnect the test monitor or restart Windows, then verify the original calibration before resuming. Keep the probe transcript and record the restoration failure.
3. For overlay-only, confirm the baseline is restored. Use the following starter settings for each target, one command at a time.

   ```powershell
   .\redlight-overlay-lab.exe 'overlay-only' $target 20 250 74 0 0 include
   .\redlight-overlay-lab.exe 'overlay-only' $target 20 250 255 0 0 include
   .\redlight-overlay-lab.exe 'overlay-only' $target 20 191 0 0 0 include
   ```

   The rows are Late, Pure red, and Minimum white point. These settings are initial digital approximations and should be compared to the Mac measurements.
4. For hybrid, select a ramp that visibly took effect on the target. For Late, try Night with the overlay below and coordinate independent timers in separate consoles. For Pure red, try the accepted ramp with the lowest green and blue leakage and tune the amount of red tint. For Minimum white point, try an accepted neutral ramp brighter than the target and tune a black tint. Record the exact settings. If identity is the only accepted ramp, classify the trial as overlay-only.

   ```powershell
   .\redlight-overlay-lab.exe hybrid $target 20 230 131 0 0 include
   ```

5. End both effects, confirm both displays returned to baseline, and preserve the restore transcript. Use read-only inventory and overlay-only trials for HDR, Auto Color Management and indirect displays. Test Night light, third-party gamma clients, or topology and persistence events in separately recorded SDR trials. Re-enumerate after topology changes. Use separate trials for captures and fullscreen coverage. OverlayLab supports `include` and `exclude` capture modes and an optional trailing `--desktop` for tests without swatches. Record cursor, click-through, capture method, and fullscreen gaps.

For modeled patch output, run `.\redlight-overlay-lab.exe predict 0 0 0 0 fixtures/late.ramp`. The final RGB columns give the requested LUT's digital values for the patch. The other overlay parameter combinations can also be modeled.

## Record results

Save one run per architecture, monitor, target, backend and condition. Preserve both inventories, the ramp transcript, patch measurements or fixed-camera photos, and control display observations. Use pass, fail, or untested against the stated limits. Note whether a ramp produced no visible change even when the write succeeded or readback matched.

```csv
run,host_arch,os_build,gpu,driver,source,monitor,condition,backend,target,ramp,alpha,tint_rgb,capture_mode,write_ms,write_result,readback,restore,control_before_during_after,patch,metric,windows_value,mac_value,baseline_value,threshold,result,evidence
```

Record black lift above baseline, separation among Gray 4/8/16/32, green and blue leakage on white and primaries, and any effect on the control display. Keep screenshots for capture tests and optical readings for panel behavior. A completed paired swatch run is one part of Stage 0A. Track broader scope such as contention, clone and multi-adapter behavior, Kelvin calibration and desktop-wide transforms separately in the feasibility report.

## Separate desktop-wide matrix trial

The optional MatrixLab diagnostic comes in its own `redlight-stage0a-matrix-x64.zip` or `redlight-stage0a-matrix-arm64.zip`. Extract the matching add-on in a separate folder and follow its `MATRIX.md`. Start with the read-only `.\redlight-matrix-lab.exe status`. A matrix probe can change every display, including the control display. Schedule it separately from the paired swatches and record its physical results separately.

## Build the two kits

Use the same source snapshot and build configuration for both architectures. Pass the root containing the two native probe builds per architecture. The packager checks each PE machine and the fixture manifest and writes both ZIPs to the external artifacts directory.

```sh
python3 Windows/Scripts/package-display-lab.py \
  --build-root ../native-cross-verification \
  --output ../artifacts
```

To build the separate MatrixLab archives, pass `--matrix` and the build root containing the MatrixLab `aarch64` and `x86_64` directories.

For the Direct3D 11 shader and display-capture experiment, use the separate `redlight-stage0a-gpu-x64.zip` or `redlight-stage0a-gpu-arm64.zip`. Follow `GPU.md` in the archive. The fixture harness exercises WARP and the default D3D adapter. The interactive probes measure whether DXGI Desktop Duplication and Windows Graphics Capture can observe a changing test swatch beneath an excluded window. Use `--gpu` with a build root containing the Redlight.Gpu outputs in `aarch64` and `x86_64` to build the archives.
