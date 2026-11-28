Redlight for Windows
====================

Requires Windows 11 version 24H2 (build 26100) or later. Choose the
package for your computer's processor (x64 or ARM64).

Portable use
------------
Extract the entire ZIP and open RedlightShell.exe. Run .\redlight.exe
from the same folder to use the command line. Keep the extracted files
together. Click the sun icon in the Windows notification area to open
the controls. Click it again, click outside the menu, or press Escape
to dismiss it. The filter continues to run. To restore the displays
and stop Redlight, choose Settings > Quit or run .\redlight.exe quit.

Install or upgrade
------------------
Extract the entire ZIP into a new folder and open Install-Redlight.cmd.
Setup verifies the package contents and installs for your Windows user.
Start Redlight from the Start menu. Stream Deck discovers redlight.exe
in %LOCALAPPDATA%\Programs\Redlight on the next launch of its plugin.

Set launch at login in Redlight Settings, or run setup with
-StartAtLogin. Existing login preferences carry forward on upgrade.
Settings shows available releases for your processor. In a signed
installation, Update automatically downloads and verifies a signed
release and applies it the next time you choose Quit. For manual
upgrades or a development copy, open the release page, extract the
matching ZIP into a new folder, and run setup.

Uninstall from Settings > Apps > Installed apps. Your Redlight settings
are kept. The portable and installed apps use the same per-user settings.

Redlight is distributed under the MIT License. See LICENSE.txt.
The distribution also includes licenses and notices for bundled runtimes.
