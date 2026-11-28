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

To exercise argument validation without a signing certificate, run `./Windows/Scripts/tests/test-package-signing.ps1 -TestDirectory $testDirectory`. On Windows, pass `-SignTool $signToolPath` to include the missing-certificate check.
