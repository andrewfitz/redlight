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

The packaging script signs the Redlight executables, assemblies, Swift automation DLL, PowerShell installer, updater and manifests with SHA-256 and an RFC 3161 timestamp. It retains valid embedded vendor signatures and signs unsigned PE dependencies with the configured release identity. It rejects invalid existing signatures. The separately retained `-inventory.json` report records each payload file's SHA-256, byte size, Swift runtime membership and signature treatment. It also records the final ZIP size and total installed bytes. [Windows SDK SignTool](https://learn.microsoft.com/windows/win32/seccrypto/signtool)

Before distribution, verify both native builds on clean supported Windows installations with stock trust.

```powershell
./Windows/Scripts/verify-signed-package.ps1 -Archive $archive -SigningCertificateThumbprint $certificateThumbprint
```

This verifies the signed ZIP manifest, both checksum layers, the payload and the embedded publisher signatures. Use a signing identity confirmed independently of the archive. Exercise extraction, installation, first launch and login on a clean client account and keep that evidence with the exact package.

## Standalone setup

Install [Inno Setup 6.7.3](https://github.com/jrsoftware/issrc/releases/tag/is-6_7_3) on the Windows signing runners. Set the `WINDOWS_ISCC_PATH` environment variable in the GitHub signing environment to the compiler's full path, or make `ISCC.exe` available on the runner's PATH.

Build and sign a Setup EXE from the signed ZIP. The command verifies the archive, embeds it unchanged, and signs and verifies the EXE with the same release publisher and RFC 3161 timestamp service.

```powershell
./Windows/Scripts/package-setup.ps1 -Archive ./out/Redlight-2.0.0-win-arm64.zip -OutputDirectory ./out -Iscc $iscc -SigningCertificateThumbprint $thumbprint -TimestampServer $timestampServer -SignTool $signTool
```

Use `-UnsignedDevelopment` in place of the signing options for a stock unsigned validation ZIP. The resulting `-setup-unsigned.exe` requires explicit consent in the wizard or the `/ALLOWUNSIGNED` switch during silent setup. Validation exercises the standalone installer on each native architecture. Automatic updates continue to use the signed ZIP and its detached manifest.

## Shared macOS and Windows release

`Tools/release.sh` owns creation of the shared release and publishes the DMG, release notes and Sparkle appcast. Commit the canonical three-part version in `VERSION` before creating a release that will carry Windows builds. Tag the exact reviewed revision.

For the first public Windows release, choose a new version after `2.0.0`. The public `v2.0.0` tag already identifies an earlier Mac release. The Windows installers must share a tag and version with the Mac build from the reviewed cross-platform revision.

Configure the `windows-release-signing` runner group to allow only the reviewed Windows release workflow on protected version tags. Use isolated native x64 and ARM64 Windows runners with the toolchain in [Windows build and validation](../README.md), Windows SDK SignTool and the publisher certificate installed in the running user's Personal store. Use the `windows-release-signing` environment with required reviewers, restricted version tags and the `WINDOWS_SIGNER_THUMBPRINT` and `WINDOWS_TIMESTAMP_SERVER` variables. Restrict version tag creation and prevent tag updates. Use a separate protected `windows-release-publish` environment for release asset writes.

Dispatch **Windows release** on the matching tag. The default run retains signed ZIPs, manifests, checksums and separate build evidence. With **publish** enabled, it uploads assets to the existing stable release for that tag after checking the Mac DMG and appcast. Recover partial attachment by rerunning failed jobs from the same workflow run, so the existing signatures and archive bytes match. The publish job checks any existing Windows assets byte-for-byte and uploads the signed manifests after the archives and checksums. Retain crash symbols in release storage before the workflow artifacts expire.

## Crash symbols

For each release architecture, build the Swift automation DLL with `build-automation.ps1 -IncludeSymbols`. Keep the generated `RedlightAutomation.pdb` alongside that DLL. Pass `-IncludeSymbols` to the signing invocation above. Packaging builds portable PDBs for the managed Redlight assemblies and verifies each PDB's identity against its final staged DLL after signing. The .NET app host executables and vendor dependencies use their respective upstream symbols.

Keep `Redlight-<version>-win-<architecture>-symbols.zip` with the exact product ZIP in release storage. The symbol ZIP contains the product-owned PDBs and a `symbols.json` manifest with the matching product ZIP's SHA-256, PDB identifiers, and SHA-256 hashes for each module and PDB. The product ZIP contains no PDBs. A later rebuild generates its own module and symbol identities, so use the manifest to select symbols for a crash from a distributed build.

Run the Windows validation workflow manually with `retain-symbols` enabled to exercise this path for x64 and ARM64. That run retains a separate symbol artifact per architecture for up to 90 days with the matching unsigned validation archives. For local validation, pass `-IncludeSymbols` to `test-windows.ps1`.

Run `./Windows/Scripts/tests/test-package-symbols.ps1 -TestDirectory $testDirectory` with the .NET 10 SDK to check that the verifier rejects a same-named portable PDB from a different build.

Windows validation runs the signing preflight and mocked update trust regressions. Configure `WINDOWS_CI_TIMESTAMP_SERVER` and dispatch it with **signed-update** enabled to use a fresh, runner-local certificate and verify a real timestamped install and upgrade on both architectures. The test installs version `0.0.1`, probes the installed updater, rejects a tampered local ZIP, stages and installs `0.0.2`, and removes the fixture installation and trust entries. It calls the updater directly and performs no GitHub download or release write. Interactive host shutdown and relaunch require separate client validation.

## Automatic updates

Publish the signed product ZIP and its matching `<archive>.zip.psd1` together under the `v<version>` GitHub release. Packaging signs the updater and generates the signed PowerShell data file after closing the archive. The manifest records the final ZIP SHA-256, filename, architecture, and version. Keep the existing `.sha256` alongside these assets for manual verification.

Automatic updates require the installed binaries and updater to share a trusted timestamped leaf certificate. A renewed release certificate can be accepted when the DER-encoded subject and issuer names match, both certificates carry the same authority key identifier, and their validated issuing certificate uses the same public key. Verify a real renewal with the selected provider before release. Use a verified manual installation for a publisher identity change. Staging verifies the signed manifest before downloading the ZIP and verifies the ZIP before reporting it ready. Installation locks and checks the cached bytes before extraction and runs the signed installer.
