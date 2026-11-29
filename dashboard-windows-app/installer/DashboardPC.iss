; Installateur du Dashboard PC (Inno Setup 6) : menu Démarrer, bureau, désinstallation.
; Compilé automatiquement par GitHub Actions : iscc /DAppVersion=x.y.z installer\DashboardPC.iss
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{6C1E2A57-3B4D-4F0E-9C1A-7D2B5E8F1A30}
AppName=Dashboard PC
AppVersion={#AppVersion}
AppVerName=Dashboard PC {#AppVersion}
AppPublisher=Dashboard PC (open source, licence MIT)
DefaultDirName={autopf}\Dashboard PC
DefaultGroupName=Dashboard PC
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=DashboardPC-Setup-{#AppVersion}
SetupIconFile=..\DashboardPC\Assets\app.ico
UninstallDisplayIcon={app}\DashboardPC.exe
LicenseFile=..\LICENSE.txt
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"

[Tasks]
Name: "desktopicon"; Description: "Créer une icône sur le Bureau"; GroupDescription: "Raccourcis :"

[Files]
Source: "..\dist\DashboardPC.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Dashboard PC"; Filename: "{app}\DashboardPC.exe"
Name: "{autodesktop}\Dashboard PC"; Filename: "{app}\DashboardPC.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\DashboardPC.exe"; Description: "Lancer le Dashboard PC"; Flags: nowait postinstall skipifsilent shellexec
