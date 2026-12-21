#define AppName "Hikvision Sync Manager"
#define AppExeName "HikvisionSyncManager.exe"
#define AppPublisher "Hikvision Sync Manager"
#define AppVersion "2.0.0"

[Setup]
AppId={{B0E9D6F6-4A74-4D77-A5A8-2D7B8E8D5E8C}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\Hikvision Sync Manager
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=..\outputs
OutputBaseFilename=HikvisionSyncManager-Setup
Compression=lzma
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#AppExeName}
SetupIconFile=..\src\HikvisionSync.Windows\appicon.ico

[Files]
Source: "..\outputs\windows-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked
Name: "startup"; Description: "Start the application automatically with Windows"; Flags: unchecked

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent; Tasks: startup

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "HikvisionSyncManager"; ValueData: """{app}\{#AppExeName}"" --background"; Flags: uninsdeletevalue; Tasks: startup
