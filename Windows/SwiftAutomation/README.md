# Swift automation

The Windows host uses `Redlight.Automation.SwiftAutoCalculator` to call the native
`RedlightAutomation.dll`. The native adapter compiles the same solar, bedtime,
wake and habit policy sources as the Mac app. `policy-sources.json` lists the
sources. The adapter passes Windows time zones as IANA identifiers and reports
values in slider percentage units.

In a Windows developer shell configured for the target architecture, put
Swift and its runtime on PATH and run this from the checkout:

```powershell
pwsh -File Windows/Scripts/build-automation.ps1 -Architecture arm64 -OutputDirectory C:\RedlightBuild\automation
```

Use `x64` for x64. The script builds with the Swift toolchain's LLD and verifies
the five exported C ABI symbols. Add `-Test` for native SwiftPM tests in an
isolated package under the output directory. The SwiftPM test target builds in
the architecture of the running toolchain.

Deploy the DLL next to the host executable with matching architecture and
version of the app-local Swift runtime. On both native architectures, the
`Windows/Redlight.Automation.Tests` console project can smoke-test the real
managed-to-native boundary after staging it with those same files.

Every calculator owns one native session. Calls on that session are serialized
and return UTF-8 JSON. A caller keeps and passes back the opaque learning state
to make a restart recover its habits. The session also keeps live gesture
and presence timing, which restart with the process. The managed adapter
disposes the session and releases every response using the native allocator.
