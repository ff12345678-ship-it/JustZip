; This Source Code Form is subject to the terms of the Mozilla Public
; License, v. 2.0. If a copy of the MPL was not distributed with this
; file, You can obtain one at https://mozilla.org/MPL/2.0/.
;
; JustZip 安装包脚本（Inno Setup 6.3 及以上）。
; 用法：.\tools\publish.ps1 -SelfContained -Installer
; 本文件必须保存为带 BOM 的 UTF-8，否则中文会乱码。

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

#define SourceDir "..\..\publish\portable-x64"
#define ShellClsid "{{A2CEA23F-D922-41C6-97ED-D8ABE3FF6A84}"

[Setup]
AppId={{7B0E6C52-3F4A-4B8E-9C1D-5A2E8F6D4B17}
AppName=JustZip
AppVersion={#AppVersion}
AppPublisher=JustZip contributors
; 只装给当前用户，不需要管理员权限
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\JustZip
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
; 必须按 64 位安装，否则 CLSID 注册项会落到 32 位视图，资源管理器读不到
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
ChangesAssociations=yes
SetupIconFile=..\..\src\JustZip.App\Assets\JustZip.ico
UninstallDisplayIcon={app}\JustZip.exe
OutputDir=..\..\publish
OutputBaseFilename=JustZip-{#AppVersion}-setup-x64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Languages]
; 简体中文翻译不一定随 Inno Setup 附带，没有时退回英文界面
#ifexist CompilerPath + "Languages\ChineseSimplified.isl"
Name: "chs"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "contextmenu"; Description: "添加到资源管理器右键菜单"
Name: "desktopicon"; Description: "创建桌面快捷方式"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\JustZip"; Filename: "{app}\JustZip.exe"
Name: "{autodesktop}\JustZip"; Filename: "{app}\JustZip.exe"; Tasks: desktopicon

[Registry]
; 与主程序设置页写入的项一致（SystemIntegrationService）
Root: HKCU; Subkey: "Software\Classes\CLSID\{#ShellClsid}\InprocServer32"; ValueType: string; ValueData: "{app}\JustZip.ShellExt.dll"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\CLSID\{#ShellClsid}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shellex\ContextMenuHandlers\JustZip"; ValueType: string; ValueData: "{#ShellClsid}"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shellex\ContextMenuHandlers\JustZip"; ValueType: string; ValueData: "{#ShellClsid}"; Tasks: contextmenu

[Run]
Filename: "{app}\JustZip.exe"; Description: "启动 JustZip"; Flags: nowait postinstall skipifsilent

[Code]
const
  Clsid = '{A2CEA23F-D922-41C6-97ED-D8ABE3FF6A84}';
  ProgId = 'JustZip.Archive';
  MovedKey = 'Software\JustZip\InstallerMovedFiles';

{ 资源管理器会占用右键菜单 DLL：占用中的文件不能覆盖或删除，但可以改名。 }
{ 改名出来的每个文件都记到注册表，之后只删记录过的文件，绝不按通配符删。 }
function EvictToTemp(const FileName: String): Boolean;
var
  TempDir: String;
begin
  { 跨盘移动占用中的文件会变成“复制成功、原文件还在”，所以只在同一个盘内移动 }
  TempDir := ExpandConstant('{%TEMP}');
  Result := (CompareText(ExtractFileDrive(FileName), ExtractFileDrive(TempDir)) = 0) and
    RenameFile(FileName, TempDir + '\' + ExtractFileName(FileName));
end;

{ 清理以前改名留下的副本；仍被占用且正在卸载时挪到临时目录，让安装目录能删掉 }
procedure CleanAsideCopies(const Uninstalling: Boolean);
var
  Names: TArrayOfString;
  I: Integer;
begin
  if not RegGetValueNames(HKCU, MovedKey, Names) then
    exit;
  for I := 0 to GetArrayLength(Names) - 1 do
    if (not FileExists(Names[I])) or DeleteFile(Names[I]) or (Uninstalling and EvictToTemp(Names[I])) then
      RegDeleteValue(HKCU, MovedKey, Names[I]);
  RegDeleteKeyIfEmpty(HKCU, MovedKey);
end;

procedure MoveShellExtAside(const Uninstalling: Boolean);
var
  Dll, Aside: String;
begin
  CleanAsideCopies(Uninstalling);
  Dll := ExpandConstant('{app}\JustZip.ShellExt.dll');
  if not FileExists(Dll) then
    exit;
  if DeleteFile(Dll) then
    exit;
  Aside := ExpandConstant('{app}\JustZip.ShellExt.') + GetDateTimeString('yyyymmddhhnnss', #0, #0) + '.old';
  if not RenameFile(Dll, Aside) then
    exit;
  if not (Uninstalling and EvictToTemp(Aside)) then
    RegWriteStringValue(HKCU, MovedKey, Aside, '');
end;
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  MoveShellExtAside(False);
  Result := '';
end;

{ 注册值指向的模块（去掉引号和参数后）必须正是本次安装的那个文件， }
{ 放在安装目录子文件夹里的便携版因此不会被误清。 }
function PointsToFile(const SubKey, FileName: String): Boolean;
var
  Value: String;
  Quote: Integer;
begin
  Result := False;
  if not RegQueryStringValue(HKCU, SubKey, '', Value) then
    exit;
  if (Length(Value) > 0) and (Value[1] = '"') then
  begin
    Delete(Value, 1, 1);
    Quote := Pos('"', Value);
    if Quote > 0 then
      Value := Copy(Value, 1, Quote - 1);
  end;
  Result := CompareText(Value, ExpandConstant('{app}\') + FileName) = 0;
end;
{ 只清理指向本安装目录的注册项，避免误删便携版注册的内容 }
procedure RemoveContextMenu;
begin
  if not PointsToFile('Software\Classes\CLSID\' + Clsid + '\InprocServer32', 'JustZip.ShellExt.dll') then
    exit;
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\*\shellex\ContextMenuHandlers\JustZip');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Directory\shellex\ContextMenuHandlers\JustZip');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\CLSID\' + Clsid);
end;

procedure RemoveExtension(const Ext: String);
var
  Value: String;
begin
  if RegQueryStringValue(HKCU, 'Software\Classes\' + Ext, '', Value) and (CompareText(Value, ProgId) = 0) then
    RegDeleteValue(HKCU, 'Software\Classes\' + Ext, '');
  RegDeleteValue(HKCU, 'Software\Classes\' + Ext + '\OpenWithProgids', ProgId);
end;

procedure RemoveFileAssociations;
begin
  if not PointsToFile('Software\Classes\' + ProgId + '\shell\open\command', 'JustZip.exe') then
    exit;
  { 与 SystemIntegrationService.SupportedExtensions 保持一致 }
  RemoveExtension('.zip');
  RemoveExtension('.7z');
  RemoveExtension('.rar');
  RemoveExtension('.tar');
  RemoveExtension('.gz');
  RemoveExtension('.tgz');
  RemoveExtension('.bz2');
  RemoveExtension('.xz');
  RemoveExtension('.zst');
  RemoveExtension('.iso');
  RemoveExtension('.cab');
  RemoveExtension('.wim');
  RemoveExtension('.001');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\' + ProgId);
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\JustZip\Capabilities');
  RegDeleteValue(HKCU, 'Software\RegisteredApplications', 'JustZip');
end;

{ 装在其他盘且 DLL 仍被占用时会剩下改名副本：登记下次登录时清理一次（只写 HKCU）。 }
{ 命令里只列记录过的具体文件；rd 不带 /s，目录非空时不会删除任何东西。 }
procedure ScheduleLeftoverCleanup;
var
  Names: TArrayOfString;
  I: Integer;
  Dir, Files, Command: String;
begin
  if not RegGetValueNames(HKCU, MovedKey, Names) then
    exit;
  Dir := ExpandConstant('{app}');
  Files := '';
  for I := 0 to GetArrayLength(Names) - 1 do
    if FileExists(Names[I]) then
      Files := Files + ' "' + Names[I] + '"';
  { 记录到此用完 }
  RegDeleteKeyIncludingSubkeys(HKCU, MovedKey);
  if Files = '' then
    exit;
  Command := ExpandConstant('{cmd}') + ' /d /c del /q' + Files + ' & rd "' + Dir + '"';
  { RunOnce 命令最长 260 字符；路径含百分号会被当作环境变量，宁可不清理 }
  if (Length(Command) <= 260) and (Pos('%', Command) = 0) then
    RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\RunOnce', 'JustZipCleanup', Command);
end;
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    ScheduleLeftoverCleanup;

  { 用户设置和密码本（%APPDATA%\JustZip）保留 }
  if CurUninstallStep = usUninstall then
  begin
    RemoveContextMenu;
    RemoveFileAssociations;
    MoveShellExtAside(True);
  end;
end;
