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
ShowLanguageDialog=yes
LanguageDetectionMethod=uilanguage

[Languages]
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"

[CustomMessages]
fr.Desktop=Créer une icône sur le Bureau
en.Desktop=Create a desktop icon
de.Desktop=Desktop-Symbol erstellen
fr.Shortcuts=Raccourcis :
en.Shortcuts=Shortcuts:
de.Shortcuts=Verknüpfungen:
fr.Launch=Lancer le Dashboard PC
en.Launch=Launch Dashboard PC
de.Launch=Dashboard PC starten

[Tasks]
Name: "desktopicon"; Description: "{cm:Desktop}"; GroupDescription: "{cm:Shortcuts}"

[Files]
Source: "..\dist\DashboardPC.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Dashboard PC"; Filename: "{app}\DashboardPC.exe"
Name: "{autodesktop}\Dashboard PC"; Filename: "{app}\DashboardPC.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\DashboardPC.exe"; Description: "{cm:Launch}"; Flags: nowait postinstall skipifsilent shellexec

[Code]
// Langue de l'application = langue choisie dans l'installateur (au premier lancement)
procedure CurStepChanged(CurStep: TSetupStep);
var F: String;
begin
  if CurStep = ssPostInstall then
  begin
    F := ExpandConstant('{localappdata}\DashboardPC\app\parametres.json');
    if not FileExists(F) then
    begin
      ForceDirectories(ExtractFileDir(F));
      SaveStringToFile(F, '{"Lang":"' + ActiveLanguage + '"}', False);
    end;
  end;
end;
