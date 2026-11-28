# Redlight HDR profile lab

Use this separate lab kit on a physical Windows 11 24H2 or newer PC with an HDR-capable display and driver. The AMD64/x64 kit runs on AMD and Intel PCs. Use the ARM64 kit on a Snapdragon PC. Both tools run offline as a standard user. Generation and validation access files. Profile selection and restoration are performed in Windows Settings.

## Prepare the display and input

1. Use a dedicated test account and target monitor. Put PowerShell and Windows Settings on a second monitor in Extend mode. Record the target's model, connection, port, picture mode, brightness, local dimming and Windows HDR setting. Keep the control monitor in a fixed state.
2. Obtain a measured RGB/XYZ ICC v2 or v4 MHC2 profile for this exact panel, HDR mode, and settings. Use a colorimeter or spectroradiometer and a characterization workflow that exports an MHC2 ICC profile with an identity hardware transform. The template must contain measured RGB primaries, white point, and min, peak and max full-frame luminance. Use the brightest OS-controlled backlight setting for an internal panel. Record the instrument, measurement method, profile origin and file hash. Windows gives MHC ICC metadata precedence over EDID and graphics-driver metadata. [Microsoft MHC pipeline](https://learn.microsoft.com/en-us/windows/win32/wcs/display-calibration-mhc)
3. Confirm that the template is the target's existing HDR/EXTENDED default and keep a separate copy. Use a known baseline profile with an explicit default so you can select it again. The generator preserves the measured colorants, white point, chromatic-adaptation and transfer-curve tags, and ST.2086 luminance. If it rejects the template, obtain a compatible characterization before proceeding. Use the Little CMS fixtures for offline tests only.
4. Choose a measured neutral calibration curve or a small controlled perturbation of identity for the first optical trial. Enter 2 to 4096 uniformly spaced samples, one normalized decimal value per line, starting at 0 and ending at 1. Values must be nondecreasing. These are wire-format code values after the signal's transfer function. They are independent of the macOS and SDR gamma fixtures. Start with the included identity curve as a control.

Run from the extracted kit folder.

```powershell
Get-Content .\SHA256SUMS.txt | ForEach-Object {
    $expected, $path = $_ -split '  ', 2
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash -ne $expected) {
        throw "Checksum mismatch: $path"
    }
}

.\redlight-mhc-lab.exe generate .\panel-measured.icc .\identity-ramp.txt .\Redlight-HDR-Lab-Identity01.icc
if ($LASTEXITCODE -ne 0) { throw "Profile generation failed" }
.\redlight-mhc-lab.exe validate .\Redlight-HDR-Lab-Identity01.icc
if ($LASTEXITCODE -ne 0) { throw "Profile validation failed" }
Get-FileHash .\panel-measured.icc, .\Redlight-HDR-Lab-Identity01.icc -Algorithm SHA256
```

Use a fresh output name for each run. Validation checks the lab format and luminance ordering. The measured provenance, panel match, Windows association and optical response are separate checks.

## Associate, measure and restore

1. Enable HDR on the target. Capture a new inventory with `.\redlight-display-lab.exe list --json | Tee-Object .\before.json`. Identify the target with Windows Display **Identify**, the monitor's friendly name and device path in the inventory. Require `colorMode: hdr`, a local physical path and `cloneCount: 1`. Query the target's two Windows defaults using its `targetAdapterLuid` and `sourceId` fields. Repeat for the control monitor and record the results. Use fresh IDs after any topology event.
   ```powershell
   $panel = (Get-Content -Raw .\before.json | ConvertFrom-Json).displays |
       Where-Object { $_.gdiSource -eq '\\.\DISPLAY2' }
   if (@($panel).Count -ne 1 -or $panel.colorMode -ne 'hdr' -or $panel.cloneCount -ne 1) {
       throw "Identify a single active HDR source in Extend mode"
   }
   .\redlight-mhc-lab.exe status $panel.targetAdapterLuid $panel.sourceId |
       Tee-Object .\before-profile.txt
   if ($LASTEXITCODE -ne 0) { throw "Profile association query failed" }
   ```
   Replace the example GDI source with the identified target. Record the scope and the exact named EXTENDED baseline. The command queries Windows Color System defaults. An HRESULT records an unsuccessful query and cannot establish a profile association. [Microsoft Advanced Color profile subtypes](https://learn.microsoft.com/en-us/windows/win32/wcs/advanced-color-icc-profiles)
2. Start recording the meter reading of a stable HDR midgray patch and the control display. In **Settings → System → Display → Color profile**, select the identified target while HDR is active. Screenshot the pretrial profile list and current default. Use **Add profile** with the generated ICC. If needed, select the new entry and choose **Set profile**. Record the time of each action because adding a profile may change the default. Start with the identity candidate and restore it before any nonidentity candidate. [Microsoft color profile settings](https://support.microsoft.com/en-us/windows/hardware/display-graphics/change-display-brightness-and-color-in-windows)
3. Requery both monitors. Require the candidate's filename as the target EXTENDED default with the recorded scope, and compare STANDARD and control defaults to baseline. If association is missing, only STANDARD changes, the scope changes unexpectedly, or another display is affected, restore immediately and record the attempted result. An EXTENDED association proves selection. Establish optical effect separately from the meter trace.
4. With HDR active on the same target and from the same account, select the recorded baseline profile and choose **Set profile**. Remove only the entry named for the disposable profile from the target's list. Requery both displays and compare against baseline. Confirm the old meter reading and the absence of the disposable association. If the target becomes unreadable, use Settings on the control display. If the target was disconnected or HDR disabled, reconnect the same panel and reenable HDR before restoring. Stop the matrix when restoration cannot be confirmed. [Microsoft color profile settings](https://support.microsoft.com/en-us/windows/hardware/display-graphics/change-display-brightness-and-color-in-windows)

Run HDR off/on, dock and undock, sleep and resume, user switching and a second color-management client as independent trials. Reidentify the target and check both defaults after each event. If another client changed the default to a different profile, record the change and remove only the lab association before coordinating baseline restoration. Record Windows association latency from the setting action to the first confirmed query, optical latency from the meter or fixed-exposure recording, and whether the HDR application needed to be reopened. Report missing observations as untested.

```csv
run,arch,build,gpu,driver,account,panel,connection,hdr_mode,condition,profile_scope,baseline_extended,candidate,association_ms,optical_ms,patch,baseline_nits,active_nits,restored_nits,baseline_xy,active_xy,restored_xy,control_observation,restore_result,result,evidence
```

## Build and test

From the repository root with the .NET 10 SDK:

```powershell
dotnet run --project Windows/MhcLab.Tests/MhcLab.Tests.csproj
dotnet publish Windows/MhcLab/MhcLab.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true
```

For Snapdragon use `-r win-arm64`. The tests use Little CMS-built ICC display envelopes with independently authored MHC2 payloads. Their luminance values are fabricated test data. The source generator is in `Windows/MhcLab.Tests/Fixtures`.
