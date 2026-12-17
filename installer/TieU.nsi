; 只从独立暂存区取明确列出的载荷，不执行旧卸载器，不下载运行时。
Unicode true
RequestExecutionLevel user
ManifestSupportedOS all
ManifestDPIAware true
SetCompressor /SOLID lzma
SetDateSave off
CRCCheck force
AllowSkipFiles off
AllowRootDirInstall false
ShowInstDetails nevershow
ShowUninstDetails nevershow

!include "LogicLib.nsh"
!include "WinVer.nsh"
!include "x64.nsh"
!include "MUI2.nsh"

!ifdef LABROOT
  !define PRODUCT "贴友 2 · 隔离验证"
  !define REGISTRATION "Software\TieU.InstallerLab\V2\Uninstall"
  InstallDir "${LABROOT}\Apps\TieU"
!else
  !define PRODUCT "贴友 2"
  !define REGISTRATION "Software\Microsoft\Windows\CurrentVersion\Uninstall\{E9B33837-7AA0-4F14-A4FA-8286F349F134}"
  InstallDir "$LOCALAPPDATA\Programs\TieU"
!endif

Name "${PRODUCT}"
Caption "安装${PRODUCT}"
UninstallCaption "卸载${PRODUCT}"
BrandingText "TieU  ${VERSION}   ·   x64"
InstallDirRegKey HKCU "${REGISTRATION}" "InstallLocation"
OutFile "${BUILD}\${SETUP}"
VIProductVersion "${VERSION}.0"
VIAddVersionKey /LANG=2052 "ProductName" "${PRODUCT}"
VIAddVersionKey /LANG=2052 "CompanyName" "TieU"
VIAddVersionKey /LANG=2052 "LegalCopyright" "© 2026 TieU contributors"
VIAddVersionKey /LANG=2052 "FileDescription" "${PRODUCT} 安装程序"
VIAddVersionKey /LANG=2052 "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=2052 "ProductVersion" "${VERSION}"

!define MUI_ICON "assets\tieu-2\tieu.ico"
!define MUI_UNICON "assets\tieu-2\tieu.ico"
!define MUI_ABORTWARNING
!define MUI_PAGE_HEADER_TEXT "安装${PRODUCT}"
!define MUI_PAGE_HEADER_SUBTEXT "仅供当前用户使用，保留历史记录和开机设置。"
!define MUI_DIRECTORYPAGE_TEXT_TOP "请先退出贴友。选择空目录，或在原位置更新贴友 2。$\r$\n桌面和开始菜单将添加快捷方式。$\r$\n旧版会保留，安装后可在设置中导入旧版历史。"
!define MUI_DIRECTORYPAGE_TEXT_DESTINATION "安装位置"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "贴友已安装"
!define MUI_FINISHPAGE_TEXT "打开贴友后，可在设置中导入旧版历史。$\r$\n$\r$\n使用新版时，请先退出旧版，避免快捷键冲突。"
!ifndef LABROOT
  !define MUI_FINISHPAGE_RUN "$INSTDIR\TieU.exe"
  !define MUI_FINISHPAGE_RUN_TEXT "现在启动贴友"
  !define MUI_FINISHPAGE_RUN_NOTCHECKED
!endif
!insertmacro MUI_PAGE_FINISH

!define MUI_UNCONFIRMPAGE_TEXT_TOP "请先退出贴友 2。卸载会移除本次安装的程序和快捷方式，保留历史、设置、备份和旧版程序。"
!define MUI_UNCONFIRMPAGE_TEXT_LOCATION "安装位置"
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

!macro StopWith code message
  ; Windows cannot remove the current working directory during plug-in cleanup.
  SetOutPath "$TEMP"
  SetErrorLevel ${code}
  IfSilent +2
    MessageBox MB_OK|MB_ICONSTOP "${message}" /SD IDOK
  Quit
!macroend

!macro Preflight
  !ifdef COMPILE_ONLY
    SetErrorLevel 99
    Quit
  !endif
  SetShellVarContext current
  ${IfNot} ${IsNativeAMD64}
  ${OrIfNot} ${AtLeastWin10}
    !insertmacro StopWith 10 "贴友需要 Windows 10 或 11 的 x64 版本。"
  ${EndIf}
  SetRegView 64
  ClearErrors
  ReadRegDWORD $0 HKLM "SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" "Release"
  ${If} ${Errors}
  ${OrIf} $0 < 528040
    !insertmacro StopWith 11 "请先从微软安装 .NET Framework 4.8 或更新的兼容版本，再重试。"
  ${EndIf}
!macroend

Function .onInit
  !insertmacro Preflight
FunctionEnd

Function un.onInit
  !insertmacro Preflight
FunctionEnd

!macro Agent
  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  File "/oname=InstallAgent.exe" "${BUILD}\InstallAgent.exe"
!macroend

!macro Apply action
  ${If} ${Errors}
    !insertmacro StopWith 12 "无法解压临时文件。请检查磁盘空间和写入权限。"
  ${EndIf}
  ; 首尾标识避免路径末尾的反斜线转义引号。助手还会检查参数数量和规范路径。
  ClearErrors
  ExecWait '"$PLUGINSDIR\InstallAgent.exe" ${action} "@$INSTDIR#"' $0
  ${If} ${Errors}
    !insertmacro StopWith 13 "无法运行安装组件。请检查系统运行时和文件权限。"
  ${EndIf}
  ${Switch} $0
    ${Case} 0
      SetErrorLevel 0
      ${Break}
    ${Case} 20
      !insertmacro StopWith 20 "贴友或相关文件正被使用。请从托盘退出贴友，关闭其他安装窗口后重试。"
    ${Case} 21
      !insertmacro StopWith 21 "请使用本地磁盘上的独立目录，避开旧版、便携版、系统目录和目录链接。"
    ${Case} 22
      !insertmacro StopWith 22 "目录内有其他文件。请更换空目录，或将额外文件移出原安装目录后再更新。"
    ${Case} 23
      !insertmacro StopWith 23 "安装登记与所选目录不匹配。请使用贴友 2 的原安装位置。"
    ${Case} 24
      !insertmacro StopWith 24 "安装文件或清单已变化。请保留现有文件，核实安装包和目录后再试。"
    ${Case} 25
      !insertmacro StopWith 25 "已安装更高版本。请先备份历史记录，再使用与数据兼容的版本。"
    ${Case} 27
      !insertmacro StopWith 27 "操作中断，未能完整恢复。请保留原安装目录和旁边的 .tieu- 备份目录。"
    ${Default}
      !insertmacro StopWith 26 "无法完成文件或系统设置的写入。请检查可用空间、文件占用和目录权限。"
  ${EndSwitch}
!macroend

Section
  ClearErrors
  !insertmacro Agent
  SetOutPath "$PLUGINSDIR\payload"
  !include "${BUILD}\payload.nsh"
  WriteUninstaller "$PLUGINSDIR\payload\uninstall.exe"
  SetOutPath "$PLUGINSDIR"
  !insertmacro Apply install
  SetOutPath "$INSTDIR"
SectionEnd

Section "Uninstall"
  ClearErrors
  !insertmacro Agent
  !insertmacro Apply uninstall
  SetOutPath "$TEMP"
SectionEnd
