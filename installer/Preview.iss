; Inno Setup script for Preview. Built by CI:
;   iscc /DAppVersion=1.0.0 /DArch=x64 /DSourceDir=..\out\win-x64 /DOutputDir=..\dist /DKoreanIsl=<path> installer\Preview.iss
; Installs per user (no admin prompt) so the built-in updater can replace files later.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef SourceDir
  #define SourceDir "..\out\win-" + Arch
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif
#ifndef KoreanIsl
  #define KoreanIsl "compiler:Languages\Korean.isl"
#endif

#if Arch == "arm64"
  #define ArchAllowed "arm64"
#else
  #define ArchAllowed "x64compatible"
#endif

[Setup]
AppId={{8F3C2A51-6B7E-4D0A-9C1F-2E5B7A4D9C30}
AppName={cm:DisplayName}
AppVerName={cm:DisplayName} {#AppVersion}
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
AppPublisher=sky14723
AppPublisherURL=https://github.com/sky14723/Preview
AppSupportURL=https://github.com/sky14723/Preview/issues
AppUpdatesURL=https://github.com/sky14723/Preview/releases
DefaultDirName={localappdata}\Programs\Preview
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed={#ArchAllowed}
ArchitecturesInstallIn64BitMode={#ArchAllowed}
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=Preview-{#AppVersion}-win-{#Arch}-setup
SetupIconFile=..\src\Preview\Assets\Preview.ico
UninstallDisplayIcon={app}\Preview.exe
UninstallDisplayName={cm:DisplayName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no

[Languages]
Name: "korean"; MessagesFile: "{#KoreanIsl}"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
korean.DisplayName=미리보기
english.DisplayName=Preview
korean.UpdateName=미리보기 업데이트
english.UpdateName=Preview Update

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{cm:DisplayName}"; Filename: "{app}\Preview.exe"
Name: "{autoprograms}\{cm:UpdateName}"; Filename: "{app}\Preview.exe"; Parameters: "--update"
Name: "{autodesktop}\{cm:DisplayName}"; Filename: "{app}\Preview.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Preview.exe"; Description: "{cm:LaunchProgram,{cm:DisplayName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\Preview.exe"; Parameters: "--unregister"; Flags: runhidden waituntilterminated; RunOnceId: "UnregisterAssociations"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\.update-backup"
Type: filesandordirs; Name: "{localappdata}\Preview\updates"
Type: filesandordirs; Name: "{localappdata}\Preview\media-cache"
