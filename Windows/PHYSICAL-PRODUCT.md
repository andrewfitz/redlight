# Redlight physical AMD64 product check

On a physical AMD or Intel PC with Windows 11 24H2 or newer, extract the qualification ZIP to a local folder. Keep the bundled Redlight product ZIP and its SHA256 sidecar next to the scripts. One monitor is sufficient. Start on the local, unlocked SDR desktop with Night light and other screen filters off. Note the monitor model, connection, HDR and Night light settings before testing. Quit any running Redlight from its tray menu, then double-click `Run-Redlight-Physical-Check.cmd` in the extracted folder. The window stays open to show the result.

To run from a standard-user PowerShell window instead, open it in the extracted folder.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1
```

The launcher checks the product ZIP against its published checksum, then runs the portable app in a temporary settings profile. Windows PowerShell uses the execution policy override for this process only. Stay at the PC and leave the mouse and keyboard idle while the test drives the real Redlight window and swatch. The test temporarily warms, dims or inverts the desktop as it exercises supported capabilities, then checks restoration on pause, Peek, Off and Quit. It also checks native x64 execution, CLI and window controls, persistence across restarts, and the live CLI diagnostics and self-test. The runner leaves the installed app and its preferences alone. Relaunch your normal copy when the checks finish.

To test the experimental per-display compositor on this machine, run a separate pass after the default run completes and the desktop looks normal.

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File .\Test-RedlightPhysical.ps1 -Backend MonitorCompositor
```

The terminal prints the run folder under `%LOCALAPPDATA%\Redlight-Physical-Evidence`. Keep `inventory.json`, `product.json` and `failure.txt` if present. The run retains the extracted package under `package` so a cleanup failure leaves the exact binaries available. After the test has quit, you can omit that subfolder when sharing evidence. Add a text file with the monitor details and what you saw before, during and after the run. If the desktop looks wrong after a failure, keep the evidence, use Redlight's Quit command from its tray icon if present, and restart Windows if the effect remains. Confirm the baseline before retrying.

A pass covers the tested portable package, OS, graphics driver, and desktop configuration. Installer and update behavior require separate tests. The swatch samples digital desktop pixels and, where applicable, gamma readback. Mark visible tint and restoration from your own observations. An optical match to macOS requires panel measurements. Physical ARM64, HDR, multi-monitor isolation, sleep or hot-plug, exclusive fullscreen, protected video and other capture paths need their own trials.
