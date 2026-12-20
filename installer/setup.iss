; Inno Setup script: the Next -> Next -> Finish installer.
; Built by CI:  ISCC.exe /DMyAppVersion=1.1.0 installer\setup.iss   (run from the repo root after build.ps1)

#ifndef MyAppVersion
  #define MyAppVersion "0.0.0-dev"
#endif
#define MyAppName "Linux Partition Browser"
#define MyAppExe "LinuxPartitionBrowser.exe"
#define MyTaskName "LinuxPartitionBrowser Mount"

[Setup]
AppId={{7B1E4C52-3A9D-4F6B-9C21-5E8A0D4F7A13}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher=Shanmukha Vishnu
AppPublisherURL=https://github.com/iam-shanmukha/linux-partition-browser
AppSupportURL=https://github.com/iam-shanmukha/linux-partition-browser/issues
DefaultDirName={autopf}\LinuxPartitionBrowser
DisableProgramGroupPage=yes
; The app runs as administrator, so it must live where ordinary programs cannot replace it.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible arm64
ArchitecturesInstallIn64BitMode=x64compatible arm64
MinVersion=10.0
LicenseFile=..\LICENSE
SetupIconFile=..\src\app.ico
UninstallDisplayIcon={app}\{#MyAppExe}
UninstallDisplayName={#MyAppName}
WizardStyle=modern
OutputDir=..\dist
OutputBaseFilename=LinuxPartitionBrowser-Setup-{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
; Restart Manager would relaunch the app as the non-elevated user, which fails (the app needs admin).
; The "Launch" checkbox on the last page starts it correctly instead.
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create desktop shortcuts"; GroupDescription: "Shortcuts:"; Flags: unchecked
Name: "automount"; Description: "Mount the Linux drive (L:) automatically when I sign in (no admin prompt)"; GroupDescription: "Drive letter (needs WinFsp):"; Flags: unchecked

[Files]
Source: "..\{#MyAppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"; Comment: "Browse your Linux (ext4) partition, read-only"
Name: "{autoprograms}\Mount Linux drive (L)"; Filename: "{app}\{#MyAppExe}"; Parameters: "--mount L:"; Comment: "Mount your Linux partition read-only as L:"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"; Tasks: desktopicon
Name: "{autodesktop}\Mount Linux drive (L)"; Filename: "{app}\{#MyAppExe}"; Parameters: "--mount L:"; Tasks: desktopicon

[Run]
; The optional sign-in task is created in [Code] (CurStepChanged); this removes it when the box is unticked.
Filename: "{sys}\schtasks.exe"; Parameters: "/delete /f /tn ""{#MyTaskName}"""; Flags: runhidden; Tasks: not automount; Check: MountTaskExists
; runascurrentuser: the app requires administrator (raw disk access). Post-install entries otherwise run as the
; original non-elevated user, which fails with "CreateProcess failed; code 740".
Filename: "{app}\{#MyAppExe}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent runascurrentuser

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/delete /f /tn ""{#MyTaskName}"""; Flags: runhidden; RunOnceId: "DelMountTask"

[Code]
function MountTaskExists(): Boolean;
var
  Code: Integer;
begin
  // schtasks /query exits 0 only if the task exists
  Result := Exec(ExpandConstant('{sys}\schtasks.exe'), '/query /tn "{#MyTaskName}"', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

function WinFspInstalled(): Boolean;
begin
  Result := RegKeyExists(HKLM32, 'SOFTWARE\WinFsp');
end;

// Sign-in task: runs the app with highest privileges, interactively, for the installing user only.
// Uses the ScheduledTasks cmdlets because an interactive-only task then needs no stored password.
procedure CreateMountTask();
var
  Exe, User, Ps: String;
  Code: Integer;
begin
  Exe := ExpandConstant('{app}\{#MyAppExe}');
  User := GetEnv('USERDOMAIN') + '\' + GetUserNameString();
  Ps := '-NoProfile -ExecutionPolicy Bypass -Command "' +
        '$a = New-ScheduledTaskAction -Execute ''' + Exe + ''' -Argument ''--mount L:''; ' +
        '$t = New-ScheduledTaskTrigger -AtLogOn -User ''' + User + '''; ' +
        '$p = New-ScheduledTaskPrincipal -UserId ''' + User + ''' -LogonType Interactive -RunLevel Highest; ' +
        '$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew; ' +
        'Register-ScheduledTask -TaskName ''{#MyTaskName}'' -Action $a -Trigger $t -Principal $p -Settings $s -Force | Out-Null"';
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Ps, '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    MsgBox('Could not set up automatic mounting at sign-in (code ' + IntToStr(Code) + '). ' +
           'You can still use the "Mount Linux drive (L)" shortcut.', mbError, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('automount') then
    CreateMountTask();
  if (CurStep = ssDone) and (not WizardSilent()) and (not WinFspInstalled()) then
  begin
    if MsgBox('Browsing works now.' + #13#10#13#10 +
              'To also mount the partition as a drive letter (L:), install WinFsp, a free, signed component.' + #13#10#13#10 +
              'Open the WinFsp download page now?', mbInformation, MB_YESNO) = IDYES then
      ShellExec('open', 'https://github.com/winfsp/winfsp/releases/latest', '', '', SW_SHOWNORMAL, ewNoWait, Code);
  end;
end;
