#Requires -Version 7.0
param([switch]$Test, [switch]$Package, [string]$PackageDirectory = 'artifacts/AlbumScanner-win-x64')
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.tools/dotnet'
$env:NUGET_PACKAGES = Join-Path $PSScriptRoot '.tools/packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
dotnet build AlbumScanner.slnx --configuration Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
if ($Test) {
    dotnet test tests/AlbumScanner.Tests --configuration Release --no-build --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
}
if ($Package) {
    $packagePath = if ([System.IO.Path]::IsPathRooted($PackageDirectory)) { $PackageDirectory } else { Join-Path $PSScriptRoot $PackageDirectory }
    $destination = [System.IO.Path]::GetFullPath($packagePath)
    dotnet publish src/AlbumScanner.Desktop --configuration Release --runtime win-x64 --self-contained true --output $destination --nologo '-p:PublishSingleFile=false' '-p:PublishTrimmed=false'
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $destination
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination $destination
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.md') -Destination $destination
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs') -Destination $destination -Recurse -Force
    $licenses = Join-Path $destination 'licenses'
    New-Item -ItemType Directory -Path $licenses -Force | Out-Null
    $dependencies = Get-Content -LiteralPath (Join-Path $destination 'AlbumScanner.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    foreach ($entry in $dependencies.libraries.GetEnumerator()) {
        $packageVersion = $entry.Key
        if ($entry.Value.type -eq 'package') {
            $cachePath = $entry.Value.path
        } elseif ($entry.Value.type -eq 'runtimepack') {
            # The publish manifest prefixes runtime pack IDs and omits their cache paths.
            $packageVersion = $packageVersion -replace '^runtimepack\.', ''
            $cachePath = $packageVersion.ToLowerInvariant()
        } else {
            continue
        }
        $packagePath = Join-Path $env:NUGET_PACKAGES $cachePath
        foreach ($item in Get-ChildItem -LiteralPath $packagePath -File | Where-Object { $_.Name -match '^(LICEN[CS]E|COPYING|NOTICE|THIRD[-_. ]?PARTY)' }) {
            $label = $packageVersion.Replace('/', '-') + '-' + $item.Name
            Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $licenses $label)
        }
    }
    Copy-Item -LiteralPath 'src/AlbumScanner.Desktop/packages.lock.json' -Destination (Join-Path $destination 'dependency-versions.json')
    $archive = $destination + '.zip'
    Compress-Archive -LiteralPath $destination -DestinationPath $archive -Force
    Write-Output "Portable application: $destination"
    Write-Output "Archive: $archive"
}
