# Redlight physical Windows product check

On a physical PC with Windows 11 24H2 or newer, choose the kit that matches the PC. Use the `win-x64` kit on an AMD64 PC and the `win-arm64` kit on an ARM64 PC. Extract it to a local folder and keep the bundled product ZIP and SHA256 sidecar next to the scripts. One monitor is sufficient. Use the local, unlocked desktop with Night light and other screen filters off. Note the monitor model, connection, HDR and Night light settings before testing. If Redlight is running, open its tray icon and select **Settings → Quit**, then double-click `Run-Redlight-Physical-Check.cmd`. The window stays open to show the result.

The launcher offers SDR tests when every active display is reported as SDR. To test HDR, turn on **Use HDR** in **Settings → System → Display** before starting the launcher. Choose the monitor and test by number. The temporary Windows profile check asks you to type `YES` before it can change a profile. The launcher also offers eligible HDR fallback tests that leave profiles unchanged, and separately asks whether to record visual observations. Use `0` or press Enter at a menu to skip. The launcher does not switch Windows HDR on or off.

Use a non-elevated session for the launcher and manual commands. The Redlight host rejects administrator tokens. On a test PC configured to give administrators their full token at sign-in, use a standard-user account. To run the check manually, open Windows PowerShell in the extracted folder.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1
```

The launcher verifies the published product ZIP checksum and requires the PC, Windows PowerShell process, and packaged executables to match the kit architecture. It then runs the portable app in a temporary settings profile. Windows PowerShell uses the execution policy override for this process only. Stay at the PC and leave the mouse and keyboard idle while the test drives the real Redlight window and swatch. The test temporarily warms, dims or inverts the desktop as it exercises supported capabilities, then checks restoration on pause, Peek, Off and Quit. It also checks native execution, CLI and window controls, persistence across restarts, and the live CLI diagnostics and self-test. The runner leaves the installed app and its preferences alone. Relaunch your normal copy when the checks finish.

The product report includes Windows GPU engine counters during five seconds of active and disabled idle time and during the Manual slider exercises. Each engine row reports its own busy time and utilization for the host, shell, or session desktop window manager. The desktop manager includes composition for other apps in the session. Only engine instances present at both ends of the workload have a measured interval. When the driver exposes no usable counters the report marks the measurement unavailable. [Windows GPU engine accounting](https://devblogs.microsoft.com/directx/gpus-in-the-task-manager/)

With two or more eligible extended SDR outputs, the harness pairs the primary display with the first qualifying secondary display. It checks digital swatches and available per-source gamma readback at baseline, with tint on the primary, after disabling tint, and after Quit. With hardware gamma active, the primary ramp must change and the secondary ramp must remain at baseline. With a window-based renderer, the primary swatch must visibly change. If the secondary driver does not expose a ramp during a hardware gamma test, the report marks isolation as unverified. If the harness cannot confirm a qualifying display pair, it records the check as skipped. [Windows gamma ramp readback](https://learn.microsoft.com/en-us/windows/win32/api/wingdi/nf-wingdi-getdevicegammaramp)

To test the experimental per-display compositor on this machine, run a separate pass after the default run completes and the desktop looks normal.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -Backend MonitorCompositor
```

The default pass records the backend selected by the packaged app. To require the retained GPU tint, run a separate `GpuTint` pass. This pass requires the DirectComposition backend and checks the desktop swatches, physical clicks through the tint, tray stacking, capture exclusion and switching between backends.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -Backend GpuTint
```

Run the layered tint pass with the same package, monitor, and desktop settings to compare the same CPU and GPU counter phases. This pass disables DirectComposition tint and leaves the per-display compositor available for saturation and inversion.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -Backend Layered
```

The terminal prints the run folder under `%LOCALAPPDATA%\Redlight-Physical-Evidence`. The printed `Redlight-results-…zip` bundles `inventory.json`, `product.json` and any failure report. These records include local display and process details. The run retains the extracted package under `package` so a cleanup failure leaves the exact binaries available. After the test has quit, you can omit that subfolder when sharing evidence. Add a text file with the monitor details and what you saw before, during and after the run. If the desktop looks wrong after a failure, keep the evidence, open Redlight from its tray icon and choose **Quit** in Settings, and restart Windows if the effect remains. Confirm the baseline before retrying.

A pass covers the tested portable package, native architecture, OS, graphics driver, and desktop configuration. Installer and update behavior require separate tests. The SDR swatch samples digital desktop pixels and, where applicable, gamma readback. Mark visible tint and restoration from your own observations. An optical match to macOS requires panel measurements. Other display configurations, hot-plug, exclusive fullscreen, protected video and other capture paths need their own trials.

## Optional SDR sleep and wake check

