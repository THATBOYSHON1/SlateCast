<#
.SYNOPSIS
    Opens inbound TCP and UDP port 5088 on the Windows Firewall Private profile for SlateCast Local LAN mode.
.DESCRIPTION
    Run as Administrator. Allows iPhone, Android, Smart TV, and PS4 browsers on the same home Wi-Fi
    to reach SlateCast's embedded LAN server without exposing anything on Public networks.
#>
[CmdletBinding()]
param(
    [int]$Port = 5088
)

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "Please run this script as Administrator (Right-click PowerShell -> Run as Administrator)." -ForegroundColor Red
    exit 1
}

$tcpRule = "SlateCast LAN TCP $Port"
$udpRule = "SlateCast LAN UDP $Port"

Remove-NetFirewallRule -DisplayName $tcpRule -ErrorAction SilentlyContinue
Remove-NetFirewallRule -DisplayName $udpRule -ErrorAction SilentlyContinue

New-NetFirewallRule -DisplayName $tcpRule -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -Profile Private | Out-Null
New-NetFirewallRule -DisplayName $udpRule -Direction Inbound -Action Allow -Protocol UDP -LocalPort $Port -Profile Private | Out-Null

Write-Host "Windows Firewall rules added for Private profile: TCP/UDP port $Port OPEN." -ForegroundColor Green
