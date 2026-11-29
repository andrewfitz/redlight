# Redlight physical AMD64 product check

On a physical AMD or Intel PC with Windows 11 24H2 or newer, extract the qualification ZIP to a local folder. Keep the bundled Redlight product ZIP and its SHA256 sidecar next to the scripts. One monitor is sufficient. Start on the local, unlocked SDR desktop with Night light and other screen filters off. Note the monitor model, connection, HDR and Night light settings before testing. If Redlight is running, open its tray icon and select **Settings → Quit**, then double-click `Run-Redlight-Physical-Check.cmd` in the extracted folder. The window stays open to show the result.

To run from a standard-user PowerShell window instead, open it in the extracted folder.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1
```

The launcher checks the product ZIP against its published checksum, then runs the portable app in a temporary settings profile. Windows PowerShell uses the execution policy override for this process only. Stay at the PC and leave the mouse and keyboard idle while the test drives the real Redlight window and swatch. The test temporarily warms, dims or inverts the desktop as it exercises supported capabilities, then checks restoration on pause, Peek, Off and Quit. It also checks native x64 execution, CLI and window controls, persistence across restarts, and the live CLI diagnostics and self-test. The runner leaves the installed app and its preferences alone. Relaunch your normal copy when the checks finish.

The product report includes Windows GPU engine counters during five seconds of active and disabled idle time and during the Manual slider exercises. Each engine row reports its own busy time and utilization for the host, shell, or session desktop window manager. The desktop manager includes composition for other apps in the session. Only engine instances present at both ends of the workload have a measured interval. When the driver exposes no usable counters the report marks the measurement unavailable. [Windows GPU engine accounting](https://devblogs.microsoft.com/directx/gpus-in-the-task-manager/)

With two or more eligible extended SDR outputs, the harness pairs the primary display with the first qualifying secondary display. It captures digital GDI swatches at baseline, with tint on the primary, after disabling tint, and after Quit. The secondary swatch must stay unchanged. When the harness cannot confirm a qualifying pair, `product.json` records the isolation check as skipped.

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

A pass covers the tested portable package, OS, graphics driver, and desktop configuration. Installer and update behavior require separate tests. The swatch samples digital desktop pixels and, where applicable, gamma readback. Mark visible tint and restoration from your own observations. An optical match to macOS requires panel measurements. Physical ARM64, HDR, other display configurations, sleep or hot-plug, exclusive fullscreen, protected video and other capture paths need their own trials.

## Opt-in physical CI

The **Windows physical qualification** workflow runs by manual dispatch on a dedicated, operator-controlled physical AMD64 Windows 11 24H2 or newer PC. Use the dedicated `redlight-physical` runner label, or set `REDLIGHT_PHYSICAL_RUNNER_LABEL` to a site-specific label. GitHub requires the workflow file on the repository's default branch before dispatch is available. Dispatch targets the default branch unless the repository variable `REDLIGHT_PHYSICAL_BRANCH` names a trusted port branch.

1. Use a dedicated test PC and a dedicated local standard-user account. Restrict runner access to this workflow and trusted branch with a workflow-restricted runner group where available. On public repositories, use an isolated test PC, limit workflow execution to trusted code, and keep the runner offline outside the test window. A trusted private mirror or the local kit are options when runner access cannot be restricted. The `windows-physical` environment can require operator approval where supported.
2. Start the Windows x64 runner in the foreground from the unlocked local desktop. Prepare the SDR desktop as above, keep the display awake, close Redlight, and leave local input idle. The workflow checks the Windows client build, native architecture and active console. The dedicated runner assignment and operator confirmation establish that it is a physical PC with the intended display configuration.
3. Obtain the numeric `Redlight-win-x64` artifact ID from the artifact link in a successful **Windows validation** run for the current commit of the trusted branch. Dispatch **Windows physical qualification** on that branch with the ID, the requested backend, and desktop confirmation. The lane checks the build revision, validates both the Actions artifact digest and the product ZIP checksum, and tests the downloaded archive without rebuilding it.
4. Keep the physical run's evidence artifact with the tested commit. `provenance.json` identifies the build run, Actions artifact ID and digest, and requested backend. `qualification.json` records the portable ZIP and SHA256, Windows build, result, selected digital swatch values, and secondary-display isolation status. Find the full inventory, harness output, `product.json` and any failure logs on the test PC under `%LOCALAPPDATA%\Redlight-Physical-Evidence\ci-<run-id>-<attempt>`. Record your visual observations separately.

Dispatch each backend separately. Record an exercised secondary-display check when the product report shows a pass for it. A skipped check leaves that configuration unqualified. Optical appearance, installation, updates, ARM64, HDR and unexercised display scenarios require separate evidence.
