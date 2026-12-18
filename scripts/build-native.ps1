param(
    [string]$Version = "",
    [switch]$SkipSelfTest
)

$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$NativeRoot = Join-Path $RepoRoot "native\TaoView"
$SrcDir = Join-Path $NativeRoot "src"
$ResDir = Join-Path $NativeRoot "resources"
$TestDir = Join-Path $NativeRoot "tests"
$ObjDir = Join-Path $NativeRoot "obj"
$OutDir = Join-Path $RepoRoot "publish\TaoView-Native"
$VersionFile = Join-Path $NativeRoot "VERSION"

if ([string]::IsNullOrWhiteSpace($Version)) {
    if (-not (Test-Path $VersionFile)) { throw "Missing version file: $VersionFile" }
    $Version = (Get-Content -Raw -Path $VersionFile).Trim()
}
$Version = $Version.Trim().TrimStart('v', 'V')
if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)([-.][0-9A-Za-z.]+)?$') {
    throw "Invalid Native version '$Version'. Expected X.Y.Z"
}
$VerMajor = [int]$Matches[1]
$VerMinor = [int]$Matches[2]
$VerPatch = [int]$Matches[3]
$NumericVer = "$VerMajor.$VerMinor.$VerPatch.0"

New-Item -ItemType Directory -Force -Path $ObjDir, $OutDir | Out-Null

$GenVerHeader = Join-Path $ObjDir "version_generated.h"
@"
#pragma once
#define TAOVIEW_VER_MAJOR $VerMajor
#define TAOVIEW_VER_MINOR $VerMinor
#define TAOVIEW_VER_PATCH $VerPatch
#define TAOVIEW_VER_STR "$Version"
#define TAOVIEW_VER_WSTR L"$Version"
#define TAOVIEW_VER_FULL_STR "$NumericVer"
"@ | Set-Content -Encoding ASCII -Path $GenVerHeader

$OrigManifest = Get-Content -Raw -Path (Join-Path $ResDir "app.manifest")
$GenManifestPath = Join-Path $ObjDir "app.generated.manifest"
$GenManifestContent = $OrigManifest -replace '(<assemblyIdentity\s+version=")[^"]+(")', "`${1}$NumericVer`$2"
[System.IO.File]::WriteAllText($GenManifestPath, $GenManifestContent, (New-Object System.Text.UTF8Encoding($false)))

# Locate VS C++ vcvars64.bat dynamically via vswhere.exe (supporting Enterprise/Pro/Community/BuildTools), then fallback
$VcVars = $null
$VsWhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $VsWhere) {
    $vsInst = & $VsWhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null | Select-Object -First 1
    if ($vsInst) {
        $cand = Join-Path $vsInst "VC\Auxiliary\Build\vcvars64.bat"
        if (Test-Path $cand) { $VcVars = $cand }
    }
}
if (-not $VcVars) {
    $fallbackVs = "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
    if (Test-Path $fallbackVs) { $VcVars = $fallbackVs }
}
if (-not $VcVars) { throw "Missing VS 2022 vcvars64.bat (vswhere & BuildTools fallback both failed)" }

# Locate newest installed Windows 10/11 SDK x64 bin folder for fxc.exe / rc.exe
$SdkBinRoot = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
$SdkX64Dir = Get-ChildItem -Path $SdkBinRoot -Directory -ErrorAction SilentlyContinue |
    Sort-Object Name -Descending |
    ForEach-Object { Join-Path $_.FullName "x64" } |
    Where-Object { (Test-Path (Join-Path $_ "fxc.exe")) -and (Test-Path (Join-Path $_ "rc.exe")) } |
    Select-Object -First 1

if (-not $SdkX64Dir) { throw "Missing Windows SDK x64 bin containing fxc.exe and rc.exe under $SdkBinRoot" }
$Fxc = Join-Path $SdkX64Dir "fxc.exe"
$Rc  = Join-Path $SdkX64Dir "rc.exe"

