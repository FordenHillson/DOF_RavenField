param(
    [string]$Version = "2.1.0",
    [switch]$Rebuild
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

$managedDll = Join-Path $repoRoot "bin\Release\net472\MWDoF.dll"
$nativeDll  = Join-Path $repoRoot "bin\Release\MWDoF.Native.dll"

if ($Rebuild -or !(Test-Path $managedDll) -or !(Test-Path $nativeDll)) {
    Write-Host "=== Building MWDoF v$Version ===" -ForegroundColor Cyan
    powershell -ExecutionPolicy Bypass -File (Join-Path $repoRoot "scripts\build.ps1") -SkipDeploy -SkipTests
    if ($LASTEXITCODE -ne 0) { throw "Build failed." }
}

if (!(Test-Path $managedDll)) { throw "Missing $managedDll" }
if (!(Test-Path $nativeDll))  { throw "Missing $nativeDll" }

# Verify MWDoF.Native.dll has zero MinGW runtime DLL dependencies
$objdump = Get-Command objdump -ErrorAction SilentlyContinue
if ($objdump) {
    $imports = (objdump -p $nativeDll | Select-String "DLL Name:").Line
    $badImports = $imports | Where-Object { $_ -match "libgcc|libstdc\+\+|libwinpthread" }
    if ($badImports) {
        throw "Unexpected MinGW runtime DLL import detected in MWDoF.Native.dll: $($badImports -join ', ')"
    }
    Write-Host "[Verify] MWDoF.Native.dll imports verified (zero MinGW runtime DLL dependencies)." -ForegroundColor Green
}

$packageName = "MWDoF-v$Version-Ravenfield-x64"
$releaseRoot = Join-Path $repoRoot "release"
$stageDir    = Join-Path $releaseRoot $packageName
$zipPath     = Join-Path $releaseRoot "$packageName.zip"

if (Test-Path $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
if (Test-Path $zipPath)  { Remove-Item -LiteralPath $zipPath -Force }

$pluginDir = Join-Path $stageDir "BepInEx\plugins\MWDoF"
New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null

Copy-Item -LiteralPath $managedDll -Destination (Join-Path $pluginDir "MWDoF.dll") -Force
Copy-Item -LiteralPath $nativeDll  -Destination (Join-Path $pluginDir "MWDoF.Native.dll") -Force

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

$detectPs = @'
$cands = New-Object System.Collections.Generic.List[string]
foreach ($reg in @('HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKCU:\SOFTWARE\Valve\Steam')) {
    try {
        $sp = (Get-ItemProperty -Path $reg -ErrorAction SilentlyContinue).SteamPath
        if ($sp) {
            $cands.Add($sp)
            $vdf = Join-Path $sp 'steamapps\libraryfolders.vdf'
            if (Test-Path -LiteralPath $vdf) {
                $txt = Get-Content -LiteralPath $vdf -Raw
                foreach ($m in [regex]::Matches($txt, '"path"\s+"([^"]+)"')) {
                    $cands.Add(($m.Groups[1].Value -replace '\\\\', '\'))
                }
            }
        }
    } catch {}
}
$cands.Add('C:\Program Files (x86)\Steam')
$cands.Add('D:\SteamLibrary')
$cands.Add('E:\SteamLibrary')
$cands.Add('F:\SteamLibrary')
$cands.Add('G:\SteamLibrary')
foreach ($root in ($cands | Select-Object -Unique)) {
    if ([string]::IsNullOrWhiteSpace($root)) { continue }
    $rf = Join-Path $root 'steamapps\common\Ravenfield'
    if (Test-Path -LiteralPath (Join-Path $rf 'ravenfield.exe')) {
        Write-Output $rf
        break
    }
}
'@
$detectB64 = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($detectPs))

# 1. Install_MWDoF.bat (Strictly ASCII + CRLF for cmd.exe safety)
$installBat = @'
@echo off
setlocal EnableExtensions DisableDelayedExpansion
title MW2019 Depth of Field (MWDoF) - Installer

set "SCRIPT_DIR=%~dp0"
set "SRC_PLUGIN_DIR=%SCRIPT_DIR%BepInEx\plugins\MWDoF"
set "ARG_TARGET=%~1"
set "NONINTERACTIVE=0"
if not "%ARG_TARGET%"=="" set "NONINTERACTIVE=1"

echo ============================================================================
echo   MW2019 Depth of Field (MWDoF) for Ravenfield - Installer
echo ============================================================================
echo.

if not exist "%SRC_PLUGIN_DIR%\MWDoF.dll" (
    echo [ERROR] Missing "%SRC_PLUGIN_DIR%\MWDoF.dll"
    echo Please extract the entire ZIP archive before running Install_MWDoF.bat.
    goto :fail
)
if not exist "%SRC_PLUGIN_DIR%\MWDoF.Native.dll" (
    echo [ERROR] Missing "%SRC_PLUGIN_DIR%\MWDoF.Native.dll"
    echo Please extract the entire ZIP archive before running Install_MWDoF.bat.
    goto :fail
)

set "TARGET_DIR="
if not "%ARG_TARGET%"=="" (
    set "TARGET_DIR=%ARG_TARGET:"=%"
    goto :validate_target
)

echo Searching for Ravenfield installation...
set "DETECT_TMP=%TEMP%\mwdof_rf_%RANDOM%.txt"
powershell -NoProfile -InputFormat None -ExecutionPolicy Bypass -EncodedCommand "__DETECT_B64__" > "%DETECT_TMP%" < nul 2>nul
if exist "%DETECT_TMP%" (
    set /p "TARGET_DIR=" < "%DETECT_TMP%"
    del /f /q "%DETECT_TMP%" >nul 2>nul
)
if defined TARGET_DIR if not exist "%TARGET_DIR%\ravenfield.exe" set "TARGET_DIR="

if not defined TARGET_DIR goto :ask_path
echo Found Ravenfield: "%TARGET_DIR%"
echo.
set "CONFIRM="
set /p "CONFIRM=Install MWDoF to this folder? [Y/n]: "
if /i "%CONFIRM%"=="n" set "TARGET_DIR="

set "ASK_TRIES=0"
:ask_path
if defined TARGET_DIR goto :validate_target
set /a "ASK_TRIES+=1"
if %ASK_TRIES% GTR 5 goto :fail
echo.
echo Enter or drag-and-drop your Ravenfield game folder path ^(contains ravenfield.exe^):
set /p "TARGET_DIR=Ravenfield folder: "
if not defined TARGET_DIR goto :ask_path
set "TARGET_DIR=%TARGET_DIR:"=%"

:validate_target
if "%TARGET_DIR:~-1%"=="\" set "TARGET_DIR=%TARGET_DIR:~0,-1%"
if not exist "%TARGET_DIR%\ravenfield.exe" (
    echo.
    echo [ERROR] "ravenfield.exe" was not found in: "%TARGET_DIR%"
    if "%NONINTERACTIVE%"=="1" goto :fail
    set "TARGET_DIR="
    goto :ask_path
)

echo.
echo Target Ravenfield folder: "%TARGET_DIR%"

if not exist "%TARGET_DIR%\winhttp.dll" (
    echo.
    echo [WARNING] BepInEx 5 does not appear to be installed ^(winhttp.dll not found^).
    echo           MWDoF requires BepInEx 5.4.x ^(win_x64^).
    echo           Download BepInEx_win_x64_5.4.23.3.zip from:
    echo           https://github.com/BepInEx/BepInEx/releases
    echo           and extract it into "%TARGET_DIR%".
) else if not exist "%TARGET_DIR%\BepInEx\core\BepInEx.dll" (
    echo.
    echo [WARNING] "BepInEx\core\BepInEx.dll" was not found. Please make sure BepInEx 5 x64 is installed.
)

if exist "%TARGET_DIR%\BepInEx\plugins\FPSDoF" (
    echo Removing legacy FPSDoF folder...
    rmdir /s /q "%TARGET_DIR%\BepInEx\plugins\FPSDoF"
)
if exist "%TARGET_DIR%\BepInEx\config\com.fordg.fpsdof.cfg" (
    echo Removing legacy FPSDoF config...
    del /f /q "%TARGET_DIR%\BepInEx\config\com.fordg.fpsdof.cfg"
)

set "DST_PLUGIN_DIR=%TARGET_DIR%\BepInEx\plugins\MWDoF"
if not exist "%DST_PLUGIN_DIR%" mkdir "%DST_PLUGIN_DIR%"
if errorlevel 1 (
    echo [ERROR] Failed to create "%DST_PLUGIN_DIR%". Try running as Administrator if Ravenfield is in Program Files.
    goto :fail
)

copy /y "%SRC_PLUGIN_DIR%\MWDoF.dll" "%DST_PLUGIN_DIR%\MWDoF.dll" >nul
if errorlevel 1 (
    echo [ERROR] Failed to copy MWDoF.dll. Close Ravenfield first or run as Administrator.
    goto :fail
)

copy /y "%SRC_PLUGIN_DIR%\MWDoF.Native.dll" "%DST_PLUGIN_DIR%\MWDoF.Native.dll" >nul
if errorlevel 1 (
    echo [ERROR] Failed to copy MWDoF.Native.dll. Close Ravenfield first or run as Administrator.
    goto :fail
)

for %%F in ("%SRC_PLUGIN_DIR%\MWDoF.dll") do set "SRC1=%%~zF"
for %%F in ("%DST_PLUGIN_DIR%\MWDoF.dll") do set "DST1=%%~zF"
for %%F in ("%SRC_PLUGIN_DIR%\MWDoF.Native.dll") do set "SRC2=%%~zF"
for %%F in ("%DST_PLUGIN_DIR%\MWDoF.Native.dll") do set "DST2=%%~zF"
if not "%SRC1%"=="%DST1%" goto :verify_fail
if not "%SRC2%"=="%DST2%" goto :verify_fail
echo [OK] Verified MWDoF.dll ^(%DST1% bytes^) and MWDoF.Native.dll ^(%DST2% bytes^)

echo.
echo ============================================================================
echo   MWDoF installed successfully!
echo   Location: "%DST_PLUGIN_DIR%"
echo.
echo   In-Game Controls:
echo     F11            - Open / Close MWDoF Menu ^& Debug Visualizer
echo     LeftShift+F11  - Quick Toggle DoF ON / OFF
echo     Ctrl+F11       - Dump Diagnostic BMP Frames
echo ============================================================================
echo.
if "%NONINTERACTIVE%"=="0" pause
exit /b 0

:verify_fail
echo [ERROR] Installed file size verification failed.

:fail
echo.
if "%NONINTERACTIVE%"=="0" pause
exit /b 1
'@ -replace '__DETECT_B64__', $detectB64

# 2. Uninstall_MWDoF.bat (Strictly ASCII + CRLF for cmd.exe safety)
$uninstallBat = @'
@echo off
setlocal EnableExtensions DisableDelayedExpansion
title MW2019 Depth of Field (MWDoF) - Uninstaller

set "ARG_TARGET=%~1"
set "NONINTERACTIVE=0"
if not "%ARG_TARGET%"=="" set "NONINTERACTIVE=1"

echo ============================================================================
echo   MW2019 Depth of Field (MWDoF) for Ravenfield - Uninstaller
echo ============================================================================
echo.

set "TARGET_DIR="
if not "%ARG_TARGET%"=="" (
    set "TARGET_DIR=%ARG_TARGET:"=%"
    goto :validate_target
)

set "DETECT_TMP=%TEMP%\mwdof_rf_%RANDOM%.txt"
powershell -NoProfile -InputFormat None -ExecutionPolicy Bypass -EncodedCommand "__DETECT_B64__" > "%DETECT_TMP%" < nul 2>nul
if exist "%DETECT_TMP%" (
    set /p "TARGET_DIR=" < "%DETECT_TMP%"
    del /f /q "%DETECT_TMP%" >nul 2>nul
)
if defined TARGET_DIR if not exist "%TARGET_DIR%\ravenfield.exe" set "TARGET_DIR="

if not defined TARGET_DIR goto :ask_path
echo Found Ravenfield: "%TARGET_DIR%"
set "CONFIRM="
set /p "CONFIRM=Uninstall MWDoF from this folder? [Y/n]: "
if /i "%CONFIRM%"=="n" set "TARGET_DIR="

set "ASK_TRIES=0"
:ask_path
if defined TARGET_DIR goto :validate_target
set /a "ASK_TRIES+=1"
if %ASK_TRIES% GTR 5 goto :fail
echo.
echo Enter or drag-and-drop your Ravenfield game folder path ^(contains ravenfield.exe^):
set /p "TARGET_DIR=Ravenfield folder: "
if not defined TARGET_DIR goto :ask_path
set "TARGET_DIR=%TARGET_DIR:"=%"

:validate_target
if "%TARGET_DIR:~-1%"=="\" set "TARGET_DIR=%TARGET_DIR:~0,-1%"
if not exist "%TARGET_DIR%\ravenfield.exe" (
    echo [ERROR] "ravenfield.exe" was not found in: "%TARGET_DIR%"
    if "%NONINTERACTIVE%"=="1" goto :fail
    set "TARGET_DIR="
    goto :ask_path
)

set "DST_PLUGIN_DIR=%TARGET_DIR%\BepInEx\plugins\MWDoF"
if exist "%DST_PLUGIN_DIR%" (
    rmdir /s /q "%DST_PLUGIN_DIR%"
    if exist "%DST_PLUGIN_DIR%" (
        echo [ERROR] Could not remove "%DST_PLUGIN_DIR%". Close Ravenfield first or run as Administrator.
        goto :fail
    )
    echo [OK] Removed "%DST_PLUGIN_DIR%"
) else (
    echo [INFO] MWDoF plugin folder not found ^(already uninstalled^).
)

set "CFG_FILE=%TARGET_DIR%\BepInEx\config\com.fordg.mwdof.cfg"
if not exist "%CFG_FILE%" goto :done_uninstall
if "%NONINTERACTIVE%"=="1" (
    del /f /q "%CFG_FILE%"
    echo [OK] Removed "%CFG_FILE%"
    goto :done_uninstall
)
set "DELCFG="
set /p "DELCFG=Also delete saved settings com.fordg.mwdof.cfg? [y/N]: "
if /i "%DELCFG%"=="y" (
    del /f /q "%CFG_FILE%"
    echo [OK] Removed "%CFG_FILE%"
)

:done_uninstall

echo.
echo MWDoF uninstalled.
if "%NONINTERACTIVE%"=="0" pause
exit /b 0

:fail
echo.
if "%NONINTERACTIVE%"=="0" pause
exit /b 1
'@ -replace '__DETECT_B64__', $detectB64

# 3. INSTALL.txt (UTF-8 Thai + English guide)
$installTxt = @"
================================================================================
  MW2019 Depth of Field (MWDoF v$Version) for Ravenfield (x64 Direct3D 11)
================================================================================

[ความต้องการของระบบ / Requirements]
1. Windows 10 / 11 (64-bit) + GPU รองรับ Direct3D 11 (Feature Level 11.0+)
2. เกม Ravenfield (Steam x64)
3. BepInEx 5.4.x (win_x64) ติดตั้งอยู่ในโฟลเดอร์เกม Ravenfield
   - หากเครื่องใหม่ยังไม่มี BepInEx ให้ดาวน์โหลด BepInEx_win_x64_5.4.23.3.zip
     จาก https://github.com/BepInEx/BepInEx/releases แล้วแตกไฟล์ลงในโฟลเดอร์เดียวกับ ravenfield.exe

--------------------------------------------------------------------------------
[วิธีติดตั้งแบบที่ 1 — อัตโนมัติ (แนะนำ)]
--------------------------------------------------------------------------------
1. แตกไฟล์ ZIP ทั้งหมดออกมาก่อน (ห้ามรันจากข้างในไฟล์ ZIP โดยตรง)
2. ดับเบิลคลิกไฟล์  Install_MWDoF.bat
   - ตัวติดตั้งจะค้นหาโฟลเดอร์ Ravenfield จาก Steam ให้อัตโนมัติ (หรือวาง path ของโฟลเดอร์เกมเองได้)
   - ลบปลั๊กอิน FPSDoF เก่าออกให้อัตโนมัติ (ถ้ามี) เพื่อป้องกันการชนกัน
   - คัดลอก MWDoF.dll และ MWDoF.Native.dll ไปยัง <Ravenfield>\BepInEx\plugins\MWDoF\

--------------------------------------------------------------------------------
[วิธีติดตั้งแบบที่ 2 — คัดลอกเอง (Manual)]
--------------------------------------------------------------------------------
คัดลอกโฟลเดอร์ "BepInEx" จากชุดติดตั้งนี้ ไปวางทับในโฟลเดอร์หลักของเกม Ravenfield
(โฟลเดอร์ที่มีไฟล์ ravenfield.exe) โดยให้ได้โครงสร้างดังนี้:
  <Ravenfield>\BepInEx\plugins\MWDoF\MWDoF.dll
  <Ravenfield>\BepInEx\plugins\MWDoF\MWDoF.Native.dll

--------------------------------------------------------------------------------
[วิธีถอนการติดตั้ง / Uninstall]
--------------------------------------------------------------------------------
ดับเบิลคลิกไฟล์  Uninstall_MWDoF.bat  หรือลบโฟลเดอร์:
  <Ravenfield>\BepInEx\plugins\MWDoF\

--------------------------------------------------------------------------------
[ปุ่มควบคุมในเกม / In-Game Controls]
--------------------------------------------------------------------------------
- F11            : เปิด / ปิด หน้าต่างปรับแต่ง MWDoF และ Debug Visualizer
- LeftShift+F11  : เปิด / ปิด DoF ด่วนระหว่างเล่น
- Ctrl+F11       : บันทึกภาพ Debug 3 ชั้นลง BepInEx\plugins\MWDoF\debug_dump\

--------------------------------------------------------------------------------
[การแก้ปัญหาเบื้องต้น / Troubleshooting]
--------------------------------------------------------------------------------
- กด F11 แล้วไม่มีเมนูขึ้น:
  ตรวจว่าในโฟลเดอร์เกมมี winhttp.dll และ BepInEx\core\BepInEx.dll (BepInEx 5 x64)
  และเปิดดูไฟล์ BepInEx\LogOutput.log ว่าขึ้นบรรทัด "MW2019 Depth of Field v$Version loaded!" หรือไม่
- คัดลอกไฟล์ไม่สำเร็จ (Access Denied):
  ปิดเกม Ravenfield ก่อนติดตั้ง หรือคลิกขวา Install_MWDoF.bat -> Run as administrator
- OpenGL / Vulkan:
  ม็อดนี้ใช้ Direct3D 11 Compute Shader (ค่าเริ่มต้นของ Ravenfield บน Windows)
"@

$installBatCRLF   = ($installBat -replace "`r?`n", "`r`n")
$uninstallBatCRLF = ($uninstallBat -replace "`r?`n", "`r`n")
$installTxtCRLF   = ($installTxt -replace "`r?`n", "`r`n")

[System.IO.File]::WriteAllText((Join-Path $stageDir "Install_MWDoF.bat"),   $installBatCRLF,   [System.Text.Encoding]::ASCII)
[System.IO.File]::WriteAllText((Join-Path $stageDir "Uninstall_MWDoF.bat"), $uninstallBatCRLF, [System.Text.Encoding]::ASCII)
[System.IO.File]::WriteAllText((Join-Path $stageDir "INSTALL.txt"),         $installTxtCRLF,   $utf8NoBom)

# Create portable ZIP containing the contents of $stageDir at ZIP root
# so users can either run Install_MWDoF.bat OR extract BepInEx\ directly into Ravenfield!
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -Force

$zipInfo = Get-Item -LiteralPath $zipPath
$hash    = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash

Write-Host ""
Write-Host "=== MWDoF Portable Installer Package Ready ===" -ForegroundColor Green
Write-Host "Staging Folder : $stageDir"
Write-Host "ZIP Archive    : $zipPath"
Write-Host "ZIP Size       : $($zipInfo.Length) bytes ($([Math]::Round($zipInfo.Length / 1KB, 1)) KB)"
Write-Host "SHA-256        : $hash"
