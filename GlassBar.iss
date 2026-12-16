[Setup]
AppId=Matteostbl.GlassBar
AppName=GlassBar
AppVersion={#BuildVersion}
DefaultDirName={localappdata}\Programs\GlassBar
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22621
OutputDir=artifacts
OutputBaseFilename=GlassBar-Setup
SetupIconFile=assets\glassbar.ico
UninstallDisplayIcon={app}\GlassBar.Host.exe
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no
[Languages]
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
[Files]
Source: "publish\*"; DestDir: "{app}"; Excludes: "*.pdb,*.log"; Flags: ignoreversion recursesubdirs createallsubdirs
[Icons]
Name: "{userprograms}\GlassBar"; Filename: "{app}\GlassBar.Host.exe"
[Run]
Filename: "{app}\GlassBar.Host.exe"; Flags: nowait
[Code]
function InitializeSetup(): Boolean;
var
  Attempts: Integer;
begin
  Result := True;
  if ExpandConstant('{param:UPDATE|0}') = '1' then
  begin
    for Attempts := 1 to 100 do
    begin
      if not CheckForMutexes('Local\GlassBar_SingleInstance_Mutex') then
      begin
        Sleep(800);
        exit;
      end;
      Sleep(150);
    end;
    Result := False;
    MsgBox('Ferme GlassBar avant de réessayer.', mbError, MB_OK);
  end;
end;
