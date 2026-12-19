<#
.SYNOPSIS
    Creates a one-click "SlateCast" desktop shortcut pointing to the built WPF broadcaster executable.
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$ExePath = Join-Path $RepoRoot "src\SlateCast.Host.Wpf\bin\x64\$Configuration\net10.0-windows10.0.19041.0\win-x64\SlateCast.Host.Wpf.exe"

if (-not (Test-Path $ExePath)) {
    Write-Host "Executable not found at $ExePath. Run 'dotnet build SlateCast.sln' first." -ForegroundColor Red
    exit 1
}

$Desktop = [Environment]::GetFolderPath("Desktop")
$ShortcutPath = Join-Path $Desktop "SlateCast.lnk"

$WshShell = New-Object -ComObject WScript.Shell
$Shortcut = $WshShell.CreateShortcut($ShortcutPath)
$Shortcut.TargetPath = $ExePath
$Shortcut.WorkingDirectory = Split-Path -Parent $ExePath
$Shortcut.Description = "SlateCast — Low-Latency Screen Mirroring Broadcaster"
$Shortcut.Save()

Write-Host "Created desktop shortcut: $ShortcutPath" -ForegroundColor Green
Write-Host "Target: $ExePath"
