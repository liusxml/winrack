#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef AppNumericVersion
  #define AppNumericVersion "1.0.0.0"
#endif
#ifndef StageDir
  #define StageDir "..\artifacts\publish\win-x64\stage"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\publish\packages"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "WinRack-1.0.0-win-x64-Setup"
#endif
#ifndef ArchAllowed
  #define ArchAllowed "x64compatible"
#endif

[Setup]
AppId={{B4F7F38E-6C94-4C93-956E-7277F48E1F63}
AppName=WinRack
AppVersion={#AppVersion}
AppVerName=WinRack {#AppVersion}
AppPublisher=chonkybird.com
AppPublisherURL=https://winrack.chonkybird.com
AppSupportURL=https://winrack.chonkybird.com
AppUpdatesURL=https://github.com/liusxml/winrack/releases
PrivilegesRequired=lowest
DefaultDirName={autopf}\WinRack
DefaultGroupName=WinRack
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
SetupIconFile=..\src\ChonkyBird.WinRack.App\Assets\WinRack.ico
UninstallDisplayIcon={app}\WinRack.App.exe
UninstallDisplayName=WinRack
ArchitecturesAllowed={#ArchAllowed}
ArchitecturesInstallIn64BitMode={#ArchAllowed}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern dynamic
ChangesEnvironment=yes
CloseApplications=yes
RestartApplications=no
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
VersionInfoVersion={#AppNumericVersion}
VersionInfoCompany=chonkybird.com
VersionInfoDescription=WinRack Installer
VersionInfoProductName=WinRack

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "chinesetraditional"; MessagesFile: "compiler:Languages\ChineseTraditional.isl"

[CustomMessages]
AddCliToPathTask=Add WinRack CLI (winrack.exe) directory to user PATH

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "addcli2path"; Description: "{cm:AddCliToPathTask}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\WinRack"; Filename: "{app}\WinRack.App.exe"
Name: "{autodesktop}\WinRack"; Filename: "{app}\WinRack.App.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\WinRack.App.exe"; Description: "{cm:LaunchProgram,WinRack}"; Flags: nowait postinstall skipifsilent

[Code]
const
  EnvSubKey = 'Environment';
  FileVerbSubKey = 'Software\Classes\*\shell\AddToWinRack';
  DirectoryVerbSubKey = 'Software\Classes\Directory\shell\AddToWinRack';

function ExpandPercentEnvVars(const Value: string): string;
var
  Remaining: string;
  StartPct: Integer;
  EndPct: Integer;
  VarName: string;
  EnvVal: string;
begin
  Result := '';
  Remaining := Value;
  while Remaining <> '' do
  begin
    StartPct := Pos('%', Remaining);
    if StartPct = 0 then
    begin
      Result := Result + Remaining;
      Break;
    end;

    Result := Result + Copy(Remaining, 1, StartPct - 1);
    Delete(Remaining, 1, StartPct);
    EndPct := Pos('%', Remaining);
    if EndPct = 0 then
    begin
      Result := Result + '%' + Remaining;
      Break;
    end;

    VarName := Copy(Remaining, 1, EndPct - 1);
    Delete(Remaining, 1, EndPct);
    EnvVal := GetEnv(VarName);
    if (VarName <> '') and (EnvVal <> '') then
      Result := Result + EnvVal
    else
      Result := Result + '%' + VarName + '%';
  end;
end;

function NormalizePathSegment(const Value: string): string;
var
  S: string;
  I: Integer;
begin
  S := Trim(Value);
  while (Length(S) > 0) and (S[Length(S)] = '"') do
    Delete(S, Length(S), 1);
  while (Length(S) > 0) and (S[1] = '"') do
    Delete(S, 1, 1);
  S := ExpandPercentEnvVars(Trim(S));
  for I := 1 to Length(S) do
  begin
    if S[I] = '/' then
      S[I] := '\';
  end;
  while (Length(S) > 3) and (S[Length(S)] = '\') do
    Delete(S, Length(S), 1);
  Result := S;
end;

procedure UpdateUserPath(const TargetDir: string; const AddIfMissing: Boolean);
var
  ExistingPath: string;
  Remainder: string;
  Segment: string;
  NormalizedTarget: string;
  UpdatedPath: string;
  SepPos: Integer;
  Found: Boolean;
  Changed: Boolean;
begin
  NormalizedTarget := NormalizePathSegment(TargetDir);
  if NormalizedTarget = '' then
    Exit;

  ExistingPath := '';
  RegQueryStringValue(HKEY_CURRENT_USER, EnvSubKey, 'Path', ExistingPath);

  Remainder := ExistingPath;
  UpdatedPath := '';
  Found := False;
  Changed := False;

  while Remainder <> '' do
  begin
    SepPos := Pos(';', Remainder);
    if SepPos > 0 then
    begin
      Segment := Trim(Copy(Remainder, 1, SepPos - 1));
      Delete(Remainder, 1, SepPos);
    end
    else
    begin
      Segment := Trim(Remainder);
      Remainder := '';
    end;

    if Segment = '' then
      Continue;

    if CompareText(NormalizePathSegment(Segment), NormalizedTarget) = 0 then
    begin
      if AddIfMissing then
      begin
        if not Found then
        begin
          if UpdatedPath <> '' then
            UpdatedPath := UpdatedPath + ';';
          UpdatedPath := UpdatedPath + Segment;
        end
        else
          Changed := True;
        Found := True;
      end
      else
      begin
        Found := True;
        Changed := True;
      end;
    end
    else
    begin
      if UpdatedPath <> '' then
        UpdatedPath := UpdatedPath + ';';
      UpdatedPath := UpdatedPath + Segment;
    end;
  end;

  if AddIfMissing and (not Found) then
  begin
    if UpdatedPath <> '' then
      UpdatedPath := UpdatedPath + ';';
    UpdatedPath := UpdatedPath + TargetDir;
    Changed := True;
  end;

  if Changed then
  begin
    if UpdatedPath = '' then
      RegDeleteValue(HKEY_CURRENT_USER, EnvSubKey, 'Path')
    else if Pos('%', UpdatedPath) > 0 then
      RegWriteExpandStringValue(HKEY_CURRENT_USER, EnvSubKey, 'Path', UpdatedPath)
    else
      RegWriteStringValue(HKEY_CURRENT_USER, EnvSubKey, 'Path', UpdatedPath);
  end;
end;

procedure CleanupManagedHostEntries;
var
  AppDir: string;
  UserProfileDir: string;
  AllowCustom: string;
  CustomHome: string;
begin
  AppDir := ExpandConstant('{app}');
  if AppDir <> '' then
  begin
    UpdateUserPath(AppDir, False);
    UpdateUserPath(AppDir + '\data\run', False);
  end;

  UserProfileDir := GetEnv('USERPROFILE');
  if UserProfileDir <> '' then
    UpdateUserPath(NormalizePathSegment(UserProfileDir) + '\.winrack\run', False);

  AllowCustom := '';
  CustomHome := '';
  if RegQueryStringValue(HKEY_CURRENT_USER, EnvSubKey, 'WINRACK_ALLOW_CUSTOM_HOME', AllowCustom) and
     (Trim(AllowCustom) = '1') and
     RegQueryStringValue(HKEY_CURRENT_USER, EnvSubKey, 'WINRACK_HOME', CustomHome) and
     (Trim(CustomHome) <> '') then
  begin
    UpdateUserPath(NormalizePathSegment(CustomHome) + '\run', False);
  end;

  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, FileVerbSubKey);
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, DirectoryVerbSubKey);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addcli2path') then
    UpdateUserPath(ExpandConstant('{app}'), True);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    CleanupManagedHostEntries;
end;
