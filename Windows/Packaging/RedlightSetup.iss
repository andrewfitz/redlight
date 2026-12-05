[Setup]
AppId=Cinesomatic.Redlight
AppName=Redlight
AppVersion={#ProductVersion}
AppPublisher=Andrew Fitzgerald
AppPublisherURL=https://github.com/andrewfitz/redlight
VersionInfoVersion={#ProductVersion}
SetupIconFile=Redlight.ico
OutputBaseFilename={#OutputName}
ArchitecturesAllowed={#NativeArchitecture}
ArchitecturesInstallIn64BitMode={#NativeArchitecture}
MinVersion=10.0.26100
PrivilegesRequired=lowest
CreateAppDir=no
Uninstallable=no
DisableStartupPrompt=yes
DisableWelcomePage=no
CloseApplications=no
RestartApplications=no
AllowCancelDuringInstall=no
SetupLogging=yes
WizardStyle=modern

[Files]
Source: "{#ArchivePath}"; DestName: "payload.zip"; Flags: dontcopy nocompression
Source: "Invoke-RedlightSetup.ps1"; Flags: dontcopy

[Run]
Filename: "{localappdata}\Programs\Redlight\RedlightShell.exe"; Description: "Open Redlight"; Flags: nowait postinstall skipifsilent runascurrentuser

[Code]
var
  InstallProgress: TOutputMarqueeProgressWizardPage;
#if UnsignedBuild == "1"
  DevelopmentConsent: TInputOptionWizardPage;
#endif

procedure InitializeWizard;
begin
#if UnsignedBuild == "1"
  DevelopmentConsent := CreateInputOptionPage(wpWelcome,
    'Unsigned development build', 'Windows cannot verify this build''s publisher.',
    'Only install this build if you obtained it from a source you trust.',
    False, False);
  DevelopmentConsent.Add('Install this unsigned development build');
#endif
  InstallProgress := CreateOutputMarqueeProgressPage('Installing Redlight',
    'Please wait while Setup verifies and installs Redlight for your Windows account.');
end;

#if UnsignedBuild == "1"
function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = DevelopmentConsent.ID) and not WizardSilent then
  begin
    Result := DevelopmentConsent.Values[0];
    if not Result then
      MsgBox('Select the box to continue with this unsigned development build.',
        mbInformation, MB_OK);
  end;
end;

function HasDevelopmentConsent: Boolean;
var
  Index: Integer;
begin
  if not WizardSilent then
  begin
    Result := DevelopmentConsent.Values[0];
    Exit;
  end;
  Result := False;
  for Index := 1 to ParamCount do
    if CompareText(ParamStr(Index), '/ALLOWUNSIGNED') = 0 then
    begin
      Result := True;
      Exit;
    end;
end;
#endif

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Arguments, FailureFile: String;
  Details: AnsiString;
  ExitCode: Integer;
begin
  Result := '';
#if UnsignedBuild == "1"
  if not HasDevelopmentConsent then
  begin
    Result := 'Unsigned development builds require explicit consent. Use the wizard or pass /ALLOWUNSIGNED.';
    Log(Result);
    Exit;
  end;
#endif
  if not WizardSilent then
  begin
    InstallProgress.SetText('Preparing the installation files...', '');
    InstallProgress.Show;
    InstallProgress.Animate;
  end;
  try
    try
      ExtractTemporaryFile('payload.zip');
      ExtractTemporaryFile('Invoke-RedlightSetup.ps1');
      FailureFile := ExpandConstant('{tmp}\setup-error.txt');
      Arguments := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' +
        ExpandConstant('{tmp}\Invoke-RedlightSetup.ps1') + '" -Archive "' +
        ExpandConstant('{tmp}\payload.zip') + '" -PackageName "{#PackageName}"' +
        ' -SHA256 "{#ArchiveHash}" -FailureFile "' + FailureFile + '"';
#if UnsignedBuild == "1"
      Arguments := Arguments + ' -AllowUnsignedPackage';
#endif
      if not WizardSilent then
        InstallProgress.SetText('Verifying and installing Redlight...', 'This can take a minute.');
      if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
        Arguments, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, ExitCode) then
        Result := 'Windows PowerShell could not start. ' + SysErrorMessage(ExitCode)
      else if ExitCode <> 0 then
      begin
        if LoadStringFromFile(FailureFile, Details) then
          Result := Utf8Decode(Details)
        else
          Result := 'Redlight setup failed (exit code ' + IntToStr(ExitCode) + ').';
      end;
    except
      Result := GetExceptionMessage;
    end;
  finally
    if not WizardSilent then
      InstallProgress.Hide;
  end;
  if Result <> '' then
    Log(Result);
end;
