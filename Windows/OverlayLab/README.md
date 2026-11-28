# Stage 0A overlay and swatch probe

OverlayLab draws solid RGB patches on a selected Windows desktop source and can place a single constant-alpha tint above them. It provides a reproducible pattern for comparing the Mac reference, raw ramps, overlay-only, and hybrid output. The executable starts with help and requires an exact GDI source name, an explicit duration, and explicit tint and capture settings for a visible overlay.

## Build

Run from the repository root with a Windows SDK and Visual Studio C++ tools installed. Set the build directory to the designated external lab storage on that host.

```powershell
$build = 'D:\redlight-lab\overlay-arm64'
cmake -S Windows/OverlayLab -B $build -A ARM64
cmake --build $build --config Release
ctest --test-dir $build -C Release --output-on-failure
$overlay = Join-Path $build 'Release\redlight-overlay-lab.exe'
```

Use a separate build directory and `-A x64` for AMD64. Run each executable natively on its corresponding architecture. On macOS, the same CMake project builds the read-only prediction CLI and CTest cases without Windows SDK dependencies.

## Run the four conditions

```powershell
& $overlay list
$display = '\\.\DISPLAY2' # Replace with the exact GDI name from list and DisplayLab.
& $overlay swatches $display 20
& $overlay 'overlay-only' $display 20 250 74 0 0 include
& $overlay hybrid $display 20 230 131 0 0 include
```

The swatch grid fills the selected source rectangle. Rows and columns are zero-based in CSV output. Measure at each cell center. All patches are unlabeled so neighboring text does not affect dark measurements.

| Row | Column 0 | Column 1 | Column 2 | Column 3 |
| --- | --- | --- | --- | --- |
| 0 | Black | Gray 8 | Gray 16 | Gray 32 |
| 1 | Gray 64 | Gray 128 | Gray 192 | White |
| 2 | Red | Green | Blue | Gray 4 |

1. For the Windows baseline, run `swatches` on the intended monitor and confirm the second monitor remains unchanged. Use the same exact RGB patches on the Mac, preferably with the same external panel and settings.
2. For the raw-ramp trial, show `swatches` and apply the target fixture through the independent DisplayLab CLI on the same source. Run both commands from separate consoles using the same `$display`. Start OverlayLab first and take readings only during the overlapping interval.

   ```powershell
   # Console 1
   & $overlay swatches $display 30
   # Console 2
   & $displayLab probe --source $display --ramp Windows/Fixtures/generated/late.ramp --hold-ms 15000
   ```
   Retain the ramp apply, readback, and restore logs.
3. For overlay-only, start with a restored ramp and run `overlay-only`. Example alpha and tint code values appear below. These initial values aim near white-endpoint targets under the simple compositing model. They do not calibrate the display.
4. For hybrid, identify a ramp that is visibly accepted on the selected output. Apply it with DisplayLab while running `hybrid` on that same source. Enter both exact settings in the measurement record. The label `hybrid` records the intended condition. It makes no LUT calls and cannot confirm the other process applied anything. If a candidate ramp clips a channel below the target, the overlay cannot recover it. If an identity ramp is the only accepted candidate, record that result as overlay-only.

| Target | Example overlay-only `alpha r g b` | Hybrid starting point |
| --- | --- | --- |
| Late | `250 74 0 0` | Try a visibly accepted Night ramp with `230 131 0 0` for deeper green suppression, then test a black tint with `109 0 0 0` to quantify the black lift tradeoff. |
| Pure red | `250 255 0 0` | Start with the accepted ramp with the strongest red endpoint and lowest green and blue leakage. Vary alpha with `255 0 0` tint and record any red endpoint shortfall. |
| Minimum white point | `191 0 0 0` | Start with an accepted neutral ramp above the target brightness if one was found. Use black tint and adjust alpha against the Mac measurement. |

A positive timer from 1 to 60 seconds is mandatory. **Ctrl+Shift+F10** closes the probe early. **Ctrl+C** also stops a foreground console run. If the UI thread cannot close within one second after the timer expires, a watchdog terminates the process. The settings live in process-owned windows. Process exit or termination removes both windows. Display mode and DPI notifications end a run. Re-enumerate after any topology change. DisplayLab owns its own LUT restoration and needs its own bounded run.

## Record conditions and results

Save each CLI transcript with display identity, connected monitor list, source rectangle, Windows build, processor architecture, GPU and driver, HDR and Auto Color Management state, panel mode and brightness, probe build, requested capture setting, and instrument or camera settings. Enumerating a source on a cloned desktop identifies the shared desktop coordinates. Test clone behavior separately from two independent extended outputs.

Before applying any effect, record the pass limits for white and primary patch deviation from the Mac, black lift above baseline, and separation between black and near-black patches. Specify the units and measurement uncertainty. If using a camera, lock exposure and white balance, use RAW where available, and keep position, illumination, and panel settings fixed. Preserve separate photographs for each condition. Screenshots can characterize capture cases. Use optical readings to characterize panel output.

One row per patch per condition can use these columns:

```csv
run_id,host_arch,os_build,gpu,driver,source_name,display_id,display_mode,backend,target,lut_fixture,alpha,tint_r,tint_g,tint_b,capture_mode,swatch,row,column,metric,observed_value,mac_reference_value,baseline_value,threshold,result,evidence_file
```

Use multiple rows when reporting luminance and chromaticity for the same patch. Record black lift relative to baseline, near-black separation at 4/8/16/32, and leakage on white and individual primaries. Compare the same static second-monitor patch before and during each run. For interaction and coverage use `--desktop` after the capture argument to omit the swatch window. Move the cursor between displays, exercise click-through and borderless or exclusive fullscreen, and observe capture under `include` and `exclude` using the same capture entry point. Record results by capture method and full-screen mode.

## Predict digital output

```powershell
& $overlay predict 250 74 0 0 > late-overlay-only-model.csv
& $overlay predict 0 0 0 0 Windows/Fixtures/generated/late.ramp > late-reference-model.csv
& $overlay predict 230 131 0 0 Windows/Fixtures/generated/night.ramp > late-hybrid-model.csv
```

For each channel, the model rounds `((255 - alpha) * input + alpha * tint) / 255` to the nearest 8-bit code. Its optional 1,536-byte fixture assigns each modeled code the corresponding 16-bit value from the requested output LUT, assuming the LUT runs after the overlay. With no fixture, the final columns use the identity ramp. The outputs expose the modeled black lift and shadow compression of a red tint, and the zero black offset of a black tint. Actual composition, driver state, calibration and HDR can change the digital and optical response.

The popup is topmost and nonactivating on the composed Windows desktop. The overlay passes pointer clicks through. Windows may render the hardware cursor above the tint. Exclusive fullscreen, secure desktop, protected video, and shell surfaces may follow different composition paths. `exclude` uses and checks `WDA_EXCLUDEFROMCAPTURE` on the tint window and exits if Windows rejects or reports a different affinity. Actual capture behavior depends on the capture method. HDR and SDR are separate test conditions. This probe does not set either mode. [Microsoft layered window documentation](https://learn.microsoft.com/windows/win32/winmsg/window-features) · [Microsoft display affinity documentation](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity)
