; MIDI Grabber v0.1.0 — Inno Setup 6 Installer Script
#define MyAppName "MIDI Grabber"
#define MyAppVersion "0.1.0"
#define MyAppPublisher "John Jones"
#define MyAppExeName "MidiGrabber.exe"

[Setup]
AppId={{7B63B24D-9C1E-4A8D-9F63-8F2E41A9C201}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
LicenseFile=stage\app\LICENSE.txt
InfoAfterFile=stage\app\README.txt
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\MidiGrabber\Assets\MidiGrabber.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
OutputDir=Output
OutputBaseFilename=MIDI-Grabber-0.1.0-Setup
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "stage\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\MidiGrabber.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\MidiGrabber.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}\runtime\python\Lib\site-packages\*\__pycache__"
Type: filesandordirs; Name: "{app}\runtime\dettato\dettato\__pycache__"
Type: filesandordirs; Name: "{app}\runtime"
Type: dirifempty; Name: "{app}"
