; Installeur Windows de Strapontin (Inno Setup 6).
; Installation par utilisateur, sans droits d'administrateur : les mises à jour intégrées s'installent sans invite.
; iscc /DAppVersion=0.1.0 /DSourceDir=..\dist\Strapontin /DOutputDir=..\dist installer\Strapontin.iss

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\Strapontin"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{7C1E6B9A-3F5D-4E8B-9A41-5D2B8C0F6A17}
AppName=Strapontin
AppVersion={#AppVersion}
AppVerName=Strapontin {#AppVersion}
AppPublisher=Strapontin
AppPublisherURL=https://github.com/kryz3/Strapontin
AppSupportURL=https://github.com/kryz3/Strapontin/issues
AppUpdatesURL=https://github.com/kryz3/Strapontin/releases
DefaultDirName={localappdata}\Programs\Strapontin
DefaultGroupName=Strapontin
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=Strapontin-{#AppVersion}-Setup
SetupIconFile=..\src\Strapontin.App\Assets\Strapontin.ico
UninstallDisplayIcon={app}\Strapontin.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
LicenseFile=..\..\LICENSE
MinVersion=10.0.17763

[Languages]
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; une mise à jour remplace tout le dossier de l'app (les données restent dans %LOCALAPPDATA%\Strapontin)
Type: filesandordirs; Name: "{app}\*"

[Icons]
Name: "{autoprograms}\Strapontin"; Filename: "{app}\Strapontin.exe"
Name: "{autodesktop}\Strapontin"; Filename: "{app}\Strapontin.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Strapontin.exe"; Description: "{cm:LaunchProgram,Strapontin}"; Flags: nowait postinstall skipifsilent
; mise à jour silencieuse lancée par l'app : on la relance à la fin
Filename: "{app}\Strapontin.exe"; Parameters: "--updated"; Flags: nowait; Check: WizardSilent

[UninstallRun]
; le moteur de téléchargement intégré (et lui seul : pas un autre Transmission de la machine) s'arrête avant la suppression ;
; il tourne depuis sa copie dans les données de l'app (pour qu'une mise à jour puisse remplacer {app} sans l'arrêter)
Filename: "powershell.exe"; Parameters: "-NoProfile -Command ""Get-Process transmission-daemon -ErrorAction SilentlyContinue | Where-Object {{ $_.Path -like '{app}\*' -or $_.Path -like '{localappdata}\Strapontin\Engine\*' }} | Stop-Process -Force"""; Flags: runhidden; RunOnceId: "StopEngine"
