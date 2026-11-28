; DiskPulse — установщик (Inno Setup 6)
; Собирается командой:
;   "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer.iss
; Результат: F:\disk_monitor\DiskPulseSetup.exe

#define MyAppName "DiskPulse"
#define MyAppVersion "2.0.0"
#define MyAppPublisher "DiskPulse"
#define MyAppExeName "DiskPulse.exe"
#define PayloadDir "F:\disk_monitor\DiskPulse-build\payload"

[Setup]
AppId={{B7A3E5C1-4D2F-4A8B-9C6E-1F2D3A4B5C6D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=admin
OutputDir=F:\disk_monitor
OutputBaseFilename=DiskPulseSetup
SetupIconFile=F:\disk_monitor\DiskPulse\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
; Галка автозапуска включена по умолчанию при каждой установке
; (в Inno Setup задачи отмечены по умолчанию, если не указан флаг unchecked).
Name: "autostart"; Description: "Запускать DiskPulse при старте Windows (свёрнуто в трей)"; GroupDescription: "Автозапуск:"

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "Монитор активности диска"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DiskPulse"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[Code]
// Если автозапуск не выбран, убираем устаревшую запись от прежней установки
// (например, старый путь C:\мои-проги\DiskPulse.exe), чтобы Windows не запускала
// несуществующий файл. Если запись уже указывает на эту установку — не трогаем.
procedure CurStepChanged(CurStep: TSetupStep);
var
  Existing: String;
  ExePath: String;
begin
  if CurStep = ssPostInstall then
  begin
    ExePath := ExpandConstant('{app}\{#MyAppExeName}');
    if not WizardIsTaskSelected('autostart') then
    begin
      if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run',
                             'DiskPulse', Existing) then
      begin
        if Pos(Lowercase(ExePath), Lowercase(Existing)) = 0 then
          RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'DiskPulse');
      end;
    end;
  end;
end;
