# Stage 0A Mac gamma ramp fixtures

From the repository root on macOS, regenerate the reference files with:

```sh
REDLIGHT_WINDOWS_RAMP_FIXTURES="$PWD/Windows/Fixtures/generated" \
  swift test --filter WindowsRampFixtureTests
```

Set `REDLIGHT_WINDOWS_RAMP_FIXTURES` to an absolute directory to export elsewhere. With the variable unset, the test checks the fixture data in memory. The export uses the production `GammaTableComposer`, all five values from `Preset.defaults` after the app's slider quantization, and the app's minimum white point. It assumes identity display calibration and performs no display I/O.

Each `.ramp` is exactly 1,536 bytes. The 256 red, 256 green, and 256 blue samples are contiguous channel arrays of little-endian unsigned 16-bit words. Each composer sample is clamped to [0, 1], scaled by 65,535, and rounded to the nearest word with ties rounded up. The identity and Day tables intentionally match. Pure red uses full white point with zero color intensity. Inverted Late uses Late's settings with input inversion. The extreme table is a synthetic three-channel step from 0 to 65,535 at index 128 for the driver-rejection probe.

The manifest records the inputs delivered to the composer and expected digital output for each RGB patch. Each input component is the corresponding channel's ramp index. These output codes characterize the requested LUT. Optical output also depends on the display and system color pipeline.

Run `dotnet run --project Windows/Redlight.GammaTests --configuration Release` to compare all ten production-composer ramps byte for byte and test calibrated composition, ownership, and recovery after a process exit before or after a simulated gamma write. On Windows the suite also checks the native session identifier, DPAPI protection, and atomic journal replacement without modifying any display.
