$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$NativeRoot = Join-Path $RepoRoot "native\TaoView"
$SrcDir = Join-Path $NativeRoot "src"
$ResDir = Join-Path $NativeRoot "resources"
$TestDir = Join-Path $NativeRoot "tests"
$ObjDir = Join-Path $NativeRoot "obj"
$OutDir = Join-Path $RepoRoot "publish\TaoView-Native"

New-Item -ItemType Directory -Force -Path $ObjDir, $OutDir | Out-Null

$VcVars = "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
$Fxc = "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\fxc.exe"
$Rc  = "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\rc.exe"

if (-not (Test-Path $VcVars)) { throw "Missing vcvars64.bat: $VcVars" }
if (-not (Test-Path $Fxc)) { throw "Missing fxc.exe: $Fxc" }
if (-not (Test-Path $Rc)) { throw "Missing rc.exe: $Rc" }

Write-Host "[1/4] Compiling HLSL shaders offline with fxc.exe (zero runtime d3dcompiler)..."
& $Fxc /nologo /T vs_4_0 /E main /Vn g_orbitWaveVS /Fh (Join-Path $SrcDir "orbit_wave_vs_bc.h") (Join-Path $SrcDir "orbit_wave_vs.hlsl")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $Fxc /nologo /T ps_4_0 /E main /Vn g_orbitWavePS /Fh (Join-Path $SrcDir "orbit_wave_ps_bc.h") (Join-Path $SrcDir "orbit_wave_ps.hlsl")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[2/4] Compiling resources, native C++20 TaoView.exe & native_self_test.exe..."
$ResOut = Join-Path $ObjDir "taoview.res"
$CmdScript = Join-Path $ObjDir "build.cmd"
$CommonFlags = "/nologo /utf-8 /FIcwchar /std:c++20 /O1 /GL /Gy /GF /DNDEBUG /MT /W4 /EHsc- /GR- /D_HAS_EXCEPTIONS=0 /D_CRT_SECURE_NO_WARNINGS /DUNICODE /D_UNICODE /I`"$SrcDir`""
$Libs = "user32.lib gdi32.lib shell32.lib ole32.lib dwmapi.lib dcomp.lib d3d11.lib dxgi.lib d2d1.lib dwrite.lib windowscodecs.lib winhttp.lib bcrypt.lib psapi.lib advapi32.lib"
$AppObjs = "`"$ObjDir\silent_run.obj`" `"$ObjDir\config.obj`" `"$ObjDir\orbit_wave_cpu.obj`" `"$ObjDir\orbit_wave_avx2.obj`" `"$ObjDir\updater.obj`" `"$ObjDir\glass_surface.obj`" `"$ObjDir\wallpaper_window.obj`" `"$ObjDir\dock_preview.obj`" `"$ObjDir\dock_window.obj`" `"$ObjDir\topbar_window.obj`" `"$ObjDir\widgets_window.obj`" `"$ObjDir\tray_icon.obj`" `"$ObjDir\main.obj`""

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
cl.exe $CommonFlags /c "$SrcDir\silent_run.cpp" "$SrcDir\config.cpp" "$SrcDir\orbit_wave_cpu.cpp" "$SrcDir\updater.cpp" "$SrcDir\glass_surface.cpp" "$SrcDir\wallpaper_window.cpp" "$SrcDir\dock_preview.cpp" "$SrcDir\dock_window.cpp" "$SrcDir\topbar_window.cpp" "$SrcDir\widgets_window.cpp" "$SrcDir\tray_icon.cpp" "$SrcDir\main.cpp" /Fo"$ObjDir\\"
if errorlevel 1 exit /b 1
link.exe /nologo /LTCG /OPT:REF /OPT:ICF /INCREMENTAL:NO /SUBSYSTEM:WINDOWS /OUT:"$OutDir\TaoView.exe" $AppObjs "$ResOut" $Libs
if errorlevel 1 exit /b 1
cl.exe $CommonFlags /c "$TestDir\native_self_test.cpp" /Fo"$ObjDir\native_self_test.obj"
if errorlevel 1 exit /b 1
link.exe /nologo /LTCG /OPT:REF /OPT:ICF /INCREMENTAL:NO /SUBSYSTEM:CONSOLE /OUT:"$OutDir\native_self_test.exe" "$ObjDir\native_self_test.obj" "$ObjDir\config.obj" "$ObjDir\orbit_wave_cpu.obj" "$ObjDir\orbit_wave_avx2.obj" "$ObjDir\updater.obj" $Libs
if errorlevel 1 exit /b 1
"@ | Set-Content -Encoding ASCII $CmdScript

cmd.exe /c "`"$CmdScript`""
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$ExeInfo = Get-Item (Join-Path $OutDir "TaoView.exe")
Write-Host ("[OK] Built {0} ({1:N0} bytes / {2:F1} KB)" -f $ExeInfo.FullName, $ExeInfo.Length, ($ExeInfo.Length / 1024.0))

Write-Host "[3/4] Running native_self_test.exe..."
& (Join-Path $OutDir "native_self_test.exe")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
