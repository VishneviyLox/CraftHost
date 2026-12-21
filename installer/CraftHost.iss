; Inno Setup script for CraftHost.
; Build:  "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" installer\CraftHost.iss
; Requires published single-file EXE in dist\win-x64\CraftHost.exe (run scripts\publish.ps1 first).

#define MyAppName "CraftHost"
#define MyAppVersion "1.7.0"
#define MyAppPublisher "CraftHost"
#define MyAppURL "https://github.com/VishneviyLox/CraftHost"
#define MyAppExeName "CraftHost.exe"

[Setup]
AppId={{8E5B7A4C-2F6D-4C1B-9E3A-7D5F1C2B9A60}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\dist\installer
OutputBaseFilename=CraftHost-Setup-{#MyAppVersion}
SetupIconFile=..\src\CraftHost\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\win-x64\CraftHost.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}\docs"; Flags: ignoreversion
Source: "..\scripts\allow-firewall.ps1"; DestDir: "{app}\docs\scripts"; Flags: ignoreversion
Source: "..\scripts\transfer-xaero-map.ps1"; DestDir: "{app}\docs\scripts"; Flags: ignoreversion
Source: "..\scripts\kubejs\crafthost_admin.js"; DestDir: "{app}\docs\scripts\kubejs"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}\docs"