After selecting an SDR test in the double-click launcher, answer `Y` to include sleep and wake. For a direct PowerShell run, use `-ExerciseSleepWake`. When the console prompts, select **Start → Power → Sleep**, wait for the PC to sleep, then wake and unlock it. Press Enter in the console after returning. If Windows does not offer Sleep, enter `S` to skip.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -ExerciseSleepWake
```

The report requires fresh, paired Windows kernel power events for traditional standby or Modern Standby before it checks recovery. It compares the host, settings, display output and active readback before and after the transition. If Windows supplies no matching events, `product.json` marks wake unverified. The standard Quit check then verifies restoration. A Modern Standby event pair identifies a Windows standby session. Measuring time in the lowest hardware power state requires separate instrumentation. [Windows Modern Standby](https://learn.microsoft.com/en-us/windows-hardware/design/device-experiences/modern-standby)

## Compare a per-user installation with the kit

The double-click launcher includes a read-only comparison with the current user’s installed copy. If you use PowerShell directly, add `-ObserveInstallation` to include the same comparison. The kit also works on a PC that has only used the portable app.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -ObserveInstallation
```

`installed-observation.json` in the results ZIP reports whether the current user’s setup registration identifies the expected Redlight product, the canonical `%LOCALAPPDATA%\Programs\Redlight` directory and the kit’s version. It compares SHA-256 hashes of `Redlight.Host.exe`, `RedlightShell.exe`, `redlight.exe`, `Redlight.Host.dll`, `RedlightShell.dll`, `Redlight.Engine.dll`, `Redlight.Output.dll`, `Redlight.Updates.dll`, and `SHA256SUMS.txt` with the checksum-verified extracted kit. It also verifies the PE machine fields of the three EXEs against the kit architecture. The observation can report `match`, `missing`, `mismatch` or `inaccessible`. It does not start the installed app, edit its registration or preferences, or change the portable test’s outcome.

This comparison checks registration and the sampled files. A matching manifest does not rehash the files it lists. The portable test still exercises the extracted copy. Testing the setup wizard, remaining installed files, and the installed app’s runtime behavior requires separate evidence.

## Optional Setup lifecycle check

Use a fresh disposable standard Windows account on the physical PC. Keep the desktop unlocked. If you already installed or used Redlight in your normal account, run this check from a different account and leave your normal copy and settings in place.

Download the standalone Setup EXE and its `.sha256` sidecar for the same architecture and build as the kit. Put those two files in the extracted folder beside the product ZIP and its checksum. Open native Windows PowerShell in that folder and run the following command. This example uses x64. On ARM64, use the `win-arm64` archive and Setup names. Use the exact file names from your build, including `-unsigned` when supplied.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\test-install.ps1 -ManualPhysical -Archive .\Redlight-2.0.0-win-x64.zip -SetupExe .\Redlight-2.0.0-win-x64-setup-unsigned.exe
```

The check verifies both checksums and confirms that Setup embeds the exact kit ZIP. It stops if it finds an existing per-user installation, Redlight settings, registration or active Redlight process. When prompted, type `TEST SETUP` to approve installing, reinstalling and removing the fixture. Press Enter to decline. The automated check uses the standalone Setup EXE in silent mode, then opens the installed app and tests running-host reinstall, registered ordinary and quiet uninstall, and interruption recovery. It uses temporary test settings and restores the user PATH. The terminal prints the separate `Redlight-installer-…json` evidence file. Keep it with your portable results ZIP.

To use the visible installer outside the test, double-click the standalone Setup EXE. The lifecycle test needs the account to be empty when it starts.

## Record Windows panels and the Redlight tray menu

When the double-click launcher asks whether to compare filtering, enter `Y`. Add `-ObserveWindowsSurfaces` to an SDR or HDR PowerShell command for the same prompts. This uses the isolated portable run and does not take screenshots.

First open each panel on the indicated monitor with Redlight off. Click the Redlight icon to open its tray menu. You may need to open **Show hidden icons** first. Compare the background behind the Redlight title and press Escape to close the menu. Close each Windows panel before returning to the console. Enter `seen` to confirm that you saw a neutral appearance or `skip` if the surface appeared on a different monitor or you could not tell. After the harness verifies a warm effect and its backend on the same monitor, it asks only about the surfaces you marked `seen`. Enter `pass` if a surface visibly warmed or dimmed, `fail` if it did not, or `skip` if uncertain. Pressing Enter is a skip.

`product.json` records the monitor, backend and each answer in `windowsSurfaces`. These are operator observations. A surface can stay unchanged even when the automated test verifies Redlight output and restoration. This is possible with a window-based fallback. Let the harness finish and verify restoration before changing Windows HDR settings. If you interrupt the test, leave the display connected and allow cleanup to finish.

The report keeps the automated result in `passed` and the combined verdict in `qualificationStatus`. A surface you mark `fail` fails this qualification after teardown and evidence bundling. Skipped or incomplete observations are reported as partial qualification and do not imply a visual pass.

On a duplicated SDR desktop, the launcher asks which screen you can inspect. Choose one identifiable screen, or select all only if you can see every duplicate during each neutral and warm comparison. The report lists the complete duplicate group and the screens you selected. An observation from one screen covers only that screen.

## Opt-in HDR check

Use the extracted kit with **Use HDR** enabled in Windows Settings for the monitor you want to qualify. Use an extended desktop if another monitor is attached, keep Night light and other screen filters off, and quit Redlight. The double-click launcher shows the available monitor and test choices. To run the checks directly from PowerShell, read the monitor list first. This command only queries Windows.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -ListHdrDisplays
```

