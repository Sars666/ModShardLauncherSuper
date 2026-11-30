param(
    [Parameter(Mandatory=$true)][string]$BaseDir,
    [string]$OutDir = (Split-Path $PSScriptRoot -Parent),
    [switch]$CopyMods
)
$ErrorActionPreference = 'Stop'

$srcDir = $PSScriptRoot
$workDir = Join-Path $OutDir ".build-tmp"
$bundleDir = Join-Path $workDir "bundle"

if (Test-Path $workDir) { Remove-Item $workDir -Recurse -Force }
New-Item -ItemType Directory -Path $bundleDir -Force | Out-Null

# 1. Compile MslWorkbench.dll with built-in Windows .NET Framework csc.exe.
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$wbDll = Join-Path $workDir "MslWorkbench.dll"
& $csc /nologo /target:library /optimize+ /utf8output `
    /out:$wbDll `
    /r:"$wpf\PresentationFramework.dll" `
    /r:"$wpf\PresentationCore.dll" `
    /r:"$wpf\WindowsBase.dll" `
    /r:System.Xaml.dll `
    /r:System.Runtime.Serialization.dll `
    /r:System.Core.dll `
    (Join-Path $srcDir "Loc.cs") `
    (Join-Path $srcDir "MslBridge.cs") `
    (Join-Path $srcDir "WorkbenchModels.cs") `
    (Join-Path $srcDir "PatchPipeline.cs") `
    (Join-Path $srcDir "LogStore.cs") `
    (Join-Path $srcDir "WorkbenchWindow.cs")
if ($LASTEXITCODE -ne 0) { throw "csc compilation failed." }
Write-Output "Compiled $wbDll"

# 2. Ensure clean user folders exist.
foreach ($emptyDir in @('Mods', 'ModSources', 'logs', 'output')) {
    $d = Join-Path $OutDir $emptyDir
    New-Item -ItemType Directory -Path $d -Force | Out-Null
    $gk = Join-Path $d ".gitkeep"
    if (!(Test-Path $gk)) { "" | Set-Content -LiteralPath $gk -NoNewline }
}
if (!(Test-Path (Join-Path $OutDir "Settings.json"))) {
    '{"Language":"Chinese","EnableLogger":true,"EnableMods":[]}' | Set-Content -LiteralPath (Join-Path $OutDir "Settings.json") -Encoding utf8
}

# 3. Extract bundled ModShardLauncher.dll from base single-file apphost.
$baseExe = Join-Path $BaseDir "ModShardLauncher.exe"
python (Join-Path $srcDir "bundle.py") $baseExe extract $bundleDir
if ($LASTEXITCODE -ne 0) { throw "bundle.py extract failed." }

# 4. Patch ModShardLauncher.dll using Mono.Cecil (kept in .build-tmp, not left loose in root).
$patchedDll = Join-Path $workDir "ModShardLauncher.dll"
$cecilPath = Join-Path $srcDir "Mono.Cecil.dll"
if (!(Test-Path $cecilPath)) { $cecilPath = Join-Path $BaseDir "Mono.Cecil.dll" }
& (Join-Path $srcDir "patch-workbench.ps1") `
    -SourceDll (Join-Path $bundleDir "ModShardLauncher.dll") `
    -WorkbenchDll $wbDll `
    -BundleDir $bundleDir `
    -DestinationDll $patchedDll `
    -CecilDll $cecilPath

# 5. Re-embed patched ModShardLauncher.dll into standalone ModShardLauncherSuper.exe (--windows-gui).
$outExe = Join-Path $OutDir "ModShardLauncherSuper.exe"
python (Join-Path $srcDir "bundle.py") $baseExe patch $patchedDll $outExe --windows-gui
if ($LASTEXITCODE -ne 0) { throw "bundle.py patch failed." }

# 6. Clean temporary build folder.
Remove-Item $workDir -Recurse -Force

Write-Output "MSL-Super release build ready: $outExe"
