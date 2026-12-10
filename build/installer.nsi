Unicode true

; ============================================================================
; 课堂工具箱 安装脚本
;
; 几条刻意的取舍（都和安全软件的判定有关，改之前先看 build\安装包签名与发布说明.md）：
;   1) RequestExecutionLevel user：装到当前用户目录，全程不弹 UAC，也不需要管理员权限；
;   2) 不再 taskkill 杀进程：批量结束进程是杀软启发式里的高危行为，也容易误杀用户正在用的窗口。
;      改成「检测 exe 是否被占用 → 提示用户自己退出」，行为可解释、可复现；
;   3) 卸载旧版本不调用旧卸载器，只删它留下的目录、快捷方式和注册表项——
;      避免执行一个来路不明的旧 exe；
;   4) 版本信息写全（ProductName/FileDescription/CompanyName/OriginalFilename），
;      文件属性里能看到完整的发行者与用途，而不是一片空白；
;   5) 预留 !uninstfinalize 签名钩子：安装包签名后，卸载器也要签，否则卸载时又会弹一次「未知发布者」。
; ============================================================================

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"

!define APP_NAME   "课堂工具箱"
!define APP_VER    "5.10.21"
!define APP_VER4   "5.10.21.0"
!define APP_EXE    "课堂工具箱.exe"
!define APP_PUB    "汤姆"
!define REG_UNINST "Software\Microsoft\Windows\CurrentVersion\Uninstall\课堂工具箱"
!define REG_APP    "Software\课堂工具箱"

; 历史名字：5.3.0 之前叫「点名计时」，2.6.0 之前叫「随机点名」，更早还有一版 Electron 内核
!define OLD_NAME1  "点名计时"
!define OLD_NAME2  "随机点名"
!define OLD_DIR1   "$LOCALAPPDATA\Programs\点名计时"
!define OLD_DIR2   "$LOCALAPPDATA\Programs\随机点名"
!define OLD_ELEC   "$LOCALAPPDATA\Programs\class-roll-call"

Name "${APP_NAME}"
OutFile "..\dist\${APP_NAME}-安装包-${APP_VER}.exe"
InstallDir "$LOCALAPPDATA\Programs\${APP_NAME}"
InstallDirRegKey HKCU "${REG_APP}" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma
BrandingText "${APP_NAME} · ${APP_PUB}"
ShowInstDetails nevershow
ShowUninstDetails nevershow

VIProductVersion "${APP_VER4}"
VIAddVersionKey "ProductName"      "${APP_NAME}"
VIAddVersionKey "FileDescription"  "${APP_NAME} 安装程序（课堂点名 / 计时 / 批注）"
VIAddVersionKey "FileVersion"      "${APP_VER4}"
VIAddVersionKey "ProductVersion"   "${APP_VER}"
VIAddVersionKey "CompanyName"      "${APP_PUB}"
VIAddVersionKey "LegalCopyright"   "© 2026 ${APP_PUB}"
VIAddVersionKey "OriginalFilename" "${APP_NAME}-安装包-${APP_VER}.exe"
VIAddVersionKey "Comments"         "课堂用随机点名、分组抽选、课堂计时与讲台批注；装到当前用户目录，无需管理员权限。"

!define MUI_ICON   "..\assets\app.ico"
!define MUI_UNICON "..\assets\app.ico"
!define MUI_ABORTWARNING

!define MUI_WELCOMEPAGE_TITLE "安装 ${APP_NAME} ${APP_VER}"
!define MUI_WELCOMEPAGE_TEXT "这是一个课堂用的点名与计时小工具：随机点名、分组抽选、课堂倒计时、考试倒计时（75 / 120 / 150 分钟，可全屏），以及讲台批注。$\r$\n$\r$\n· 悬浮球常驻桌面，点一下才展开窗口$\r$\n· 支持 Excel 导入班级名单与分组$\r$\n· 使用系统自带的 WebView2 内核，安装体积很小$\r$\n$\r$\n安装位置在当前用户目录下，不会申请管理员权限，也不会修改系统设置。$\r$\n$\r$\n点「下一步」继续。"

!define MUI_DIRECTORYPAGE_TEXT_TOP "安装到下面的文件夹。装在当前用户下，不需要管理员权限，也不会影响其他用户。"
!define MUI_FINISHPAGE_TITLE "${APP_NAME} 安装完成"
!define MUI_FINISHPAGE_TEXT "装好了。$\r$\n$\r$\n桌面和开始菜单都有「${APP_NAME}」图标。$\r$\n已经设置为开机自动启动：登录 Windows 后会自动在右下角待命（可在「设置 → 开机自动启动」里关掉）。$\r$\n$\r$\n点「完成」后软件会自动打开，悬浮球会出现在屏幕边缘。$\r$\n第一次使用建议先看软件最底部的「使用说明」。"
!define MUI_FINISHPAGE_SHOWREADME ""
!define MUI_FINISHPAGE_SHOWREADME_NOTCHECKED

; 5.8.3：安装/升级完成后默认自动启动（完成页上默认勾选，用户可取消）。
; 静默安装在 Section 末尾单独处理（没有完成页）。
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "立即启动「${APP_NAME}」"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"

; 安装包签名后，用同一张证书给卸载器补签（把下面一行取消注释并改成本机路径 / 证书指纹）。
; 不签也能装，但卸载时会重新出现「未知发布者」提示。
; !uninstfinalize '"C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\signtool.exe" sign /fd sha256 /tr http://timestamp.digicert.com /td sha256 /sha1 你的证书指纹 "%1"'

Var DESKTOP_LNK_DIR

; 这台机器的桌面被重定向到了 D:\Users\Desktop，NSIS 的 $DESKTOP 有时会指向
; 并不存在的 C:\Users\<用户>\Desktop，导致快捷方式建不出来，所以从注册表自己解一遍。
Function ResolveDesktop
  StrCpy $DESKTOP_LNK_DIR "$DESKTOP"

  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders" "Desktop"
  ${If} $0 == ""
    ReadRegStr $0 HKLM "Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders" "Desktop"
  ${EndIf}
  ${If} $0 != ""
    ExpandEnvStrings $0 "$0"
    ${If} ${FileExists} "$0"
      StrCpy $DESKTOP_LNK_DIR "$0"
    ${EndIf}
  ${EndIf}

  ${If} $DESKTOP_LNK_DIR == ""
    StrCpy $DESKTOP_LNK_DIR "$PROFILE\Desktop"
  ${EndIf}
FunctionEnd

Function un.ResolveDesktop
  StrCpy $DESKTOP_LNK_DIR "$DESKTOP"

  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders" "Desktop"
  ${If} $0 == ""
    ReadRegStr $0 HKLM "Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders" "Desktop"
  ${EndIf}
  ${If} $0 != ""
    ExpandEnvStrings $0 "$0"
    ${If} ${FileExists} "$0"
      StrCpy $DESKTOP_LNK_DIR "$0"
    ${EndIf}
  ${EndIf}

  ${If} $DESKTOP_LNK_DIR == ""
    StrCpy $DESKTOP_LNK_DIR "$PROFILE\Desktop"
  ${EndIf}
FunctionEnd

; 正在运行就不让装：只检测、不杀进程。
; 好处是行为完全可解释（用户看得到提示、自己关软件），也不会触发「批量结束进程」这类启发式。
; ---------------- 旧版本占用处理（5.7.0 重写） ----------------
; 老逻辑只会弹一个"正在运行，点重试"的死胡同框，用户必须自己去托盘退出再回来点。
; 现在：先请旧版本自己体面退出（--quit），退不掉再结束进程树，全程不需要用户动手；
; 实在不行才让用户在安装界面上确认一次。

; 结果放在 $0：1 = 主程序文件现在可写（没在运行），0 = 仍被占用
Function CheckWritable
  ${IfNot} ${FileExists} "$INSTDIR\${APP_EXE}"
    StrCpy $0 "1"
    Return
  ${EndIf}

  ; 5.8.4：先摘掉只读属性。
  ; 「追加打开」在只读文件上必然失败，老逻辑会把这当成"程序正在运行"，
  ; 于是弹一个"请先退出程序"的死循环框——其实一个进程都没起。
  ; （从只读来源解压、或被安全软件/同步盘改成只读，都会踩到。）
  ClearErrors
  SetFileAttributes "$INSTDIR\${APP_EXE}" NORMAL

  ClearErrors
  FileOpen $2 "$INSTDIR\${APP_EXE}" a
  ${If} ${Errors}
    StrCpy $0 "0"
  ${Else}
    FileClose $2
    StrCpy $0 "1"
  ${EndIf}
FunctionEnd

; 等旧版本真的退出（可写探测），最多约 6 秒。结果同样放 $0
Function WaitGone
  StrCpy $1 "0"
  wg_loop:
    Sleep 400
    Call CheckWritable
    StrCmp $0 "1" wg_ok
    IntOp $1 $1 + 1
    IntCmp $1 15 wg_timeout wg_loop wg_timeout
  wg_ok:
    StrCpy $0 "1"
    Return
  wg_timeout:
    StrCpy $0 "0"
FunctionEnd

; 自动关闭旧版本：先请它自己退，不行再强制结束进程树（含 WebView2 子进程）
Function AutoCloseApp
  StrCpy $0 "0"
  ${If} ${FileExists} "$INSTDIR\${APP_EXE}"
    DetailPrint "请旧版本自行退出…"
    ; 5.7.0 及以后支持 --quit：保存状态、关内核、清托盘。
    ; 必须用 Exec（不等待）：老版本不认 --quit 会继续跑，ExecWait 会把安装器一起卡死。
    Exec '"$INSTDIR\${APP_EXE}" --quit' 
    Call WaitGone
    StrCmp $0 "1" ac_done
    DetailPrint "旧版本没有响应退出请求，执行强制结束…"
    nsExec::ExecToLog 'taskkill /F /T /IM "${APP_EXE}"'
    Pop $9
    Call WaitGone
  ${EndIf}
  ac_done:
FunctionEnd

Function CheckRunning
  ${IfNot} ${FileExists} "$INSTDIR\${APP_EXE}"
    Return
  ${EndIf}

  Call CheckWritable
  StrCmp $0 "1" cr_done          ; 可写 → 没在运行，直接装

  ; 被占用：静默安装不问，直接自动关；交互安装给用户三个选择
  IfSilent cr_auto
  MessageBox MB_YESNOCANCEL|MB_ICONEXCLAMATION \
    "检测到「${APP_NAME}」正在运行，安装前需要先关闭它。$\r$\n$\r$\n「是」现在就自动关闭它（推荐，本软件会自动保存设置和名单）$\r$\n「否」我自己去托盘退出，退出后再点「重试」$\r$\n「取消」放弃安装$\r$\n$\r$\n提示：如果正在批注、屏幕上有还没保存的笔迹，请选「否」手动退出，免得笔迹丢失。" \
    IDYES cr_auto IDNO cr_manual
  ; 点「取消」时上面两个分支都没命中，直接落到这里
  Goto cr_cancel

  cr_manual:
    MessageBox MB_RETRYCANCEL|MB_ICONINFORMATION \
      "请从右下角托盘图标右键 →「退出」关闭${APP_NAME}（不要只关窗口，关窗口只是收成小球），然后点「重试」继续安装。" \
      IDRETRY cr_auto
    Goto cr_cancel

  cr_auto:
    Call AutoCloseApp
    StrCmp $0 "1" cr_done
    IfSilent cr_softfail
    MessageBox MB_RETRYCANCEL|MB_ICONSTOP \
      "自动关闭没有成功，「${APP_NAME}」仍在运行，文件被它占着。$\r$\n$\r$\n请手动从托盘退出后点「重试」；点「取消」放弃安装。" \
      IDRETRY cr_auto
    Goto cr_cancel

  cr_softfail:
    DetailPrint "静默安装：未能关闭正在运行的程序，继续尝试安装（可能失败）"
    Return

  cr_cancel:
    Abort

  cr_done:
