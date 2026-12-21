#ifndef AppVersion
  #error AppVersion is required
#endif
#ifndef NumericVersion
  #error NumericVersion is required
#endif
#ifndef AppArch
  #error AppArch is required
#endif
#ifndef SourceDir
  #error SourceDir is required
#endif
#ifndef OutputDir
  #error OutputDir is required
#endif
#ifndef OutputBaseFilename
  #error OutputBaseFilename is required
#endif
#ifndef RepoRoot
  #error RepoRoot is required
#endif

[Setup]
AppId={{F771E9F2-4A91-42A6-B542-41972A78B182}
AppName=OrchardScreen
AppVerName=OrchardScreen {#AppVersion}
AppVersion={#AppVersion}
VersionInfoVersion={#NumericVersion}
AppPublisher=shenxianovo
AppPublisherURL=https://github.com/shenxianovo/OrchardScreen
AppSupportURL=https://github.com/shenxianovo/OrchardScreen/issues
AppUpdatesURL=https://github.com/shenxianovo/OrchardScreen/releases
SetupIconFile={#RepoRoot}\src\OrchardScreen.Windows\Assets\OrchardScreen.ico
UninstallDisplayIcon={app}\OrchardScreen.exe
UninstallDisplayName=OrchardScreen
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}

#if AppArch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#elif AppArch == "x64"
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#else
  #error Unsupported AppArch
#endif
MinVersion=10.0.19041
PrivilegesRequired=lowest
DefaultDirName={autopf}\OrchardScreen
DisableProgramGroupPage=yes
ShowLanguageDialog=no
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\OrchardScreen"; Filename: "{app}\OrchardScreen.exe"
Name: "{autodesktop}\OrchardScreen"; Filename: "{app}\OrchardScreen.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\OrchardScreen.exe"; Description: "{cm:LaunchProgram,OrchardScreen}"; Flags: nowait postinstall skipifsilent

[Code]
function InitializeUninstall(): Boolean;
var
  ExePath: string;
  Stream: TFileStream;
begin
  Result := True;
  ExePath := ExpandConstant('{app}\OrchardScreen.exe');
  if not FileExists(ExePath) then
    Exit;
  try
    Stream := TFileStream.Create(ExePath, fmOpenReadWrite or fmShareExclusive);
    Stream.Free;
  except
    if not UninstallSilent then
      MsgBox('OrchardScreen is currently running. Close it and run uninstall again.', mbError, MB_OK);
    Result := False;
  end;
end;
