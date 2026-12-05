# Stage 0A fullscreen matrix probe

MatrixLab calls the Windows Magnification API to test one desktop-wide color effect. It does not change display settings, calibration LUTs, cursor visibility, zoom, or registry values. It is independent of DisplayLab and OverlayLab.

## Run the offline executable

Extract the archive matching your native Windows architecture and verify its included checksums. Open PowerShell in the extracted folder.

```powershell
$matrix = (Resolve-Path '.\redlight-matrix-lab.exe').Path
& $matrix status
```

## Build from source

With Visual Studio C++ tools and Windows SDK 26100 or newer, run from the repository root. Set the build directory to lab storage.

```powershell
$build = 'D:\redlight-lab\matrix-arm64'
cmake -S Windows/MatrixLab -B $build -A ARM64
cmake --build $build --config Release
ctest --test-dir $build -C Release --output-on-failure
$matrix = Join-Path $build 'Release\redlight-matrix-lab.exe'
& $matrix status
```

Use `-A x64` in a different directory on a native AMD64 host. On macOS, omit `-A` to build and run the portable matrix and restore-policy tests only. MatrixLab loads Magnification.dll from the Windows system directory and requires the fullscreen entry points.

With no arguments the program prints help. `status` initializes the API and reads the current matrix and preflight state without calling the setter. Keep the stdout transcript and exit code. For a timed run, first verify in Windows Settings that Magnifier, Color filters, and Contrast themes are off. Close third-party apps that change desktop colors. Start on a lab system where you can sign out if necessary. The 50% desaturation matrix preserves the modeled black, white, and neutral levels and reduces primary saturation.

```powershell
& $matrix probe --desktop-wide --accessibility-off 1500
$LASTEXITCODE
```

Use an interactive local console. The mandatory duration accepts 250 to 5,000 milliseconds. Ctrl+C or Ctrl+Break ends the hold early and attempts restoration. A console-close signal also requests restoration, subject to the OS shutdown deadline. Wait for the transcript before closing the console.

| Exit | Meaning |
| --- | --- |
| 0 | Status read identity and passed preflight, or the trial verified apply readback and the final baseline. |
| 2 | Refused before applying. The output gives the reason. |
| 3 | The requested effect was not verified and the baseline was observed at cleanup. |
| 4 | The baseline could not be verified after the attempt. A different matrix or unknown desktop is left alone. |

The transcript records the baseline, apply readback, pre-restore readback, final matrix, cancellation or timeout, and restore result when available. Observe the result separately. Matching readbacks do not establish optical output.

## Limits and physical verification

The probe requires a native x64 or ARM64 process, Windows 11 24H2 or later, the active local input desktop, and confirmed SDR with Advanced Color inactive on every active path. It refuses a nonidentity matrix, active or unknown zoom, a running Magnifier process in the session, high contrast, and an active or unreadable Color filters indication. The Color filters check reads the current user's commonly used `ColorFiltering\Active` value. This is an undocumented best-effort indication. The explicit flag records operator confirmation because Windows exposes neither a supported comprehensive Color filters state query nor a list of applications that own the fullscreen matrix. No automated check can rule out a competing app with an identity matrix or an app starting just after preflight.

The matrix is one last-writer-wins desktop slot. Cleanup compares all 25 coefficients and verifies the active desktop before restoring the identity baseline read at startup. The API exposes neither an owner token nor an atomic compare-and-set. Matching the requested matrix is therefore a best-effort ownership check, and another writer can intervene between readback and restoration. If the apply API reports failure, the probe cannot claim ownership even when the changed state matches its request. It reports exit 4 if it cannot verify the baseline. A crash, forced termination, blocked native call, secure desktop transition or sign-out can prevent cleanup. The OS documentation does not guarantee restore on process death. The tool provides no force reset. If the selected effect persists, stop the trial and confirm Settings and visible baseline on the lab system after signing out and back in before continuing.

Record both displays with fixed exposure or a colorimeter. Compare the untreated swatches, MatrixLab alone, and MatrixLab during a bounded DisplayLab ramp on a single output. Record cursor, captures by method, protected surfaces and fullscreen behavior separately. To characterize coexistence, verify `status` refuses or records the state with Magnifier and Color filters enabled separately. Do not run a write trial with either accessibility feature active. Use a separate disposable lab session for any intentional forced termination study, record visible state and read-only status after termination, and confirm normal baseline before any further trials. [Magnification API overview](https://learn.microsoft.com/en-us/windows/win32/winauto/magapi/magapi-intro) · [Fullscreen matrix set](https://learn.microsoft.com/en-us/windows/win32/api/magnification/nf-magnification-magsetfullscreencoloreffect) · [Fullscreen matrix readback](https://learn.microsoft.com/en-us/windows/win32/api/magnification/nf-magnification-maggetfullscreencoloreffect)
