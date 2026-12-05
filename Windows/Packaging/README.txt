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
Download the matching -setup.exe from
https://github.com/andrewfitz/redlight/releases, confirm Andrew Fitzgerald
in the Digital Signatures tab of its file properties, and open Setup.
Follow the installer to install or upgrade for your Windows account.
The unsigned development installer is labeled as such and asks for
explicit consent before it installs.

For manual installation from a signed ZIP, extract the complete archive
into a new folder and open Windows PowerShell there. Use this command
to verify the setup script signature and confirm the publisher.

    Get-AuthenticodeSignature -LiteralPath .\Install-Redlight.ps1 | Format-List Status,SignerCertificate

Run the verified setup script.

    powershell.exe -NoProfile -ExecutionPolicy AllSigned -File .\Install-Redlight.ps1

Setup verifies the signed package inventory and product binaries before
installing for your Windows user. Open Redlight from Start. To restore the
displays in an emergency, open Redlight - Reset display from Start or run
redlight.exe reset --force from Windows+R. Stream Deck discovers the
installed CLI the next time its plugin launches.

To use redlight.exe from other directories in PowerShell or Command Prompt,
append -AddToPath to the setup command and open a new terminal from Start.
Setup adds the install directory to the end of your user PATH and removes
its entry on uninstall. An earlier redlight.exe on PATH takes precedence.

Redlight starts at login after a new installation. Pass -NoStartAtLogin
to opt out, or change the preference in Settings. Upgrades keep your
existing preference. Open the newer Setup to upgrade, or extract the
matching release ZIP into a new folder and run the signed setup command.
If Windows interrupts an upgrade, the next sign-in repairs the
installation and keeps your launch-at-login preference.

Uninstall from Settings > Apps > Installed apps. Your Redlight settings
are kept. The portable and installed apps use the same per-user settings.
If you added files to the install directory, setup prints the path to
the folder where it preserved them.

Redlight is distributed under the PolyForm Shield License 1.0.0.
See LICENSE.txt.
The distribution also includes licenses and notices for bundled runtimes.
