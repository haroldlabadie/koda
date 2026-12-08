; Koda Windows Installer (Inno Setup 6)
; Build with:
;   ISCC.exe /DAppVersion=0.1.0 /DPublishDir=..\publish\win-x64-single installer\Koda.iss

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\publish\win-x64-single"
#endif

#ifndef OutputDir
  #define OutputDir "..\publish\installer"
#endif

[Setup]
AppId={{8C9B7453-A1E7-4A6F-B64C-46B7D59C3C12}
AppName=Koda
AppVersion={#AppVersion}
AppVerName=Koda {#AppVersion}
AppPublisher=Koda
AppPublisherURL=https://github.com/haroldlabadie/koda
AppSupportURL=https://github.com/haroldlabadie/koda/issues
DefaultDirName={autopf}\Koda
DefaultGroupName=Koda
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
OutputDir={#OutputDir}
OutputBaseFilename=Koda-Setup-{#AppVersion}-win-x64
SetupIconFile=..\src\Koda.App\Assets\koda.ico
UninstallDisplayIcon={app}\Koda.exe
UninstallDisplayName=Koda
LicenseFile=..\LICENSE
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no
VersionInfoVersion={#AppVersion}.0

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\Koda.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Koda"; Filename: "{app}\Koda.exe"
Name: "{autodesktop}\Koda"; Filename: "{app}\Koda.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Koda.exe"; Description: "{cm:LaunchProgram,Koda}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/IM Koda.exe /F"; Flags: runhidden; RunOnceId: "StopKoda"
Filename: "schtasks.exe"; Parameters: "/Delete /F /TN ""KodaAutoStart"""; Flags: runhidden; RunOnceId: "RemoveKodaAutoStart"
