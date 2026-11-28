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
outputs elsewhere and `-Samples` to change the number of timing samples.

A passing run exits zero and emits a JSON report with the Swift version, host
architecture, both PE machine fields, and the CLI's success and error
responses. It verifies that both binaries match the host architecture, the
DLL reports the expected native machine with a raw process machine of zero,
and argument, library-load, missing-export and ABI-version errors are reported
with their expected status codes. `freshProcessMilliseconds` measures process
launch through exit, including Swift runtime startup, DLL loading, the query
and JSON output. Each sample uses a new process and may use a warm OS cache.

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
initialized before the query. A raw process machine value of zero means the
process is native, so the CLI uses the native machine as its effective process
machine. [Microsoft documentation](https://learn.microsoft.com/en-us/windows/win32/api/wow64apiset/nf-wow64apiset-iswow64process2)
