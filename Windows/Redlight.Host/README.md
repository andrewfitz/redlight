# Redlight command host

The Windows package keeps `Redlight.Host.exe`, `redlight.exe`, `RedlightShell.exe` and the matching Swift automation libraries together. The host owns the tray icon and display state for the interactive user session. Opening the shell starts the host if needed. Closing the shell leaves the host active. **Quit** in Settings and `redlight quit` request display restoration and close the shell.

The default settings directory is `%LOCALAPPDATA%\Redlight\State`. For isolated tests, set `REDLIGHT_PROFILE_DIR` to an absolute path before starting the host, shell or CLI. Each profile has its own settings and command endpoint. Simultaneous launches of the same profile use one host. Only one profile can own the desktop in a user session. If a different profile owns it, choose **Quit** in that profile’s Settings before retrying. Windows sign-in startup applies to the default profile.

The command endpoint uses the current user's Windows SID, session ID and profile scope. Its named-pipe ACL admits only that user and denies network logons. The host checks the connecting process's session ID before reading its request. The client checks that the server process is the expected sibling executable before sending data. Each connection sends one frame and receives one reply. A frame contains a little-endian signed 32-bit byte length followed by UTF-8 JSON, with a 256 KiB payload limit. The client acknowledges a received reply with a single zero byte. The host bounds connection I/O with deadlines.

The wire protocol uses the v9 request envelope with `v` and `command`. It accepts Mac command encoding and flat Windows shell commands. Successful host-backed `--json` commands print a status object to stdout. Errors print a v9 error object to stderr and exit with `1` for invalid input or `2` for host and transport failures.

`status`, `off`, `pause`, `peek`, and `quit` return `{"running":false}` with `--json` when the host is stopped. Commands such as `on`, `resume`, `display list`, and `apps list` can start the host from the CLI’s directory without opening the shell. `show` and `popover` open the panel.

`update [--open] --json` checks for releases without starting the host and writes an update result to stdout. `--open` opens the release page when an update is available. Failed checks, unsupported builds, and failures to open the release page exit with `1`.

The default desktop profile also checks at startup and daily. Settings displays the available version. A signed per-user installation can stage an authenticated update in the background and install it after a successful normal Quit. Turning off **Update automatically** preserves release notifications. Custom profiles check only on request. The installer uses `quit --maintenance` to restore the display without triggering a staged update.

Run the protocol and CLI tests from the repository root on Windows or macOS with the .NET 10 SDK.

```powershell
dotnet run --project Windows/Redlight.IpcTests
```

To exercise the host on Windows, run these commands from the extracted or installed folder. Launching the host again preserves the color setting.

```powershell
.\redlight.exe status --json
.\redlight.exe on --json
.\redlight.exe color down 5 --json
.\redlight.exe quit --json
```
