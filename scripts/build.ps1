param(
    [switch]$SkipDeploy,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

Write-Host "=== [1/4] Embedding HLSL shaders ===" -ForegroundColor Cyan
powershell -ExecutionPolicy Bypass -File "$repoRoot\scripts\embed_shaders.ps1"
if ($LASTEXITCODE -ne 0) { throw "embed_shaders.ps1 failed" }

Write-Host "=== [2/4] Compiling MWDoF.Native.dll (x64 Release, static) ===" -ForegroundColor Cyan
New-Item -ItemType Directory -Path "$repoRoot\bin\Release" -Force | Out-Null
$nativeDll = "$repoRoot\bin\Release\MWDoF.Native.dll"

g++ -O2 -s -std=c++17 -Wall -Wextra -DMWDOF_NATIVE_EXPORTS -shared -static `
    -I"$repoRoot\native\include" `
    "$repoRoot\native\src\d3d11_bridge.cpp" `
    "$repoRoot\native\src\shader_manager.cpp" `
    "$repoRoot\native\src\dof_pipeline.cpp" `
    -o "$nativeDll" `
    -ld3d11 -ldxgi
if ($LASTEXITCODE -ne 0) { throw "Native C++ build failed" }

$imports = (objdump -p "$nativeDll" | Select-String "DLL Name:").Line
$badImports = $imports | Where-Object { $_ -match "libgcc|libstdc\+\+|libwinpthread" }
if ($badImports) {
    throw "Unexpected MinGW runtime DLL import detected: $($badImports -join ', ')"
}
Write-Host "[MWDoF] Native DLL built cleanly ($((Get-Item $nativeDll).Length) bytes, zero MinGW runtime imports)."

Write-Host "=== [3/4] Building MWDoF.dll (C# BepInEx Plugin) ===" -ForegroundColor Cyan
$deployProp = if ($SkipDeploy) { "-p:DeployToGame=false" } else { "-p:DeployToGame=true" }
$env:DOTNET_CLI_HOME = "$repoRoot\obj\user"
$env:APPDATA = "$repoRoot\obj\appdata"
$env:NUGET_PACKAGES = "$repoRoot\obj\nuget"
dotnet build "$repoRoot\MWDoF.csproj" -c Release $deployProp
if ($LASTEXITCODE -ne 0) { throw "C# plugin build failed" }

if (!$SkipTests) {
    Write-Host "=== [4/4] Running Automated Test Suites ===" -ForegroundColor Cyan
    if (Test-Path "$repoRoot\tests\native_warp_test\warp_test.cpp") {
        $warpExe = "$repoRoot\bin\Release\warp_test.exe"
        g++ -O2 -std=c++17 -Wall -Wextra -static `
            -I"$repoRoot\native\include" `
            "$repoRoot\tests\native_warp_test\warp_test.cpp" `
            -o "$warpExe" `
            -ld3d11 -ldxgi
        if ($LASTEXITCODE -ne 0) { throw "warp_test.cpp compilation failed" }
        & "$warpExe" "$nativeDll" "$repoRoot\shaders"
        if ($LASTEXITCODE -ne 0) { throw "Native D3D11 WARP self-test failed!" }
    }

    if (Test-Path "$repoRoot\tests\MWDoF.Tests\MWDoF.Tests.csproj") {
        dotnet run --project "$repoRoot\tests\MWDoF.Tests\MWDoF.Tests.csproj" -c Release
        if ($LASTEXITCODE -ne 0) { throw "C# unit tests failed!" }
    }
}

Write-Host "=== MWDoF Build Complete ===" -ForegroundColor Green
