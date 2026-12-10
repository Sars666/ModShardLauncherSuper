param(
    [string]$BaseDir = "",
    [string]$OutDir = (Split-Path $PSScriptRoot -Parent),
    [switch]$CopyMods
)
$ErrorActionPreference = 'Stop'

# Delegates to the unified .NET 10 single-file build pipeline (build-super.ps1).
& (Join-Path $PSScriptRoot 'build-super.ps1') -OutDir $OutDir