Pick one source reported as `hdr` and replace `\\.\DISPLAY1` with that source below. The selected monitor must have a usable MHC2 pipeline and be configured to use current-user Windows color profiles. The test uses your existing compatible HDR calibration as its baseline. Windows driver calibration is also supported when neither the user nor the system scope has a named EXTENDED default. Existing STANDARD profiles for SDR stay in place. Resolve any pending recovery from a previous Redlight HDR run before starting.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -HdrDisplay '\\.\DISPLAY1' -AllowTemporaryHdrProfile -ObserveHdr
```

`-AllowTemporaryHdrProfile` authorizes the packaged app to temporarily install and select generated HDR profiles on the selected target. The test uses an isolated Redlight settings directory and snapshots the exact Windows profile selection before starting. Keep the display connected and leave its Windows color-profile settings alone. Change **Use HDR** only when the optional mode recovery check prompts you.

For the visual prompts, open the included `HDR-Reference.png` in an HDR-capable viewer on the selected screen. Verify that the viewer is presenting HDR. You can substitute a known HDR test pattern and record the viewer and content in the prompt. The bundled 16-bit scene uses full-range Rec.2020 RGB and ST 2084 PQ. The upper row contains neutral patches encoded at 0, 1, 20, 100, 203, 400, 600, and 1000 cd/m² from left to right. The lower row contains saturated and mixed-color patches. Actual panel luminance depends on the display, viewer, tone mapping, and calibration. Keep the pattern windowed and record `skip` for any visible behavior you cannot verify. Omit `-ObserveHdr` for a run limited to host and Windows readback.

The HDR run exercises warmth, dimming, desaturation and inversion through the packaged CLI. It requires the native HDR profile backend and reads the selected monitor’s Windows EXTENDED default and file hash independently. Windows can omit a selected HDR profile from its generic association list. The test checks the list for unexpected changes and verifies that the system and standard defaults and other monitors stay unchanged.

After Pause, Peek, Off, disabling the selected display and Quit, the test verifies that the baseline defaults are restored and the generated profile files are removed. Watch the panel when prompted before Peek starts. On a multi-display desktop, use a matched pattern on a second monitor to observe visual isolation. The resulting `product.json` records Windows profile readback and any operator observations. A colorimeter or spectroradiometer is needed to verify panel response quantitatively.

An automated HDR pass can have partial or skipped visual evidence. The `visualEvidence` field reports `operatorObservation` when every prompted phase received a pass, `partial` when only some did, `skipped` when the recorded answers were all skips, or `notObserved` when there were no answers. A visual failure is recorded as `failed` and fails the overall check.

If the test fails and a generated profile is still active, leave the tested monitor connected, quit the packaged Redlight instance, and run `redlight.exe restore-hdr` from the extracted package directory retained with the evidence. Recheck the profile list and panel baseline before reopening Redlight or rerunning the test.

### HDR mode-change recovery

To check recovery from HDR to SDR and back while Redlight is running, answer `Y` to the mode recovery prompt when selecting the Windows HDR calibration profile test. The launcher offers it when every active display has readable Windows profile defaults and hashes for any named default. For a direct PowerShell run, add `-CheckHdrModeRecovery` to the native HDR command.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -HdrDisplay '\\.\DISPLAY1' -AllowTemporaryHdrProfile -CheckHdrModeRecovery -ObserveHdr
```

When prompted after the dimming test, select the indicated monitor in **Settings > System > Display > HDR**, turn **Use HDR** off, and press Enter once the desktop settles. Wait for the kit to verify SDR, then turn **Use HDR** back on for the same display and press Enter again. Some displays expose a separate SDR wide-color mode. This check requires Windows to report SDR. Keep the monitors and Windows profile settings as they were at setup. With `-ObserveHdr`, use the reference pattern to record whether HDR dimming returns after the second toggle.

