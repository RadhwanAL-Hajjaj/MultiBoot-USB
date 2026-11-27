; Inno Setup script for MultiBoot USB
; Build:  ISCC.exe installer\MultiBoot.iss   (expects the staged build in artifacts\stage, see tools\make-release.ps1)

#define AppName "MultiBoot USB"
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppPublisher "MultiBoot-USB contributors"
#ifndef RepoUrl
  #define RepoUrl "https://github.com"
#endif

[Setup]
AppId={{6F2C9E4B-6B7D-4A6E-9B53-2B7F0C3D9A11}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#RepoUrl}
AppSupportURL={#RepoUrl}/issues
AppUpdatesURL={#RepoUrl}/releases
DefaultDirName={autopf}\MultiBoot USB
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir=..\artifacts\installer
OutputBaseFilename=MultiBoot-USB-Setup-{#AppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; The app writes raw disks and needs admin anyway; install machine-wide
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
UninstallDisplayIcon={app}\MultiBoot.exe
UninstallDisplayName={#AppName}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\artifacts\stage\MultiBoot.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\artifacts\stage\multiboot-cli.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\artifacts\stage\bootfiles\*"; DestDir: "{app}\bootfiles"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\MultiBoot.exe"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\MultiBoot.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MultiBoot.exe"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent shellexec
