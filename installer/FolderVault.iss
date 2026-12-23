; FolderVault 安装器（A-07）。由 build.ps1 -Publish -Installer 调用 ISCC.exe 编译。
; 需要 Inno Setup 6.3 或更新（用到 ArchitecturesAllowed=x64compatible 与 {userpf}）。
; 本文件含中文，必须保存为带 BOM 的 UTF-8，否则 ISCC 会按 ANSI 解析成乱码。
;
; 约定：
;   - 只装程序本体、快捷方式与卸载项。右键菜单与 .fvlock 关联由程序自己在首次创建保险箱时
;     注册（ShellMenu），安装器不写这些注册表项，避免与便携版互相覆盖。
;   - 卸载时用 --unregister <本安装的 exe> 清掉指向本安装的右键项（带路径，避免误伤便携版），
;     否则它们会指向已删除的 exe。
;   - 永不删除保险箱数据：%LOCALAPPDATA%\FolderVault 与各盘 .fvaulthide-u-* 一律原样保留。

#ifndef MyAppVersion
  #define MyAppVersion "2.16.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist"
#endif

#define MyAppName "FolderVault"
#define MyAppTitle "FolderVault 文件夹保险箱"
#define MyAppExeName "FolderVault.exe"

[Setup]
AppId={{7C2F4A19-5D3E-4B8A-9F61-3A0C8E2D5B47}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppTitle} {#MyAppVersion}
DefaultDirName={userpf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; 每用户安装：不弹 UAC，也不需要管理员权限。
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputBaseFilename=FolderVault-Setup-{#MyAppVersion}
SetupIconFile=..\src\FolderVault\app.ico
UninstallDisplayName={#MyAppTitle}
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; 程序正在运行时由 Restart Manager 提示关闭，关闭后不自动重启它。
CloseApplications=yes
RestartApplications=no

[Languages]
; 官方 Inno 安装包里没有简体中文语言文件，这里随仓库附带一份（来源见 README「安装器」一节）。
Name: "ChineseSimplified"; MessagesFile: "Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"

[Files]
Source: "{#SourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
; 右键菜单与 .fvlock 关联优先用同目录的 app.ico，缺失时退回 exe 自身图标。
Source: "{#SourceDir}\app.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "使用说明.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\app.ico"
Name: "{group}\使用说明"; Filename: "{app}\使用说明.txt"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\app.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--unregister ""{app}\{#MyAppExeName}"""; Flags: runhidden waituntilterminated skipifdoesntexist; RunOnceId: "FolderVaultUnregister"

[Code]
var
  DataExisted: Boolean;

function InitializeUninstall(): Boolean;
var
  Msg: String;
begin
  DataExisted := DirExists(ExpandConstant('{localappdata}\FolderVault'));
  Result := True;
  if UninstallSilent then
    exit;

  Msg := '卸载 FolderVault 不会删除任何保险箱数据：' + #13#10 +
         '加密容器、各磁盘根目录下的保险箱目录（以及你用「更改数据位置」指定过的自定义目录）' + #13#10 +
         '和 %LOCALAPPDATA%\FolderVault 配置、原处的 .fvlock 文件都会原样保留。' + #13#10#13#10 +
         '指向本次安装的右键菜单与 .fvlock 关联会一并注销；' + #13#10 +
         '其他位置的 FolderVault（便携版）不受影响。' + #13#10#13#10 +
         '如果保险箱里还有加密文件，或者有文件夹处于「防误删锁定」状态，' + #13#10 +
         '建议先启动程序，用「帮助 → 卸载与清理向导」处理完再卸载。' + #13#10#13#10 +
         '确定要继续卸载吗？';
  Result := MsgBox(Msg, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Msg: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if (not DataExisted) or UninstallSilent then
      exit;

    Msg := '程序已卸载，保险箱数据已保留：' + #13#10 +
           ExpandConstant('{localappdata}\FolderVault') + #13#10 +
           '以及各磁盘根目录下的 .fvaulthide-u-* 目录、你曾经设置过的自定义数据目录，' + #13#10 +
           '还有各原文件夹里的 .fvlock 原位加密文件。' + #13#10 +
           '（若曾在多个自定义位置之间迁移，可在重新安装后查看配置的 VaultRoots 历史位置。）' + #13#10#13#10 +
           '重新安装后，用原来的主密码即可继续使用。' + #13#10 +
           '确认不再需要这些数据时可以手动删除——删除后无法恢复。';
    MsgBox(Msg, mbInformation, MB_OK);
  end;
end;
