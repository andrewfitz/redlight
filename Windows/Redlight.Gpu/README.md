# Direct3D 11 color filter evaluation

The pixel shader applies the Rec. 709-weighted saturation transform before looking up each channel in the Redlight transfer table. The table uses the same 256 samples per channel as the macOS fixtures. Upload the words from the Windows `GammaRamp.Compose` with an identity baseline to an `R16_UINT` texture. Composition accounts for inversion when it builds the lookup table. A live renderer would leave the display calibration in the Windows scan-out pipeline so the shader should receive no copy of the monitor's gamma ramp. The shader targets SDR RGB code values using UNORM texture views.

## Run the offline diagnostic kit

Select the ZIP matching your PC's native architecture and extract it to a local folder. Verify `SHA256SUMS.txt` before running the files from an unlocked Windows desktop with the target output in SDR mode.

```powershell
.\redlight-gpu-tests.exe .\Filter.hlsl .\fixtures
.\redlight-gpu-tests.exe .\Filter.hlsl .\fixtures --hardware
.\redlight-capture-probe.exe
.\redlight-capture-probe.exe --wgc
```

Record the four command outputs, adapter name and driver version, monitor connection, resolution, refresh rate, and Windows build. For multi-display tests, use Extend mode and record which output passed individually.

## Build from source

Build with a Windows-targeting C++ compiler and standard Windows SDK:

```powershell
cmake -S Windows/Redlight.Gpu -B build/gpu -A ARM64
cmake --build build/gpu --config Release
ctest --test-dir build/gpu -C Release --output-on-failure
```

Use `-A x64` for x64 builds. The fixture harness runs all 11 ramps at 100%, 50%, and 0% saturation. It reads back a rendered image containing every grayscale and primary-channel code, comparing each channel to a CPU reference within one 16-bit LUT code. WARP is the default driver. To exercise the default D3D adapter, run:

```powershell
.\build\gpu\Release\redlight-gpu-tests.exe Windows/Redlight.Gpu/Filter.hlsl Windows/Fixtures/generated --hardware
```

Check the adapter name. The Direct3D hardware driver request can still provide a software adapter in a VM.

## Interactive capture probe

Run `redlight-capture-probe.exe` from a local, unlocked Windows desktop. It uses DXGI Desktop Duplication by default. Pass `--wgc` to test Windows Graphics Capture with the system capture indicator enabled. The probe opens two small temporary color swatches per output after capture initializes. It changes the lower swatch while a click-through window marked `WDA_EXCLUDEFROMCAPTURE` covers it, then measures the time until the replacement color appears in the capture. It reads one pixel into memory within the test swatch and writes no images or desktop contents. A capture error, an unverified SDR mode, or a missing swatch fails the probe. DXGI also fails the probe if it reports masked protected content. The overlay and capture objects are scoped to each attempt.

The shader and probe are development targets. A shippable per-monitor filter requires a hardware-backed capture and presentation path with verified feedback exclusion, frame latency, mouse/cursor behavior, topology and session transitions, protected content handling, and restoration. Windows virtual outputs, HDR and protected content require evaluation on representative displays. A successful fixture run verifies digital shader output.
