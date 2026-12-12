param(
    [string]$OutDir = (Split-Path $PSScriptRoot -Parent),
    [switch]$SkipPublish
)
$ErrorActionPreference = 'Stop'

$srcDir = $PSScriptRoot
$baseLibs = Join-Path $srcDir '.base-libs'
$buildTmp = Join-Path $srcDir '.build-tmp'
$stageDir = Join-Path $buildTmp 'stage'
$publishDir = Join-Path $buildTmp 'publish'

if (!(Test-Path (Join-Path $baseLibs 'ModShardLauncher.dll'))) {
    throw "Missing base libraries in $baseLibs. Restore from .backup-v1.2.0\ModShardLauncherSuper.exe first."
}

if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

Write-Output '=== [1/3] Building MslWorkbench.dll (.NET 10) ==='
dotnet build (Join-Path $srcDir 'MslWorkbench.csproj') -c Release -o (Join-Path $buildTmp 'wb-out')
if ($LASTEXITCODE -ne 0) { throw 'MslWorkbench build failed.' }
$wbDll = Join-Path $buildTmp 'wb-out\MslWorkbench.dll'
Copy-Item -LiteralPath $wbDll -Destination (Join-Path $stageDir 'MslWorkbench.dll') -Force

Write-Output '=== [2/3] Running MslSuperBuilder (Mono.Cecil Trampolines) ==='
dotnet run --project (Join-Path $srcDir 'MslSuperBuilder\MslSuperBuilder.csproj') -c Release -- `
    --base-libs $baseLibs `
    --workbench-dll $wbDll `
    --out-dir $stageDir `
    --msle-dll (Join-Path $baseLibs 'ModShardLauncher.Enhanced.dll')
if ($LASTEXITCODE -ne 0) { throw 'MslSuperBuilder trampoline injection failed.' }

if ($SkipPublish) {
    Write-Output "SkipPublish set; staged assemblies ready at $stageDir"
    exit 0
}

Write-Output '=== [3/3] Publishing single-file .NET 10 ModShardLauncherSuper.exe ==='
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
dotnet publish (Join-Path $srcDir 'MslSuperHost\MslSuperHost.csproj') -c Release -r win-x64 --self-contained true -o $publishDir
if ($LASTEXITCODE -ne 0) { throw 'MslSuperHost publish failed.' }

$builtExe = Join-Path $publishDir 'ModShardLauncherSuper.exe'
if (!(Test-Path $builtExe)) { throw "Expected output exe missing: $builtExe" }

$destExe = Join-Path $OutDir 'ModShardLauncherSuper.exe'
$tmpDest = "$destExe.new.tmp"
Copy-Item -LiteralPath $builtExe -Destination $tmpDest -Force
Move-Item -LiteralPath $tmpDest -Destination $destExe -Force

$info = Get-Item $destExe
Write-Output ("=== SUCCESS: {0} ({1:N2} MB) ===" -f $info.FullName, ($info.Length / 1MB))
