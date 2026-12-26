; Backer Installer Script

; The version of the programs being packed, "1.2.3+commit" (see Directory.Build.props).
; Both have to come from the same build, or one of them is a leftover.
#define Agent "BackerAgent\bin\Release\net10.0\win-x64\publish\BackerAgent.dll"
#define Control "YourBacker\bin\Release\net10.0\win-x64\publish\YourBacker.dll"
#define Build GetStringFileInfo(Agent, "ProductVersion")
#if Build == "" || Build != GetStringFileInfo(Control, "ProductVersion")
  #error Publish BackerAgent and YourBacker first, both from the same commit
#endif
#define AppVer Copy(Build + "+", 1, Pos("+", Build + "+") - 1)

; Written by an agent that ran in the source folder, with the login of whoever built this.
; Installers up to 1.3.0 contained it (BAK-115).
#if FileExists(AddBackslash(SourcePath) + ExtractFilePath(Agent) + "config.json")
  #error There is a config.json in the publish folder of BackerAgent. It contains a login: delete it
#endif

[Setup]
AppName=Backer
AppVersion={#AppVer}
VersionInfoVersion={#AppVer}
AppComments={#Build}
DefaultDirName={commonpf}\Backer
DefaultGroupName=Backer
OutputDir=output
OutputBaseFilename=BackerInstaller
Compression=lzma
SolidCompression=yes
PrivilegesRequired=admin
; YourBacker runs in the tray from the login on and may not react when asked to close.
; If one file of the old .NET stays because it is in use, YourBacker does not start any more.
CloseApplications=force

[InstallDelete]
; What installers up to 1.3.0 brought by mistake, see above. The settings of this computer
; are in ProgramData and stay.
Type: files; Name: "{app}\service\config.json"
Type: files; Name: "{app}\service\appsettings.Development*.json"

[Files]
; Service binary (publish output from BackerAgent)
Source: "BackerAgent\bin\Release\net10.0\win-x64\publish\*"; \
    Excludes: "appsettings.Development*.json"; \
    DestDir: "{app}\service"; \
    Flags: ignoreversion recursesubdirs
; Deploy a default appsettings.json into ProgramData\Backer
Source: "BackerAgent\bin\Release\net10.0\win-x64\publish\appsettings.json"; \
    DestDir: "{commonappdata}\Backer"; \
    Flags: ignoreversion
; Control app binary (publish output from YourBacker - cross-platform Avalonia app)
Source: "YourBacker\bin\Release\net10.0\win-x64\publish\*"; \
    DestDir: "{app}\control"; \
    Flags: ignoreversion recursesubdirs

; Named once more so that the compile fails with "no files found matching" when a
; program was published without .NET. Such a program does not start on a computer
; without .NET, nor over an earlier version that brought its own.
Source: "BackerAgent\bin\Release\net10.0\win-x64\publish\hostfxr.dll"; \
    DestDir: "{app}\service"; Flags: ignoreversion
Source: "YourBacker\bin\Release\net10.0\win-x64\publish\hostfxr.dll"; \
    DestDir: "{app}\control"; Flags: ignoreversion

; Rclone tool
Source: "contrib\rclone.exe"; DestDir: "{app}\contrib"; Flags: ignoreversion

; Git client (MinGit) for the git transfer engine. worker/WorkerGit shells out
; to a real git CLI, and a Windows service does not inherit the installing
; user's PATH - so we ship our own instead of hoping one is installed. Fetch it
; with contrib\fetch-mingit.ps1 before compiling; without it this line fails the
; compile with "no files found matching", which is the point.
; MinGit is GPLv2 - its LICENSE.txt sits at the root of the tree and is copied
; along with the binaries. See docs/THIRD-PARTY.md for the source offer.
Source: "contrib\git\*"; DestDir: "{app}\contrib\git"; \
    Flags: ignoreversion recursesubdirs createallsubdirs

[Dirs]
Name: "{app}\service"
Name: "{app}\control"
Name: "{app}\contrib"
Name: "{app}\contrib\git"

[Icons]
Name: "{group}\YourBacker"; Filename: "{app}\control\YourBacker.exe"
Name: "{group}\Uninstall Backer"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\control\YourBacker.exe"; Description: "Launch YourBacker"; Flags: nowait postinstall skipifsilent

[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: string; ValueName: "YourBacker"; \
    ValueData: """{app}\control\YourBacker.exe"""; Flags: uninsdeletevalue


[UninstallRun]
Filename: "sc.exe"; Parameters: "stop BackerAgent"; StatusMsg: "Stopping Windows Service..."; RunOnceId: "StopService"
Filename: "sc.exe"; Parameters: "delete BackerAgent"; StatusMsg: "Removing Windows Service..."; RunOnceId: "DeleteService"

[UninstallDelete]
; The git engine's bare mirror cache (GitWorkerOptions.CacheRoot, defaulted in
; WorkerGit/DependencyInjection.cs to EnvironmentDetector.GetConfigDir). It is
; disposable by design and can reach gigabytes, so it goes with the uninstall.
Type: filesandordirs; Name: "{commonappdata}\Backer\Config\git-cache*"

[Code]
var
  AgentWasStopped: Boolean;
  FailedItem: string;

{ True when the last non-whitespace character of S is a comma. Written out
  rather than using TrimRight so this works on every Inno version. }
function EndsWithComma(S: string): Boolean;
var
  i: Integer;
begin
  Result := False;
  for i := Length(S) downto 1 do
  begin
    if (S[i] = ' ') or (S[i] = #9) or (S[i] = #13) or (S[i] = #10) then
      Continue;
    Result := (S[i] = ',');
    exit;
  end;
end;

{ Rewrites one "Key": "value" line of a JSON file in place, preserving the
  original indentation and trailing comma. Deliberately line-based rather than
  a real JSON edit - Inno Setup has no JSON support, and both keys we patch
  (RClonePath, GitPath) ship in appsettings.json as a single-line string. }
procedure UpdateJsonStringSetting(
  AppSettingsFile: string;
  Key: string;
  Value: string);
var
  EscapedValue: string;
  Indent: string;
  Suffix: string;
  Json: TStringList;
  i: Integer;
  KeyPos: Integer;
begin
  if not FileExists(AppSettingsFile) then
    exit;

  Json := TStringList.Create;
  try
    Json.LoadFromFile(AppSettingsFile);

    // Escape backslashes for valid JSON
    EscapedValue := Value;
    StringChangeEx(EscapedValue, '\', '\\', True);

    for i := 0 to Json.Count - 1 do
    begin
      KeyPos := Pos('"' + Key + '"', Json[i]);
      if KeyPos > 0 then
      begin
        Indent := Copy(Json[i], 1, KeyPos - 1);
        if EndsWithComma(Json[i]) then
          Suffix := ','
        else
          Suffix := '';
        Json[i] := Indent + '"' + Key + '": "' + EscapedValue + '"' + Suffix;
        Break;
      end;
    end;

    Json.SaveToFile(AppSettingsFile);
  finally
    Json.Free;
  end;
end;

{ Points the agent at the two tools this installer bundles. }
procedure UpdateAppSettings(AppSettingsFile: string);
begin
  UpdateJsonStringSetting(AppSettingsFile, 'RClonePath',
    ExpandConstant('{app}\contrib\rclone.exe'));
  UpdateJsonStringSetting(AppSettingsFile, 'GitPath',
    ExpandConstant('{app}\contrib\git\cmd\git.exe'));
end;

{ The agent probes `git --version` at startup and, on failure, simply never
  advertises the "git" capability - git rules then queue forever with nothing
  visible to the user. Check here instead, where we can still say so. }
procedure VerifyBundledGit();
var
  GitExe: string;
  ResultCode: Integer;
begin
  GitExe := ExpandConstant('{app}\contrib\git\cmd\git.exe');

  if not FileExists(GitExe) then
  begin
    if not WizardSilent then
      MsgBox('The bundled git client is missing from ' + GitExe + '.' #13#10
             + 'Backup rules using git repositories will stay queued and never run.',
             mbError, MB_OK);
    exit;
  end;

  if not Exec(GitExe, '--version', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
  begin
    if not WizardSilent then
      MsgBox('The bundled git client did not run (' + GitExe + ').' #13#10
             + 'Backup rules using git repositories will stay queued and never run.',
             mbError, MB_OK);
  end;
end;

{ The exit code of a Windows tool, or -1 when it could not be started. }
function RunTool(Tool: string; Params: string): Integer;
begin
  if not Exec(ExpandConstant('{sys}\' + Tool), Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := -1;
end;

{ /L: of a link, change the link itself and not what it points to. }
function Icacls(Item: string; Params: string): Boolean;
begin
  Result := RunTool('icacls.exe', '"' + Item + '" ' + Params + ' /L /Q') = 0;
  if not Result then
    FailedItem := Item;
end;

function TakeOwnership(Item: string): Boolean;
begin
  Result := Icacls(Item, '/setowner *S-1-5-32-544') and Icacls(Item, '/reset');
end;

{ The same for everything directly inside Folder, so that no file of an earlier
  installation stays readable. }
function TakeOwnershipInside(Folder: string): Boolean;
var
  Found: TFindRec;
begin
  Result := True;
  if not FindFirst(Folder + '\*', Found) then
    exit;

  try
    repeat
      if (Found.Name <> '.') and (Found.Name <> '..') then
        Result := TakeOwnership(Folder + '\' + Found.Name) and Result;
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

{ $400 is FILE_ATTRIBUTE_REPARSE_POINT. }
function IsNoLink(Path: string): Boolean;
var
  Found: TFindRec;
begin
  Result := True;
  if FindFirst(Path, Found) then
  begin
    Result := (Found.Attributes and $400) = 0;
    FindClose(Found);
  end;
  if not Result then
    FailedItem := Path + ' (it is a link)';
end;

{ The configuration holds the user's password and the access to their clouds,
  and by default every user of the computer can read ProgramData. Leaves the
  folder to the service (SYSTEM, S-1-5-18) and to administrators (S-1-5-32-544).
  By number, because Windows translates the names.

  Every user could also create things in there until now. A link in place of one
  of the folders would lead the service, and this setup, to files elsewhere, so
  that is refused; checked again once nobody else can replace the folders. }
function RestrictDataFolder(Folder: string): Boolean;
var
  Config, Logs: string;
begin
  Config := Folder + '\Config';
  Logs := Folder + '\Logs';
  FailedItem := Folder;
  Result := IsNoLink(Folder) and IsNoLink(Config) and IsNoLink(Logs)
    and ForceDirectories(Folder)
    and TakeOwnership(Folder)
    and Icacls(Folder, '/inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F')
    and IsNoLink(Folder)
    and TakeOwnershipInside(Folder)
    and IsNoLink(Config) and IsNoLink(Logs)
    and TakeOwnershipInside(Config)
    and TakeOwnershipInside(Logs);
  if not Result then
    exit;

  { The service runs scripts from in there, and fetches it again when needed. If
    something in it cannot be deleted, it is enough that the service does not
    find it. }
  if DirExists(Config + '\git-cache') then
    Result := DelTree(Config + '\git-cache', True, True, True)
      or RenameFile(Config + '\git-cache',
           Config + '\git-cache-' + GetDateTimeString('yyyymmddhhnnss', #0, #0));
  if not Result then
    FailedItem := Config + '\git-cache';
end;

{ Before any file is copied. A text returned here stops the setup and is shown. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  DataFolder: string;
begin
  Result := '';
  DataFolder := ExpandConstant('{commonappdata}\Backer');

  { Unlike sc.exe it waits until the service has stopped. It fails when there is
    none yet, which is fine, or when this runs again after "Back". }
  if RunTool('net.exe', 'stop BackerAgent') = 0 then
    AgentWasStopped := True;

  if not RestrictDataFolder(DataFolder) then
  begin
    Result := 'Could not restrict access to ' + DataFolder + ' because of ' + FailedItem + '. '
      + 'The password of your Backer account would be readable for every user of this computer.';
    exit;
  end;

  { Earlier versions logged the password. }
  if not DelTree(DataFolder + '\Logs\*', False, True, False) and not WizardSilent then
    SuppressibleMsgBox('Could not delete all old logs in ' + DataFolder + '\Logs.' #13#10
      + 'They can contain the password of your Backer account. Please delete them yourself.',
      mbInformation, MB_OK, IDOK);
end;

{ Also when the setup was cancelled or failed: backups must not stop silently.
  When the service runs already, this does nothing. }
procedure DeinitializeSetup();
begin
  if AgentWasStopped then
    RunTool('net.exe', 'start BackerAgent');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    UpdateAppSettings(ExpandConstant('{commonappdata}\Backer\appsettings.json'));
    UpdateAppSettings(ExpandConstant('{app}\service\appsettings.json'));

    VerifyBundledGit();

    Exec(ExpandConstant('sc.exe'),
           'create BackerAgent binPath= "' + ExpandConstant('{app}\service\BackerAgent.exe') + '" start= auto',
           '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    { Unlike sc.exe, net.exe waits until the service has started. 1056 is the
      answer of sc.exe when it runs already. }
    AgentWasStopped := False;
    if (RunTool('net.exe', 'start BackerAgent') <> 0)
      and (RunTool('sc.exe', 'start BackerAgent') <> 1056)
      and not WizardSilent then
      SuppressibleMsgBox('The BackerAgent service did not start, so no backups will run.' #13#10
        + 'The Windows event log (Application) should contain the reason.',
        mbError, MB_OK, IDOK);
  end;
end;