Write-Host "[1/4] Compiling HLSL shaders offline with fxc.exe ($Fxc)..."
& $Fxc /nologo /T vs_4_0 /E main /Vn g_orbitWaveVS /Fh (Join-Path $SrcDir "orbit_wave_vs_bc.h") (Join-Path $SrcDir "orbit_wave_vs.hlsl")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $Fxc /nologo /T ps_4_0 /E main /Vn g_orbitWavePS /Fh (Join-Path $SrcDir "orbit_wave_ps_bc.h") (Join-Path $SrcDir "orbit_wave_ps.hlsl")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[2/4] Compiling resources, native C++20 TaoView.exe & native_self_test.exe..."
$ResOut = Join-Path $ObjDir "taoview.res"
$CmdScript = Join-Path $ObjDir "build.cmd"
$CommonFlags = "/nologo /utf-8 /FIcwchar /std:c++20 /O1 /GL /Gy /GF /DNDEBUG /MT /W4 /EHsc- /GR- /D_HAS_EXCEPTIONS=0 /D_CRT_SECURE_NO_WARNINGS /DUNICODE /D_UNICODE /DTAOVIEW_USE_GENERATED_VERSION /I`"$ObjDir`" /I`"$SrcDir`""
$Libs = "user32.lib gdi32.lib shell32.lib ole32.lib dwmapi.lib dcomp.lib d3d11.lib dxgi.lib d2d1.lib dwrite.lib windowscodecs.lib winhttp.lib bcrypt.lib psapi.lib advapi32.lib comctl32.lib comdlg32.lib"
$AppObjs = "`"$ObjDir\silent_run.obj`" `"$ObjDir\json_dom.obj`" `"$ObjDir\config.obj`" `"$ObjDir\orbit_wave_cpu.obj`" `"$ObjDir\orbit_wave_avx2.obj`" `"$ObjDir\updater.obj`" `"$ObjDir\glass_surface.obj`" `"$ObjDir\wallpaper_window.obj`" `"$ObjDir\dock_preview.obj`" `"$ObjDir\dock_window.obj`" `"$ObjDir\appbar_helper.obj`" `"$ObjDir\taskbar_helper.obj`" `"$ObjDir\topbar_window.obj`" `"$ObjDir\widgets_window.obj`" `"$ObjDir\settings_window.obj`" `"$ObjDir\tray_icon.obj`" `"$ObjDir\main.obj`""

$ManifestMacroPath = $GenManifestPath -replace '\\', '/'
@"
@echo off
call "$VcVars" >nul
pushd "$ResDir"
"$Rc" /nologo /d TAOVIEW_USE_GENERATED_VERSION /d TAOVIEW_MANIFEST_FILE="\"$ManifestMacroPath\"" /I "$ObjDir" /I "$SrcDir" /fo "$ResOut" taoview.rc
set RC_EC=%ERRORLEVEL%
popd
if not "%RC_EC%"=="0" exit /b %RC_EC%
cl.exe $CommonFlags /arch:AVX2 /c "$SrcDir\orbit_wave_avx2.cpp" /Fo"$ObjDir\orbit_wave_avx2.obj"
if errorlevel 1 exit /b 1
cl.exe $CommonFlags /c "$SrcDir\silent_run.cpp" "$SrcDir\json_dom.cpp" "$SrcDir\config.cpp" "$SrcDir\orbit_wave_cpu.cpp" "$SrcDir\updater.cpp" "$SrcDir\glass_surface.cpp" "$SrcDir\wallpaper_window.cpp" "$SrcDir\dock_preview.cpp" "$SrcDir\dock_window.cpp" "$SrcDir\appbar_helper.cpp" "$SrcDir\taskbar_helper.cpp" "$SrcDir\topbar_window.cpp" "$SrcDir\widgets_window.cpp" "$SrcDir\settings_window.cpp" "$SrcDir\tray_icon.cpp" "$SrcDir\main.cpp" /Fo"$ObjDir\\"
if errorlevel 1 exit /b 1
link.exe /nologo /LTCG /OPT:REF /OPT:ICF /INCREMENTAL:NO /SUBSYSTEM:WINDOWS /OUT:"$OutDir\TaoView.exe" $AppObjs "$ResOut" $Libs
if errorlevel 1 exit /b 1
cl.exe $CommonFlags /c "$TestDir\native_self_test.cpp" /Fo"$ObjDir\native_self_test.obj"
if errorlevel 1 exit /b 1
link.exe /nologo /LTCG /OPT:REF /OPT:ICF /INCREMENTAL:NO /SUBSYSTEM:CONSOLE /OUT:"$OutDir\native_self_test.exe" "$ObjDir\native_self_test.obj" "$ObjDir\json_dom.obj" "$ObjDir\config.obj" "$ObjDir\orbit_wave_cpu.obj" "$ObjDir\orbit_wave_avx2.obj" "$ObjDir\updater.obj" "$ObjDir\appbar_helper.obj" "$ObjDir\taskbar_helper.obj" $Libs
if errorlevel 1 exit /b 1
"@ | Set-Content -Encoding ASCII $CmdScript

cmd.exe /c "`"$CmdScript`""
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$ExeInfo = Get-Item (Join-Path $OutDir "TaoView.exe")
$ActualFileVer = $ExeInfo.VersionInfo.FileVersion
if ($ActualFileVer -ne $NumericVer) {
    throw "Native TaoView.exe FileVersion mismatch: expected '$NumericVer', got '$ActualFileVer'"
}
Write-Host ("[OK] Built {0} v{1} ({2:N0} bytes / {3:F1} KB)" -f $ExeInfo.FullName, $Version, $ExeInfo.Length, ($ExeInfo.Length / 1024.0))

if (-not $SkipSelfTest) {
    Write-Host "[3/4] Running native_self_test.exe..."
    & (Join-Path $OutDir "native_self_test.exe")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
