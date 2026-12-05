# Swift and Win32 toolchain probe

This Windows-only probe tests whether a native Swift executable can load a
native C DLL, resolve a versioned C export, and round-trip fixed-width values.
The C DLL uses `IsWow64Process2` on the current process to report the process
and host machine types. The Swift executable uses Foundation's `JSONEncoder`
to emit one status object per invocation.

## Run on Windows

Use native Windows 11 x64 or ARM64 with PowerShell 7, the corresponding
Swift for Windows toolchain and runtime on `PATH`, plus the matching Visual
Studio C++ tools and Windows SDK. Start PowerShell 7 from a Visual Studio
Developer Command Prompt targeting the same architecture.

From the repository root, run

```powershell
./Windows/ToolchainProbe/Invoke-ToolchainProbe.ps1 -Architecture arm64
```

Use `-Architecture x64` on an x64 host. The parameter defaults to the host's
architecture. The script creates a fresh build directory under
`.build/windows-toolchain-probe` by default. Use `-BuildDirectory` to put the
outputs elsewhere and `-Samples` to change the number of timing samples. The
script finds the matching Swift runtime beside the installed toolchain. If
using a relocated toolchain, pass `-RuntimeDirectory` with the matching
`Runtimes/<version>/usr/bin` directory.

A passing run exits zero and emits a JSON report with the Swift version, host
architecture, both PE machine fields, and the CLI's success and error
responses. It verifies that both binaries match the host architecture, the
DLL reports the expected native machine with a raw process machine of zero,
and argument, library-load, missing-export and ABI-version errors are reported
with their expected status codes. `freshProcessMilliseconds` measures process
launch through exit, including Swift runtime startup, DLL loading, the query
and JSON output. Each sample uses a new process. Windows boot state and the
filesystem cache are uncontrolled.

## Runtime footprint

The script stages the Swift redistributable libraries, data and notices next
to the probe binaries. It inventories separately any installed executables
such as `plutil.exe` and other build artifacts. The subprocess receives a
Windows-only `PATH` and starts
in the staged folder. In the separate runtime audit it formats a date with
French locale data, then holds the process open while PowerShell inventories
its loaded modules. Compiler tools and SDK files are outside this package.
An installer can stage the app-local runtime or consume the matching Swift
SDK runtime merge modules. [Swift Windows toolchain documentation](https://github.com/swiftlang/swift/blob/main/docs/WindowsToolchain.md)

The report includes the byte count and SHA-256 of every installed runtime
file, separate installed and staged byte counts, the runtime-only ZIP size,
the app-local files loaded by the probe, and the OS
modules supplied by Windows. The internationalization subtotal covers files
whose names identify ICU or FoundationInternationalization. This measures
whole files and includes the code and data packaged together in those files.
The runtime-only ZIP excludes `Probe.exe`, `RedlightProbe.dll`, and the
installer itself. The audit describes this probe's workload. The package
provides libraries that later application features may also load.

## Run the CLI directly

From any working directory, launch `Probe.exe` using its path. By default it
loads `RedlightProbe.dll` from beside the executable. `--dll <path>` overrides
that location. `--abi-version <number>` sets the requested C ABI version (default
1). Pass only trusted DLLs. The CLI exits 0 on success, 1 for invalid
arguments, 2 for a path or load failure, 3 for a missing export, 4 for a DLL
query error, or 5 if status JSON encoding fails.

The exported C function is
`uint32_t __cdecl redlight_probe_query_v1(uint32_t, uint16_t *, uint16_t *, uint32_t *)`.
Its arguments are the requested ABI version and pointers for the process
machine, native machine and Win32 error, in that order. The return value is
0 on success, 1 for a null output pointer, 2 for an unsupported version, or
3 for a Win32 query failure. With non-null outputs, all output fields are
initialized before the query. The CLI reports the raw process and native
machine values and uses the compile target for its effective process machine.
Windows 11 ARM64 can return raw process machine zero for an x64 process
running under Prism. [Microsoft documentation](https://learn.microsoft.com/en-us/windows/win32/api/wow64apiset/nf-wow64apiset-iswow64process2)
