# Publish CraftHost for GitHub Releases: self-contained single-file EXE, portable ZIP and SHA-256 checksums.
# Run from the repository root:
#   powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
# Optional Inno Setup installer is built separately when ISCC.exe is installed.

param([switch]$SkipPortableZip)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    & (Join-Path $PSScriptRoot 'verify-release.ps1')
    [xml]$csproj = Get-Content (Join-Path $root 'src\CraftHost\CraftHost.csproj') -Raw -Encoding UTF8
    $version = [string]$csproj.Project.PropertyGroup.Version

    dotnet publish src\CraftHost\CraftHost.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o dist\win-x64
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    $exe = Join-Path $root 'dist\win-x64\CraftHost.exe'
    $releaseDir = Join-Path $root 'dist\release'
    New-Item -ItemType Directory -Force $releaseDir | Out-Null

    $hashLines = @()
    $exeHash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    $hashLines += "$exeHash  CraftHost.exe"
    if (-not $SkipPortableZip) {
        $stage = Join-Path $root "dist\portable-stage-$version"
        if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
        New-Item -ItemType Directory -Force $stage | Out-Null
        Copy-Item $exe (Join-Path $stage 'CraftHost.exe')
        Copy-Item (Join-Path $root 'README.md') (Join-Path $stage 'README.md')
        $zipPath = Join-Path $releaseDir "CraftHost-$version-win-x64.zip"
        if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
        Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath -CompressionLevel Optimal
        Remove-Item $stage -Recurse -Force
        $zipHash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $hashLines += "$zipHash  CraftHost-$version-win-x64.zip"
    }

    $checksums = Join-Path $releaseDir 'SHA256SUMS.txt'
    ($hashLines -join "`n") + "`n" | Set-Content $checksums -Encoding ASCII
    Write-Host "Published EXE: $exe"
    Write-Host "Release assets + checksums: $releaseDir"
}
finally {
    Pop-Location
}