The kit waits for three consecutive matching readbacks in each mode. It checks that the generated profile is removed in SDR, the original profile readback is restored, and the same packaged host applies HDR dimming again with the same settings. After Quit it verifies the full HDR baseline and removal of generated profiles. `product.json` records the result in `hdrModeRecovery` and the transition readbacks in `modeRecoverySdr` and `modeRecoveryHdr`. Standard runs and fallback runs record this check as skipped. If a transition fails while **Use HDR** may still be off, follow the cleanup prompt to turn it back on for the selected monitor.

### HDR fallback without profile changes

For an HDR display that lacks MHC2 support or uses system-wide color profiles, run `Auto` to test the fallback selected by the packaged app. Use `ScRgb` if the test must require the DirectComposition scRGB renderer.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -HdrDisplay '\\.\DISPLAY1' -HdrFallback Auto -ObserveHdr
```

Use `Layered` on any eligible HDR display to request the layered renderer explicitly. Use that route if `Auto` reports that it could activate hardware calibration. These modes use the same monitor selection and optional PQ reference as the HDR calibration test. Leave your Windows profile settings as they are.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -HdrDisplay '\\.\DISPLAY1' -HdrFallback Layered -ObserveHdr
```

The fallback check exercises warm tint and dimming, verifies the active renderer on the selected display, and checks Pause, Peek, Off, display disable and Quit. It checks Windows SDR and HDR profile associations and defaults in both scopes for every active display. The report identifies `scRGB` or `layered` for each active phase. Add `-ObserveHdr` to record whether you can see those changes and the restoration on the reference pattern.

## Opt-in physical CI

The **Windows physical qualification** workflow runs by manual dispatch on a dedicated, operator-controlled physical AMD64 Windows 11 24H2 or newer PC. Set `REDLIGHT_PHYSICAL_RUNNER_GROUP` to the name of the restricted organization runner group. The runner label defaults to `redlight-physical`. Set `REDLIGHT_PHYSICAL_RUNNER_LABEL` to use a different label. GitHub requires the workflow file on the repository's default branch before dispatch is available. Dispatch targets the default branch unless the repository variable `REDLIGHT_PHYSICAL_BRANCH` names a trusted port branch.

1. Use a dedicated test PC and local standard-user account. Limit the runner group's repository access to the qualification repository and select only `OWNER/REPO/.github/workflows/windows-physical.yml@refs/heads/TRUSTED_BRANCH` in its workflow access policy. Protect that branch, require workflow approval for all outside contributors, and require operator approval for the `windows-physical` environment where supported. Use a trusted private mirror or the local kit if workflow-restricted groups are unavailable. [GitHub runner group settings](https://docs.github.com/en/actions/how-tos/manage-runners/self-hosted-runners/manage-access)
2. For each dispatch, register the Windows x64 runner in that organization group using `config.cmd --ephemeral` with the registration URL, token, group, and label. Start `run.cmd` in the foreground from the unlocked local desktop without elevation. The registration ends after one job. Reset the dedicated runner workspace before the next registration. Prepare the SDR desktop as above, keep the display awake, close Redlight, and leave local input idle. The workflow checks the Windows client build, native architecture, active console, and process token. The dedicated runner assignment and operator confirmation establish that it is a physical PC with the intended display configuration.
3. Obtain the numeric `Redlight-win-x64` artifact ID from the artifact link in a successful **Windows validation** run for the current commit of the trusted branch. Dispatch **Windows physical qualification** on that branch with the ID, the requested backend, and desktop confirmation. The lane checks the build revision, validates the Actions artifact digest and product ZIP checksum, and confirms all active displays are in SDR before testing the downloaded app and its global shortcuts. Enable `test_install` on a disposable local account to test the standalone setup EXE. The lane verifies its checksum, runs the EXE silently for a fresh install and again while the installed host is running, then checks that the host restarted with its saved settings. It removes Redlight through the registered uninstaller. The qualification summary includes the tested setup filename and SHA-256.
4. Keep the physical run's evidence artifact with the tested commit. `provenance.json` identifies the build run, Actions artifact ID and digest, and requested backend. `qualification.json` records the portable ZIP and SHA256, Windows build, test outcomes, selected digital swatch values, and secondary-display isolation status. Find the full inventory, harness output, `product.json`, `shortcuts.json`, the installer report (if requested), and any failure logs on the test PC under `%LOCALAPPDATA%\Redlight-Physical-Evidence\ci-<run-id>-<attempt>`. Record your visual observations separately.

Dispatch each backend separately. Record an exercised secondary-display check when the product report shows a pass for it. A skipped check leaves that configuration unqualified. Optical appearance, automatic updates, ARM64, HDR and unexercised display scenarios require separate evidence.
