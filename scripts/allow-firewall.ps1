# Allow inbound Minecraft server connections (TCP), Simple Voice Chat (UDP) and Java in Windows Firewall.
# Run as Administrator (right-click -> Run with PowerShell, or from an elevated prompt):
#   powershell -ExecutionPolicy Bypass -File scripts\allow-firewall.ps1
# Optional: -Port 25565 -VoicePort 49587 -JavaPath "D:\.minecraft\runtime\java-runtime-gamma\windows\java-runtime-gamma\bin\java.exe"
param(
    [int]$Port = 25565,
    [int]$VoicePort = 0,
    [string]$JavaPath = ""
)

$ErrorActionPreference = 'Stop'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "This script must be run as Administrator." -ForegroundColor Red
    exit 1
}

if (-not (Get-NetFirewallRule -DisplayName 'CraftHost Minecraft Server' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName 'CraftHost Minecraft Server' -Description 'CraftHost: inbound Minecraft server port (TCP)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -Profile Any | Out-Null
    Write-Host "Added firewall rule for TCP port $Port."
} else {
    Write-Host "Firewall rule 'CraftHost Minecraft Server' already exists."
}

if ($VoicePort -gt 0 -and -not (Get-NetFirewallRule -DisplayName 'CraftHost Voice Chat' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName 'CraftHost Voice Chat' -Description 'CraftHost: Simple Voice Chat (UDP)' -Direction Inbound -Action Allow -Protocol UDP -LocalPort $VoicePort -Profile Any | Out-Null
    Write-Host "Added firewall rule for voice chat UDP port $VoicePort."
}

if ($JavaPath -and (Test-Path -LiteralPath $JavaPath) -and -not (Get-NetFirewallRule -DisplayName 'CraftHost Minecraft Server Java' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName 'CraftHost Minecraft Server Java' -Description 'CraftHost: Java runtime used by Minecraft server' -Direction Inbound -Action Allow -Program $JavaPath -Profile Any | Out-Null
    Write-Host "Added firewall rule for Java: $JavaPath"
}
