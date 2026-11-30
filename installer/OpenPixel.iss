; OpenPixel — complete single-file Windows installer.
;
; release.ps1 builds the payload and passes MyAppVersion / PublishDir with /D.
; The defaults below keep a manual compile working too.
;
; Build the payload first:
;   dotnet publish OpenPixel.csproj -c Release -r win-x64 --self-contained true ^
;     -p:PublishSingleFile=false -o publish\OpenPixel-v0.5.138-win-x64
;
; Then compile:
;   "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" installer\OpenPixel.iss
;
; The resulting setup contains the self-contained .NET runtime, OpenPixel,
; every managed/native dependency, and the WebView2 loader. No separate .NET
; runtime or DLLs are needed by the person installing it.

#define MyAppName "OpenPixel"
#ifndef MyAppVersion
  #define MyAppVersion "0.5.138"
#endif
#define MyAppPublisher "JustNightt"
#define MyAppURL "https://github.com/JustNightt/OpenPixel"
#define MyAppExeName "OpenPixel.exe"
#define MyAppId "{{6E8B7A3F-6F42-4C8B-9D1A-3E7C5A9B2D14}"
#ifndef PublishDir
  #define PublishDir "..\publish\OpenPixel-v0.5.138-win-x64"
#endif

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}/releases
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Installer
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}.0
DefaultDirName={localappdata}\Programs\OpenPixel
DefaultGroupName={#MyAppName}
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableWelcomePage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\releases
OutputBaseFilename=OpenPixel-Setup-v{#MyAppVersion}
SetupIconFile=..\assets\brand\OpenPixel.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UsePreviousAppDir=no
Uninstallable=no
SetupLogging=yes

[Files]
; Everything in the self-contained publish is embedded inside this one setup.exe.
; PDBs and XML documentation are not needed at runtime.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,*.xml"

[Icons]
; Match the shortcuts OpenPixel itself creates on first launch.
Name: "{userprograms}\OpenPixel"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Comment: "OpenPixel Dynamic Island & Liquid Glass Widgets"
Name: "{group}\OpenPixel"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Comment: "Launch OpenPixel"
Name: "{group}\Uninstall OpenPixel"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--uninstall"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Comment: "Uninstall OpenPixel"

[Registry]
; The app's own uninstaller expects this exact per-user entry. Using it here
; avoids a second duplicate OpenPixel entry in Windows Settings → Apps.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: string; ValueName: "DisplayName"; ValueData: "{#MyAppName}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: string; ValueName: "DisplayVersion"; ValueData: "{#MyAppVersion}"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: string; ValueName: "Publisher"; ValueData: "{#MyAppPublisher}"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: string; ValueName: "InstallLocation"; ValueData: "{app}"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: string; ValueName: "DisplayIcon"; ValueData: "{app}\{#MyAppExeName}"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: string; ValueName: "UninstallString"; ValueData: """{app}\{#MyAppExeName}"" --uninstall"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: string; ValueName: "QuietUninstallString"; ValueData: """{app}\{#MyAppExeName}"" --uninstall --quiet"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: string; ValueName: "URLInfoAbout"; ValueData: "{#MyAppURL}"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: dword; ValueName: "NoModify"; ValueData: "1"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: dword; ValueName: "NoRepair"; ValueData: "1"
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel"; ValueType: dword; ValueName: "EstimatedSize"; ValueData: "270000"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch OpenPixel"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent
