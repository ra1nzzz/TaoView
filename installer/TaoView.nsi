; TaoView NSIS Installer Script (Unicode / LZMA / Per-User Self-Contained)
Unicode True
SetCompressor /SOLID lzma
RequestExecutionLevel user

!ifndef APP_VERSION
  !define APP_VERSION "3.1.0"
!endif
!ifndef APP_NUM_VERSION
  !define APP_NUM_VERSION "${APP_VERSION}.0"
!endif

!define APP_NAME "TaoView"
!define APP_PUBLISHER "TaoView"
!define APP_EXE "TaoView.exe"
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}"

Name "${APP_NAME} ${APP_VERSION}"
OutFile "${OUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\${APP_NAME}"
InstallDirRegKey HKCU "${UNINST_KEY}" "InstallLocation"
ShowInstDetails show
ShowUninstDetails show

!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"

!define MUI_ABORTWARNING
!define MUI_ICON "${ICON_FILE}"
!define MUI_UNICON "${ICON_FILE}"
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "立即启动 ${APP_NAME}"

!insertmacro MUI_PAGE_WELCOME
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE VerifyInstallDir
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"

VIProductVersion "${APP_NUM_VERSION}"
VIFileVersion "${APP_NUM_VERSION}"
VIAddVersionKey /LANG=${LANG_SIMPCHINESE} "ProductName" "${APP_NAME} 桌面套件"
VIAddVersionKey /LANG=${LANG_SIMPCHINESE} "CompanyName" "${APP_PUBLISHER}"
VIAddVersionKey /LANG=${LANG_SIMPCHINESE} "FileDescription" "${APP_NAME} 安装程序"
VIAddVersionKey /LANG=${LANG_SIMPCHINESE} "FileVersion" "${APP_VERSION}"
VIAddVersionKey /LANG=${LANG_SIMPCHINESE} "ProductVersion" "${APP_VERSION}"
VIAddVersionKey /LANG=${LANG_SIMPCHINESE} "LegalCopyright" "Copyright (c) ${APP_PUBLISHER}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductName" "${APP_NAME}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "CompanyName" "${APP_PUBLISHER}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileDescription" "${APP_NAME} Setup"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileVersion" "${APP_VERSION}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductVersion" "${APP_VERSION}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "LegalCopyright" "Copyright (c) ${APP_PUBLISHER}"

Function .onVerifyInstDir
  StrLen $0 "$INSTDIR"
  ${If} $0 <= 3
    Abort
  ${EndIf}
FunctionEnd

Function VerifyInstallDir
  ${If} ${FileExists} "$INSTDIR\${APP_EXE}"
  ${OrIf} ${FileExists} "$INSTDIR\Uninstall.exe"
  ${OrIf} ${FileExists} "$INSTDIR\install-manifest.txt"
    Return
  ${EndIf}

  ClearErrors
  FindFirst $0 $1 "$INSTDIR\*.*"
  ${IfNot} ${Errors}
    ${Do}
      ${If} $1 != "."
      ${AndIf} $1 != ".."
        FindClose $0
        MessageBox MB_YESNO|MB_ICONEXCLAMATION|MB_DEFBUTTON2 "所选安装目录已包含其他文件，建议为 ${APP_NAME} 选择独立子目录（例如 $LOCALAPPDATA\Programs\${APP_NAME}）。$\r$\n$\r$\n确定仍要安装到该目录吗？$\r$\n$INSTDIR" IDYES +2
        Abort
        Return
      ${EndIf}
      FindNext $0 $1
    ${LoopUntil} ${Errors}
    FindClose $0
  ${EndIf}
FunctionEnd

!macro CleanManifestInInstDir
  ${If} ${FileExists} "$INSTDIR\install-manifest.txt"
    ClearErrors
    FileOpen $0 "$INSTDIR\install-manifest.txt" r
    ${IfNot} ${Errors}
      ${Do}
        ClearErrors
        FileRead $0 $1
        ${If} ${Errors}
          ${ExitDo}
        ${EndIf}

        ; Trim trailing CR/LF
        ${Do}
          StrLen $2 $1
          ${If} $2 == 0
            ${ExitDo}
          ${EndIf}
          StrCpy $3 $1 1 -1
          ${If} $3 == "$\r"
          ${OrIf} $3 == "$\n"
            StrCpy $1 $1 -1
          ${Else}
            ${ExitDo}
          ${EndIf}
        ${Loop}

        StrLen $2 $1
        ${If} $2 <= 2
          ${Continue}
        ${EndIf}

        StrCpy $3 $1 2
        StrCpy $4 $1 "" 2

        ; Reject unsafe relative paths (leading slash, drive colon, parent traversal '..')
        StrCpy $5 $4 1
        ${If} $4 == ""
        ${OrIf} $5 == "\"
        ${OrIf} $5 == "/"
          ${Continue}
        ${EndIf}
        StrLen $5 $4
        StrCpy $6 0
        StrCpy $7 0
        ${DoWhile} $6 < $5
          StrCpy $8 $4 1 $6
          StrCpy $9 $4 2 $6
          ${If} $8 == ":"
          ${OrIf} $9 == ".."
            StrCpy $7 1
            ${ExitDo}
          ${EndIf}
          IntOp $6 $6 + 1
        ${Loop}
        ${If} $7 == 1
          ${Continue}
        ${EndIf}

        ; Never touch portable marker or user data directory
        ${If} $4 == "portable.flag"
        ${OrIf} $4 == "data"
          ${Continue}
        ${EndIf}
        StrCpy $5 $4 5
        ${If} $5 == "data\"
        ${OrIf} $5 == "data/"
          ${Continue}
        ${EndIf}

        ${If} $3 == "F:"
          Delete "$INSTDIR\$4"
        ${ElseIf} $3 == "D:"
          RMDir "$INSTDIR\$4"
        ${EndIf}
      ${Loop}
      FileClose $0
    ${EndIf}
  ${EndIf}
!macroend

Section "${APP_NAME}" SecMain
  ; Gracefully close any running TaoView instance so it can restore native desktop state before overwrite
  nsExec::ExecToLog 'taskkill /IM "${APP_EXE}"'
  Sleep 1500
  nsExec::ExecToLog 'taskkill /F /IM "${APP_EXE}"'
  Sleep 500

  ; Remove previously installed app-owned files on upgrade without touching user files or data/
  !insertmacro CleanManifestInInstDir

  SetOutPath "$INSTDIR"
  File /r "${PUBLISH_DIR}/*"

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Start Menu & Desktop shortcuts
  CreateDirectory "$SMPROGRAMS\${APP_NAME}"
  CreateShortcut "$SMPROGRAMS\${APP_NAME}\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
  CreateShortcut "$SMPROGRAMS\${APP_NAME}\卸载 ${APP_NAME}.lnk" "$INSTDIR\Uninstall.exe" "" "$INSTDIR\Uninstall.exe" 0
  CreateShortcut "$DESKTOP\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0

  ; Register in Windows Settings -> Installed Apps (HKCU)
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0

  WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "${APP_NAME} 桌面套件"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "${APP_PUBLISHER}"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\${APP_EXE},0"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "EstimatedSize" $0
SectionEnd

Section "Uninstall"
  nsExec::ExecToLog 'taskkill /IM "${APP_EXE}"'
  Sleep 1500
  nsExec::ExecToLog 'taskkill /F /IM "${APP_EXE}"'
  Sleep 500

  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "${APP_NAME}"

  Delete "$DESKTOP\${APP_NAME}.lnk"
  Delete "$SMPROGRAMS\${APP_NAME}\${APP_NAME}.lnk"
  Delete "$SMPROGRAMS\${APP_NAME}\卸载 ${APP_NAME}.lnk"
  RMDir "$SMPROGRAMS\${APP_NAME}"

  ${If} ${FileExists} "$INSTDIR\install-manifest.txt"
    !insertmacro CleanManifestInInstDir
    Delete "$INSTDIR\install-manifest.txt"
  ${Else}
    Delete "$INSTDIR\${APP_EXE}"
  ${EndIf}

  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"

  DeleteRegKey HKCU "${UNINST_KEY}"
SectionEnd