FunctionEnd

Function .onInit
  SetShellVarContext current
  Call ResolveDesktop

  ; 2.5.0 及更早的版本叫「随机点名」，2.6.0~5.2.x 叫「点名计时」。
  ; 升级到 5.3.0 时把它们留下的图标、安装目录、注册表和开机自启都清掉，
  ; 免得开始菜单里出现两三个一模一样的图标、开机时两个版本一起启动。
  Delete "$DESKTOP_LNK_DIR\${OLD_NAME1}.lnk"
  Delete "$DESKTOP\${OLD_NAME1}.lnk"
  Delete "$SMPROGRAMS\${OLD_NAME1}.lnk"
  RMDir /r "$SMPROGRAMS\${OLD_NAME1}"
  Delete "$DESKTOP_LNK_DIR\${OLD_NAME2}.lnk"
  Delete "$DESKTOP\${OLD_NAME2}.lnk"
  Delete "$SMPROGRAMS\${OLD_NAME2}.lnk"
  RMDir /r "$SMPROGRAMS\${OLD_NAME2}"

  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${OLD_NAME1}"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\${OLD_NAME2}"
  DeleteRegKey HKCU "Software\${OLD_NAME1}"
  DeleteRegKey HKCU "Software\${OLD_NAME2}"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "${OLD_NAME1}"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "${OLD_NAME2}"

  ; 旧版本的安装目录：直接删（不执行旧卸载器）。用户数据在 %APPDATA%，不受影响。
  RMDir /r "${OLD_DIR1}"
  RMDir /r "${OLD_DIR2}"
  RMDir /r "${OLD_ELEC}"

  ; 同名残留的快捷方式，稍后重建
  Delete "$DESKTOP_LNK_DIR\${APP_NAME}.lnk"
  Delete "$DESKTOP_LNK_DIR\课堂批注.lnk"
  Delete "$DESKTOP\${APP_NAME}.lnk"
  Delete "$SMPROGRAMS\${APP_NAME}.lnk"

  Call CheckRunning
FunctionEnd

