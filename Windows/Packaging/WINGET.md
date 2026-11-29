# WinGet portable distribution

The WinGet draft uses the signed x64 and Arm64 release ZIPs. WinGet preserves the versioned ZIP folder and adds that folder to user PATH. The commands `RedlightShell` and `redlight` run next to their app-local runtimes and the Redlight host. WinGet manages the portable package and its upgrades. Use the release's `Install-Redlight.ps1` for the regular installed experience and Redlight's built-in updater.

After the Windows release ZIPs are signed, place both ZIPs and their matching `.zip.psd1` and `.zip.sha256` sidecars in one directory. From PowerShell 7 on Windows, run the following with the release version and release publisher certificate thumbprint.

```powershell
./Windows/Scripts/new-winget-manifest.ps1 -Version $version -ArchiveDirectory $releaseAssets -SigningCertificateThumbprint $publisherThumbprint -OutputDirectory $drafts
winget validate --manifest (Join-Path $drafts $version)
```

The script verifies both packages against the release publisher and their signed inventories, then hashes the exact ZIPs for the manifest. It writes three draft files under `<output>/<version>/`. Before submitting them, download each public `InstallerUrl` and confirm its SHA-256 matches the draft.

Qualify the draft on clean Windows 11 24H2 or newer systems with current WinGet on x64 and Arm64. Install the local manifest, open a fresh terminal outside the package folder, and confirm that `Get-Command RedlightShell, redlight` resolves both commands to the same extracted folder. Run `redlight --version`, open `RedlightShell`, and check that the shell and CLI communicate with the same host. Run `redlight quit` before explicitly upgrading or uninstalling. Verify that an upgrade updates both commands, removes the old version's PATH entry, and preserves preferences. Check for a stale sign-in startup entry after the upgrade if sign-in startup was enabled, since the executable path changes with the ZIP folder name. Verify that uninstall removes both commands and leaves preferences intact. Test separately from the regular per-user installation because both copies use the default profile and CLI command name.

A signed installer executable with silent install support would be needed to offer the regular setup experience through WinGet, including the Start menu and App Paths integrations and automatic migration of the sign-in entry. Qualify those behaviors before advertising an installed-mode package.

[Microsoft WinGet manifest documentation](https://learn.microsoft.com/en-us/windows/package-manager/package/manifest) · [WinGet portable archive implementation](https://github.com/microsoft/winget-cli/blob/v1.10.340/src/AppInstallerCLICore/Workflows/PortableFlow.cpp) · [WinGet PATH handling](https://github.com/microsoft/winget-cli/blob/v1.10.340/src/AppInstallerCLICore/PortableInstaller.cpp)
