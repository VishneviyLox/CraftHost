# Copy Xaero's World Map and Minimap data (map cache, waypoints, settings) to the server profile.
# Run on EACH player's PC. The game must be closed while copying.
#
# Examples:
#   powershell -ExecutionPolicy Bypass -File scripts\transfer-xaero-map.ps1 -MinecraftDir "$env:APPDATA\.minecraft" -Source "<old profile name>" -ServerAddress "<server IP>"
#   powershell -ExecutionPolicy Bypass -File scripts\transfer-xaero-map.ps1 -MinecraftDir "D:\.minecraft" -Source "Multiplayer_<old IP>" -ServerAddress "<new server IP>"
#
# If -Source is omitted, the script lists available folders with map data.
param(
    [string]$MinecraftDir = "",
    [string]$Source = "",
    [string]$ServerAddress = ""
)

$ErrorActionPreference = 'Stop'

function Resolve-MinecraftDir([string]$dir) {
    if ($dir) { return $dir }
    $candidates = @(
        (Join-Path $env:APPDATA '.minecraft'),
        (Join-Path $env:USERPROFILE '.minecraft'),
        'C:\.minecraft',
        'D:\.minecraft'
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $c 'xaero')) { return $c }
    }
    throw "Could not find .minecraft with an 'xaero' folder. Pass -MinecraftDir explicitly."
}

$mc = Resolve-MinecraftDir $MinecraftDir
$xaero = Join-Path $mc 'xaero'
if (-not (Test-Path -LiteralPath $xaero)) { throw "Folder not found: $xaero" }

$wmRoot = Join-Path $xaero 'world-map'
$mmRoot = Join-Path $xaero 'minimap'

if (-not $Source) {
    Write-Host "Minecraft folder: $mc"
    Write-Host ""
    Write-Host "Available world-map profiles:"
    if (Test-Path -LiteralPath $wmRoot) {
        Get-ChildItem -LiteralPath $wmRoot -Directory | Where-Object { $_.Name -notlike '*.backup-*' } | ForEach-Object { Write-Host ("  " + $_.Name) }
    }
    Write-Host ""
    Write-Host "Available minimap profiles:"
    if (Test-Path -LiteralPath $mmRoot) {
        Get-ChildItem -LiteralPath $mmRoot -Directory | Where-Object { $_.Name -notlike '*.backup-*' } | ForEach-Object { Write-Host ("  " + $_.Name) }
    }
    Write-Host ""
    Write-Host "Run again with -Source <profile folder name> -ServerAddress <server IP>."
    exit 0
}

if (-not $ServerAddress) { throw "Pass -ServerAddress <IP or host of the server>, for example -ServerAddress 192.168.1.10" }

$targetName = "Multiplayer_$ServerAddress"