; VideoMerger installer (Inno Setup 6)
;
; Expected layout (paths below are relative to the repository root, because
; SourceDir points one level up from this script):
;
;   <repo root>\
;     VERSION
;     README.md
;     LICENSE
;     publish\
;       VideoMerger.exe        <- GUI, single-file self-contained win-x64
;       VideoMerger.Cli.exe    <- CLI, single-file self-contained win-x64
;     installer\
;       VideoMerger.iss        <- this file
;     dist\                    <- created by the compiler (setup exe lands here)
;
; Build publish\ first (.\build.ps1 locally, or the release workflow), then:
;   ISCC.exe /DMyAppVersion=0.2.0 installer\VideoMerger.iss
; If /DMyAppVersion is not passed, the version is read from ..\VERSION;
; if that file is missing or empty, the fallback below (0.2.0) is used.
;
; ffmpeg / ffprobe are NOT bundled. They must be installed separately and
; available on PATH (see the post-install message).

#ifndef MyAppVersion
  #define VersionFileHandle
  #define VersionFileLine
  #define MyAppVersion = "0.2.0"
  #if VersionFileHandle = FileOpen(SourcePath + "\..\VERSION")
    #expr VersionFileLine = FileRead(VersionFileHandle)
    #expr FileClose(VersionFileHandle)
    #if Trim(VersionFileLine) != ""
      #define MyAppVersion = Trim(VersionFileLine)
    #endif
  #endif
#endif

#define MyAppName "VideoMerger"
#define MyAppPublisher "Aoi-Avent"
#define MyAppExeName "VideoMerger.exe"
#define MyAppCliExeName "VideoMerger.Cli.exe"

[Setup]
; NOTE: keep this AppId stable across releases so upgrades/uninstall work.
AppId={{B34A568C-D5F4-41B4-8C78-3A1525BEE02F}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}
; PrivilegesRequired=lowest + {autopf}: by default this installs per-user
; (no admin prompt); the user can choose "install for all users" in the
; dialog (or pass /ALLUSERS), which targets Program Files\VideoMerger.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
LicenseFile=LICENSE
SourceDir=..
OutputDir=dist
OutputBaseFilename=VideoMerger-{#MyAppVersion}-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#MyAppName} {#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExeName}
CloseApplications=yes

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "publish\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "publish\{#MyAppCliExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    { SuppressibleMsgBox so silent installs (e.g. via winget) do not block. }
    SuppressibleMsgBox(
      'VideoMerger requires ffmpeg and ffprobe to be installed and available on PATH.' + #13#10 +
      'They are not bundled with this installer.' + #13#10 + #13#10 +
      'If they are not installed yet, run the following in PowerShell, then restart VideoMerger:' + #13#10 + #13#10 +
      '    winget install Gyan.FFmpeg' + #13#10 + #13#10 +
      'VideoMerger には ffmpeg / ffprobe が必要です（同梱されていません）。' + #13#10 +
      '未インストールの場合は PowerShell で上記コマンドを実行し、アプリを再起動してください。',
      mbInformation, MB_OK, IDOK);
  end;
end;
