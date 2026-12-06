# Windows releases

Windows builds are not Authenticode-signed, so a release costs nothing to produce. Windows SmartScreen shows **Windows protected your PC** the first time someone opens Setup. They choose **More info → Run anyway**. Where Smart App Control is on, Windows blocks unsigned apps with no override, so those PCs need Smart App Control turned off to run Redlight. See [Smart App Control](https://support.microsoft.com/windows/smart-app-control-faq-285ea03d-fa88-4d56-882e-6698afdb7003).

## Shared macOS and Windows release

Mac and Windows builds share one GitHub release and one version.

1. Commit the new three-part version in `VERSION`. The public `v2.0.0` tag predates the Windows app, so the first Windows release needs a later version.
2. Run `Tools/release.sh`. It tags the commit and publishes the DMG, the release notes and the Sparkle appcast.
3. Run **Windows release** from the Actions tab on that tag with **publish** checked.

The workflow builds and tests both architectures on GitHub-hosted runners, builds each Setup EXE, installs and removes it, signs the update manifests and attaches these assets to the release:

| Asset | Purpose |
| --- | --- |
| `Redlight-<version>-win-<arch>-setup.exe` and `.sha256` | Installer for people |
| `Redlight-<version>-win-<arch>.zip` and `.sha256` | Portable copy, and the payload the built-in updater installs |
| `Redlight-<version>-win-<arch>.zip.psd1` | Signed update manifest |

Without **publish**, the run keeps the same files as workflow artifacts. The publish job refuses to attach anything unless the release already carries the DMG and `appcast.xml`, so the latest release always serves the Mac feed. A rerun compares any asset already attached byte for byte and uploads only what is missing. It uploads the manifests last, because an installed copy looks for the ZIP only after its manifest exists.

## Update signing

An installed copy downloads `<archive>.zip.psd1` first. The manifest records the archive's name, version, architecture and SHA-256, plus an RSA-3072 PKCS #1 v1.5 SHA-256 signature over those fields. `Update-Redlight.ps1` checks the signature against `UPDATE-PUBLIC-KEY.xml` in the installation, then downloads the ZIP and checks its hash before installing it. Signing is deterministic, so the same archive always gets the same manifest.

- The public key is [`UPDATE-PUBLIC-KEY.xml`](UPDATE-PUBLIC-KEY.xml). Packaging copies it into every build.
- The private key is the `WINDOWS_UPDATE_SIGNING_KEY` secret of the `windows-release-publish` GitHub environment. Only the publish job can read it. A backup is in the release maintainer's macOS login keychain as **Redlight Windows update signing key** (base64-encoded PEM).
- `new-update-manifest.ps1` signs a manifest. It reads the private key from the `REDLIGHT_UPDATE_SIGNING_KEY` environment variable and refuses to write a manifest when that key does not match the public key in the repository.

Changing the key strands existing installations: they reject manifests signed with the new key. People would then need to install the next release with Setup by hand.

## Crash symbols

Each release run keeps `Redlight-<version>-win-<architecture>-symbols.zip` and the package inventory as the `windows-build-evidence-<arch>` artifact for 90 days. Copy them to longer-term storage if you need them for crash reports after that. The symbol ZIP contains the product-owned PDBs and a `symbols.json` manifest with the matching product ZIP's SHA-256, PDB identifiers, and SHA-256 hashes for each module and PDB. The product ZIP contains no PDBs. A later rebuild generates its own module and symbol identities, so use the manifest to select symbols for a crash from a distributed build.

Run the Windows validation workflow manually with `retain-symbols` enabled to exercise this path for x64 and ARM64. For local validation, pass `-IncludeSymbols` to `test-windows.ps1`.

## Tests

Windows validation runs on every change to the Windows code:

- `test-update-manifest.ps1` signs manifests with disposable keys and checks that the updater rejects a wrong key, a changed field, a damaged signature and a changed archive.
- `test-update.ps1` installs version 0.0.1, rejects a damaged ZIP and a manifest whose checksum was changed after signing, stages 0.0.2, hands off from a stand-in host through the real managed launcher and checks that 0.0.2 is installed. It calls the updater directly and makes no GitHub request.
- `test-install.ps1` installs, upgrades and removes the Setup EXE and the portable setup script, and rejects a package whose files do not match its inventory.

The live download from GitHub runs only against a published release.
