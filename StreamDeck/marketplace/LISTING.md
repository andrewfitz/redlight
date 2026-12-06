# Redlight

## Marketplace description

Control Redlight on Mac or Windows from Stream Deck. Adjust color temperature and white point, apply a preset, and see the current values on a key or the Stream Deck + touch strip. Color temperature defaults to percent. The Kelvin setting uses a display-specific reading when Redlight supplies one and falls back to percent otherwise.

Hold the Peek key to see true colors, then release it to restore the previous state. Separate Pause and Resume keys control the timed pause.

Requires Redlight 2.1.0 and Stream Deck software 7.1 or later. Install and open Redlight before using the plugin.

- Mac requires macOS 14 or later. [Redlight 2.1.0 for Mac](https://github.com/andrewfitz/redlight/releases/download/v2.1.0/Redlight-2.1.0.dmg)
- Windows requires Windows 11 24H2 or later. The per-user Redlight installer includes the CLI. [Redlight 2.1.0 for Windows](https://github.com/andrewfitz/redlight/releases/tag/v2.1.0) Elgato lists Intel and AMD processors in its Windows software requirements and describes Windows on Arm compatibility as limited. [Elgato system requirements](https://help.elgato.com/hc/en-us/articles/34512594204049-Elgato-Stream-Deck-Software-System-Requirements)

AI assisted with plugin development, listing copy, and supporting artwork. The previews illustrate the plugin’s controls with example readings.

## Release notes for 0.2.2

Adds Windows support and updates the action-list and plugin icons, including distinct artwork for Peek, Pause, and Resume. On Windows, live status and key and dial actions share a background CLI session. Existing assignments carry over.

## Maker Console files

- Upload the installer from [dist](../dist/com.redlight.app.streamdeck.streamDeckPlugin).
- Use [app-icon.png](app-icon.png) for the app icon and [thumbnail.png](thumbnail.png) for the listing thumbnail.
- Upload [gallery-units.png](gallery-units.png), [gallery-peek.png](gallery-peek.png), and [gallery-dials.png](gallery-dials.png) in this order.
- Use the [Redlight project](https://github.com/andrewfitz/redlight) for product information and the [issue tracker](https://github.com/andrewfitz/redlight/issues) for support.

## Before submission

Use the GitHub release page as the companion app link in Maker Console. Select your organization's intended pricing in Maker Console. [Redlight 2.1.0 release](https://github.com/andrewfitz/redlight/releases/tag/v2.1.0)

The Windows action smoke passed against the installed CLI using ARM64 Node and x64 Node under emulation. Physical Stream Deck keys, dials, and the desktop software on Windows remain unverified. The plugin resolves `%LOCALAPPDATA%\Programs\Redlight\redlight.exe` by default. Set `REDLIGHT_CLI_PATH` to an absolute path to the executable for a custom installation.

## Reviewer setup

1. On Mac, install Redlight in Applications. On Windows, run the Redlight installer and open Redlight from the Start menu. Install the plugin and add Redlight Status to a key.
2. Adjust color temperature in the app. The key should update. Select Kelvin in the key’s property inspector to switch units.
3. With tint active, press and release Hold to Peek. The tint returns without starting a pause countdown.
4. Start a pause using Pause Redlight. Press and release Hold to Peek during that pause, then use Resume Redlight to end the pause.
5. On Stream Deck +, add Adjust Redlight to a dial. Rotate it to change the selected channel and press it to reset.
