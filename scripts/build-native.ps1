$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$NativeRoot = Join-Path $RepoRoot "native\TaoView"
$SrcDir = Join-Path $NativeRoot "src"
$ResDir = Join-Path $NativeRoot "resources"
$TestDir = Join-Path $NativeRoot "tests"
$ObjDir = Join-Path $NativeRoot "obj"
$OutDir = Join-Path $RepoRoot "publish\TaoView-Native"

New-Item -ItemType Directory -Force -Path $ObjDir, $OutDir | Out-Null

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
$CommonFlags = "/nologo /utf-8 /FIcwchar /std:c++20 /O1 /GL /Gy /GF /DNDEBUG /MT /W4 /EHsc- /GR- /D_HAS_EXCEPTIONS=0 /D_CRT_SECURE_NO_WARNINGS /DUNICODE /D_UNICODE /I`"$SrcDir`""
$Libs = "user32.lib gdi32.lib shell32.lib ole32.lib oleaut32.lib shlwapi.lib dwmapi.lib dcomp.lib d3d11.lib dxgi.lib d2d1.lib dwrite.lib windowscodecs.lib winhttp.lib bcrypt.lib crypt32.lib psapi.lib advapi32.lib comctl32.lib comdlg32.lib uxtheme.lib iphlpapi.lib setupapi.lib ws2_32.lib"
$AppSources = @(
    "silent_run.cpp", "json_value.cpp", "config.cpp", "backup_store.cpp",
    "desktop_icons.cpp", "autostart.cpp", "hotkey_manager.cpp", "system_metrics.cpp",
    "orbit_wave_cpu.cpp", "updater.cpp", "glass_surface.cpp", "wallpaper_window.cpp",
    "window_identity.cpp", "lunar_calendar.cpp", "input_method.cpp", "topbar_hw.cpp",
    "topbar_popups.cpp", "appbar_helper.cpp", "taskbar_helper.cpp", "topbar_window.cpp",
    "window_enumerator.cpp", "dock_policy.cpp", "tray_bridge.cpp", "genie_overlay.cpp",
    "dock_preview.cpp", "dock_window.cpp",
    "icon_label_formatter.cpp", "dpapi_helper.cpp", "desktop_items.cpp", "desktop_services.cpp",
    "magic_expr.cpp", "magic_validator.cpp", "magic_core.cpp", "magic_renderer.cpp",
    "local_api.cpp", "magic_studio.cpp",
    "console_classifier.cpp", "silent_console.cpp",
    "widgets_window.cpp", "settings_window.cpp",
    "tray_icon.cpp", "main.cpp"
)
$AppSrcArgs = ($AppSources | ForEach-Object { "`"$SrcDir\$_`"" }) -join " "
$AppObjs = (@("orbit_wave_avx2.obj") + ($AppSources | ForEach-Object { ($_ -replace '\.cpp$','.obj') }) | ForEach-Object { "`"$ObjDir\$_`"" }) -join " "
$TestExtraObjs = @(
    "json_value.obj", "config.obj", "backup_store.obj", "desktop_icons.obj",
    "autostart.obj", "hotkey_manager.obj", "system_metrics.obj",
    "orbit_wave_cpu.obj", "orbit_wave_avx2.obj", "updater.obj", "appbar_helper.obj",
    "window_identity.obj", "lunar_calendar.obj", "input_method.obj", "topbar_hw.obj",
    "window_enumerator.obj", "dock_policy.obj", "genie_overlay.obj", "glass_surface.obj",
    "icon_label_formatter.obj", "dpapi_helper.obj", "desktop_items.obj", "desktop_services.obj",
    "magic_expr.obj", "magic_validator.obj", "magic_core.obj", "local_api.obj",
    "console_classifier.obj"
)
$TestObjArgs = ($TestExtraObjs | ForEach-Object { "`"$ObjDir\$_`"" }) -join " "

@"
@echo off
call "$VcVars" >nul
pushd "$ResDir"
"$Rc" /nologo /fo "$ResOut" taoview.rc
set RC_EC=%ERRORLEVEL%
popd
if not "%RC_EC%"=="0" exit /b %RC_EC%
cl.exe $CommonFlags /arch:AVX2 /c "$SrcDir\orbit_wave_avx2.cpp" /Fo"$ObjDir\orbit_wave_avx2.obj"
if errorlevel 1 exit /b 1
cl.exe $CommonFlags /c $AppSrcArgs /Fo"$ObjDir\\"
if errorlevel 1 exit /b 1
link.exe /nologo /LTCG /OPT:REF /OPT:ICF /INCREMENTAL:NO /SUBSYSTEM:WINDOWS /OUT:"$OutDir\TaoView.exe" $AppObjs "$ResOut" $Libs
if errorlevel 1 exit /b 1
cl.exe $CommonFlags /c "$TestDir\native_self_test.cpp" /Fo"$ObjDir\native_self_test.obj"
if errorlevel 1 exit /b 1
link.exe /nologo /LTCG /OPT:REF /OPT:ICF /INCREMENTAL:NO /SUBSYSTEM:CONSOLE /OUT:"$OutDir\native_self_test.exe" "$ObjDir\native_self_test.obj" $TestObjArgs $Libs
if errorlevel 1 exit /b 1
"@ | Set-Content -Encoding ASCII $CmdScript

cmd.exe /c "`"$CmdScript`""
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$ExeInfo = Get-Item (Join-Path $OutDir "TaoView.exe")
Write-Host ("[OK] Built {0} ({1:N0} bytes / {2:F1} KB)" -f $ExeInfo.FullName, $ExeInfo.Length, ($ExeInfo.Length / 1024.0))

Write-Host "[3/4] Running native_self_test.exe..."
& (Join-Path $OutDir "native_self_test.exe")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
