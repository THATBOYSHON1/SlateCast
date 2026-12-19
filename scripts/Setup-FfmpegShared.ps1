<#
.SYNOPSIS
    Downloads and extracts FFmpeg 7.x Windows x64 SHARED DLLs matching FFmpeg.AutoGen 7.0.0.
.DESCRIPTION
    SIPSorceryMedia.FFmpeg 8.0.7 binds to FFmpeg.AutoGen 7.0.0 (FFmpeg 7.0/7.1 ABI:
    avcodec-61, avformat-61, avutil-59, swscale-8, swresample-5).
    Installs shared DLLs into D:\Tools\ffmpeg\bin (outside git repo).
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "D:\Tools\ffmpeg",
    [string]$DownloadUrl = "https://github.com/GyanD/codexffmpeg/releases/download/7.1.1/ffmpeg-7.1.1-full_build-shared.zip"
)

$ErrorActionPreference = "Stop"
$BinDir = Join-Path $InstallDir "bin"
$RequiredDlls = @("avcodec-61.dll", "avformat-61.dll", "avutil-59.dll", "swscale-8.dll", "swresample-5.dll")

# Skip if already installed and complete
if (Test-Path $BinDir) {
    $missing = $RequiredDlls | Where-Object { -not (Test-Path (Join-Path $BinDir $_)) }
    if (-not $missing) {
        Write-Host "FFmpeg 7.1 shared DLLs already installed in $BinDir" -ForegroundColor Green
        Get-ChildItem $BinDir -Filter "*.dll" | Select-Object Name, Length | Format-Table -AutoSize
        exit 0
    }
}

$TempZip = Join-Path $env:TEMP "ffmpeg-7.1-win64-shared.zip"
$TempExtract = Join-Path $env:TEMP "ffmpeg-7.1-extract"

Write-Host "Downloading FFmpeg 7.1 shared (Windows x64)..." -ForegroundColor Cyan
Write-Host "  Source: $DownloadUrl"
Invoke-WebRequest -Uri $DownloadUrl -OutFile $TempZip -UseBasicParsing

if (Test-Path $TempExtract) {
    Remove-Item $TempExtract -Recurse -Force
}

Write-Host "Extracting archive..." -ForegroundColor Cyan
Expand-Archive -Path $TempZip -DestinationPath $TempExtract -Force

$ExtractedBin = Get-ChildItem -Path $TempExtract -Recurse -Directory -Filter "bin" | Select-Object -First 1
if (-not $ExtractedBin) {
    throw "Could not locate 'bin' folder inside extracted FFmpeg archive."
}

New-Item -ItemType Directory -Force -Path $BinDir | Out-Null
Copy-Item -Path (Join-Path $ExtractedBin.FullName "*.dll") -Destination $BinDir -Force

Remove-Item $TempZip -Force -ErrorAction SilentlyContinue
Remove-Item $TempExtract -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "Installed FFmpeg 7.1 shared DLLs to $BinDir" -ForegroundColor Green
$verifyMissing = $RequiredDlls | Where-Object { -not (Test-Path (Join-Path $BinDir $_)) }
if ($verifyMissing) {
    throw "Missing expected DLLs after extraction: $($verifyMissing -join ', ')"
}

Get-ChildItem $BinDir -Filter "*.dll" | Select-Object Name, Length | Format-Table -AutoSize
