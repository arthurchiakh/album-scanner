# Compatibility entry point. Desktop implementation lives under desktop/.
param([switch]$Test, [switch]$Package, [string]$PackageDirectory = 'artifacts/AlbumScanner-win-x64')
$ErrorActionPreference = 'Stop'
$packagePath = if ([IO.Path]::IsPathRooted($PackageDirectory)) { $PackageDirectory } else { Join-Path $PSScriptRoot $PackageDirectory }
& (Join-Path $PSScriptRoot 'desktop/build.ps1') -Test:$Test -Package:$Package -PackageDirectory $packagePath