Section "Install"
  SetOutPath "$INSTDIR"

  File "..\bin\Release\net48\${APP_EXE}"
  File "..\bin\Release\net48\${APP_EXE}.config"
  File "..\bin\Release\net48\Microsoft.Web.WebView2.Core.dll"
  File "..\bin\Release\net48\Microsoft.Web.WebView2.WinForms.dll"
  File "..\bin\Release\net48\WebView2Loader.dll"
  File "..\bin\Release\net48\anno.ico"

  SetOutPath "$INSTDIR\web"
  File /r "..\bin\Release\net48\web\*.*"

  SetOutPath "$INSTDIR"

  CreateDirectory "$SMPROGRAMS\${APP_NAME}"
  CreateShortcut "$SMPROGRAMS\${APP_NAME}\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
  CreateShortcut "$SMPROGRAMS\${APP_NAME}\卸载 ${APP_NAME}.lnk" "$INSTDIR\Uninstall.exe"
  CreateShortcut "$DESKTOP_LNK_DIR\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0

  /* 5.10.16：桌面再放一个「课堂批注」，目标是批注存档文件夹（不是 exe）。
     老师下课想翻昨天的板书，从桌面直接进去最快。
     已存在就跳过——用户可能自己改过目标/图标，安装程序不该覆盖。 */
  ${IfNot} ${FileExists} "$DESKTOP_LNK_DIR\课堂批注.lnk"
    CreateDirectory "$PICTURES\课堂批注"
    CreateShortCut "$DESKTOP_LNK_DIR\课堂批注.lnk" "$PICTURES\课堂批注" "" "$INSTDIR\anno.ico" 0 SW_SHOWNORMAL "" "课堂工具箱 · 批注存档"
  ${EndIf}

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; 装完即登记开机自启（写 HKCU，不需要管理员权限；任务管理器「启动」里可见、可关）
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "${APP_NAME}" '"$INSTDIR\${APP_EXE}"'

  WriteRegStr HKCU "${REG_APP}" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${REG_UNINST}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "${REG_UNINST}" "DisplayVersion" "${APP_VER}"
  WriteRegStr HKCU "${REG_UNINST}" "Publisher" "${APP_PUB}"
  WriteRegStr HKCU "${REG_UNINST}" "DisplayIcon" "$INSTDIR\${APP_EXE}"
  WriteRegStr HKCU "${REG_UNINST}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${REG_UNINST}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${REG_UNINST}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${REG_UNINST}" "NoModify" 1
  WriteRegDWORD HKCU "${REG_UNINST}" "NoRepair" 1

  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "${REG_UNINST}" "EstimatedSize" "$0"

  ; 不让安装程序自动关闭窗口（用户可能要看一下完成页说明）
  SetAutoClose false

  /* 5.8.3：静默安装（/S，批量部署或自动升级）没有完成页，
     所以在这里直接拉起新版本。设 CP_NO_AUTOLAUNCH=1 可跳过——
     自动化测试要自己控制实例时才用得到，普通用户碰不到。 */
  ${If} ${Silent}
    ReadEnvStr $0 "CP_NO_AUTOLAUNCH"
    ${If} $0 != "1"
      Exec '"$INSTDIR\${APP_EXE}"'
    ${EndIf}
  ${EndIf}
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  Call un.ResolveDesktop

  ; 卸载时也不杀进程：文件被占用就提示用户先退出（Delete 会静默失败，下面会检查）
  Delete "$DESKTOP_LNK_DIR\${APP_NAME}.lnk"
  Delete "$DESKTOP_LNK_DIR\${OLD_NAME1}.lnk"
  Delete "$SMPROGRAMS\${APP_NAME}\${APP_NAME}.lnk"
  Delete "$SMPROGRAMS\${APP_NAME}\卸载 ${APP_NAME}.lnk"
  RMDir "$SMPROGRAMS\${APP_NAME}"

  Delete "$INSTDIR\${APP_EXE}"
  Delete "$INSTDIR\${APP_EXE}.config"
  Delete "$INSTDIR\Microsoft.Web.WebView2.Core.dll"
  Delete "$INSTDIR\Microsoft.Web.WebView2.WinForms.dll"
  Delete "$INSTDIR\WebView2Loader.dll"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir /r "$INSTDIR\web"
  RMDir "$INSTDIR"

  ; 5.8.4：文件被占用时 Delete 是静默失败的。不提示的话，用户以为卸载干净了，
  ; 结果目录还占着空间、下次装回来还是旧文件。这里明说一句，别让用户猜。
  ${If} ${FileExists} "$INSTDIR\${APP_EXE}"
    MessageBox MB_OK|MB_ICONEXCLAMATION \
      "「${APP_NAME}」似乎还在运行，程序文件没能删除。$\r$\n$\r$\n请先从右下角托盘图标右键 →「退出」，然后重新卸载一次。$\r$\n快捷方式、开机自启和注册表项已经清理掉了。"
  ${EndIf}

  DeleteRegKey HKCU "${REG_UNINST}"
  DeleteRegKey HKCU "${REG_APP}"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "${APP_NAME}"

  ; 名单、设置与日志留在 %APPDATA%\课堂工具箱，重装后还能接着用。
  ; 如果确实要彻底清空，卸载后手动删除该目录即可（安装包不替用户做这个决定）。
SectionEnd

Function un.onInit
  SetShellVarContext current
FunctionEnd
