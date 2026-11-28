# Windows release signing

The default `package-redlight.ps1` invocation produces an unsigned development build. For a release candidate, run packaging on Windows with PowerShell 7, Windows 11 SDK SignTool, a provisioned public code-signing certificate and private key in the signing runner's Personal (`My`) certificate store, and access to your provider's RFC 3161 timestamp service. Supply the certificate's thumbprint to select the exact signing identity. Keep the private key in the provider-backed key store.

```powershell
./Windows/Scripts/package-redlight.ps1 `
    -Architecture arm64 `
    -OutputDirectory $releaseOutput `
    -AutomationLibrary $automationDll `
    -SwiftRuntimeDirectory $swiftRuntime `
    -SignRelease `
    -SigningCertificateThumbprint $certificateThumbprint `
    -TimestampServer $timestampServer `
    -SignTool $signToolPath
```

Run again with `-Architecture x64` and x64 Swift inputs from the same source revision and version. `-SignTool` can be omitted when the SDK's `signtool.exe` is on `PATH`. Use `-SigningCertificateStoreLocation LocalMachine` when the provisioned certificate is in that store. The default is `CurrentUser`.

The packaging script signs the staged Redlight executables, assemblies, Swift automation DLL, and PowerShell installer with SHA-256 and an RFC 3161 timestamp. The `.cmd` launcher starts the PowerShell installer. The script requires trusted embedded signatures, the selected publisher thumbprint, and a trusted timestamp before generating the payload and ZIP checksums. Swift, .NET, and Windows App SDK runtime dependencies keep their vendor bytes and signatures. The resulting ZIP and checksums cover the signed payload. [Windows SDK SignTool](https://learn.microsoft.com/windows/win32/seccrypto/signtool)

Before distribution, extract each build on a clean supported Windows installation. Verify signatures against stock Windows trust, run the installer smoke tests, and retain the resulting archive and SHA-256 sidecar with the revision and version. Use `signtool verify /pa /all /tw` on the first-party files and require exit code `0`.

## Crash symbols

For each release architecture, build the Swift automation DLL with `build-automation.ps1 -IncludeSymbols`. Keep the generated `RedlightAutomation.pdb` alongside that DLL. Pass `-IncludeSymbols` to the signing invocation above. Packaging builds portable PDBs for the managed Redlight assemblies and verifies each PDB's identity against its final staged DLL after signing. The .NET app host executables and vendor dependencies use their respective upstream symbols.

Keep `Redlight-<version>-win-<architecture>-symbols.zip` with the exact product ZIP in release storage. The symbol ZIP contains the product-owned PDBs and a `symbols.json` manifest with the matching product ZIP's SHA-256, PDB identifiers, and SHA-256 hashes for each module and PDB. The product ZIP contains no PDBs. A later rebuild generates its own module and symbol identities, so use the manifest to select symbols for a crash from a distributed build.

Run the Windows validation workflow manually with `retain-symbols` enabled to exercise this path for x64 and ARM64. That run retains a separate symbol artifact per architecture for up to 90 days with the matching unsigned validation archives. For local validation, pass `-IncludeSymbols` to `test-windows.ps1`.

Run `./Windows/Scripts/tests/test-package-symbols.ps1 -TestDirectory $testDirectory` with the .NET 10 SDK to check that the verifier rejects a same-named portable PDB from a different build.

To exercise argument validation without a signing certificate, run `./Windows/Scripts/tests/test-package-signing.ps1 -TestDirectory $testDirectory`. On Windows, pass `-SignTool $signToolPath` to include the missing-certificate check.

## Automatic updates

Publish the signed product ZIP and its matching `<archive>.zip.psd1` together under the `v<version>` GitHub release. Packaging signs the updater and generates the signed PowerShell data file after closing the archive. The manifest records the final ZIP SHA-256, filename, architecture, and version. Keep the existing `.sha256` alongside these assets for manual verification.

Automatic updates require the same trusted timestamped signing certificate on the installed shell, updater, and release manifest. Certificate rotation therefore requires an intermediate trust migration or a manual installation. Staging verifies the archive before reporting it ready. Installation locks and verifies the cached bytes before extraction, runs the signed installer, and leaves Redlight closed after Quit. The per-user temporary folder holds the staged download and installation workspace.
