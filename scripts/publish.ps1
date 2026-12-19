# Publish CraftHost as a self-contained single-file EXE for Windows x64.
# Run from the repository root:  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    dotnet publish src\CraftHost\CraftHost.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o dist\win-x64
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
    Write-Host "Published: $root\dist\win-x64\CraftHost.exe"
}
finally {
    Pop-Location
}
