; PufferOff installer (Inno Setup 6) — system-wide (per-machine) install.
; Installs for all users under Program Files (elevates via UAC), registers under HKLM
; so it appears in Add/Remove Programs and third-party uninstallers (e.g. Revo) for
; every account. Optional Start Menu and desktop shortcuts. The uninstaller removes
; everything it installed PLUS every user's PufferOff data and the .NET extraction
; cache, so nothing is left behind.

#define AppName "PufferOff"
#define AppVersion "0.1.0"
#define AppPublisher "PufferOff Team"
#define AppExe "PufferOff.exe"

[Setup]
; Stable identity for Add/Remove Programs and upgrades. Do not change this GUID.
AppId={{A3E8C1F2-7B4D-4E9A-9C21-5F6D8B2A0E13}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; System-wide: all users. Requires admin (UAC) and writes under HKLM.
; (Compiling with /DPREVIEW builds a non-elevated copy, used only to screenshot the wizard.)
#ifdef PREVIEW
PrivilegesRequired=lowest
#else
PrivilegesRequired=admin
#endif
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#SourcePath}..\dist
OutputBaseFilename=PufferOff-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
LicenseFile={#SourcePath}..\LICENSE
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
SetupIconFile={#SourcePath}..\src\PufferOff.App\Assets\PufferOff.ico
; PufferOff logo banner on the Welcome and Finish pages, replacing Inno's default box/disc image.
WizardImageFile=wizlarge-164x314.bmp,wizlarge-246x471.bmp,wizlarge-328x629.bmp
; PufferOff logo on the interior wizard pages (top-right), replacing Inno's default image.
WizardSmallImageFile=wizsmall-55.bmp,wizsmall-83.bmp,wizsmall-110.bmp,wizsmall-138.bmp,wizsmall-165.bmp,wizsmall-192.bmp

[Tasks]
Name: "startmenuicon"; Description: "Create a &Start Menu shortcut"; GroupDescription: "Shortcuts:"
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "{#SourcePath}..\dist\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourcePath}..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: startmenuicon
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
{ On uninstall, remove PufferOff's runtime data and .NET extraction cache from EVERY
  user profile (a per-machine install is used by any account), so no trace remains. }
procedure RemoveDataForEveryUser();
var
  FindRec: TFindRec;
  UsersDir, Base: String;
begin
  UsersDir := ExpandConstant('{sd}\Users');
  if FindFirst(UsersDir + '\*', FindRec) then
  try
    repeat
      if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0) and
         (FindRec.Name <> '.') and (FindRec.Name <> '..') then
      begin
        Base := UsersDir + '\' + FindRec.Name + '\AppData\Local';
        if DirExists(Base + '\PufferOff') then
          DelTree(Base + '\PufferOff', True, True, True);
        if DirExists(Base + '\Temp\.net\PufferOff') then
          DelTree(Base + '\Temp\.net\PufferOff', True, True, True);
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveDataForEveryUser();
end;
