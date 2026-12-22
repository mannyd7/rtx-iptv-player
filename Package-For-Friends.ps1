param(
    [ValidateSet('Friends', 'Full')]
    [string]$Edition = 'Friends'
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

$distRoot = Join-Path $root 'dist'
$stageDir = Join-Path $distRoot "RtxIptvPlayer-$Edition-win-x64"
$zipPath  = Join-Path $distRoot "RtxIptvPlayer-$Edition-win-x64.zip"

if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
if (Test-Path $zipPath)  { Remove-Item -Force $zipPath }
New-Item -ItemType Directory -Force -Path $distRoot | Out-Null

Write-Host "Publishing self-contained Windows x64 ($Edition Edition)..." -ForegroundColor Green
& $dotnet publish (Join-Path $root 'IptvPlayer.csproj') `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:Platform=x64 `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $stageDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with code $LASTEXITCODE" }

# In Friends Watch-Party Edition, trim heavy offline-encoding/AI-60fps assets to keep zip lightweight (~90-110 MB)
if ($Edition -eq 'Friends') {
    Write-Host "Trimming offline studio binaries for compact Friends Watch-Party zip..." -ForegroundColor Cyan
    Remove-Item -Recurse -Force (Join-Path $stageDir 'vapoursynth') -ErrorAction SilentlyContinue
    Remove-Item -Force (Join-Path $stageDir 'tools\ffmpeg.exe') -ErrorAction SilentlyContinue
    Remove-Item -Force (Join-Path $stageDir 'tools\ffprobe.exe') -ErrorAction SilentlyContinue
    Remove-Item -Force (Join-Path $stageDir 'tools\rnnoise.rnnn') -ErrorAction SilentlyContinue
}

# Remove any leftover .pdb files
Get-ChildItem -Path $stageDir -Filter '*.pdb' -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

# Include a clean README for friends
$readme = @"
============================================================
  RTX IPTV Player — Watch Party Edition ($Edition)
============================================================

No installation or .NET runtime required!

HOW TO USE:
1. Extract this entire folder somewhere (e.g. Desktop or Documents).
2. Double-click RtxIptvPlayer.exe once to launch it.
   (This automatically registers the rtxiptv:// link handler for your user.)
3. To join a friend's Watch Party from Discord:
   - Click the https://.../join/... link in Discord and click "Open in RTX IPTV Player", OR
   - Click "Party" in the top bar -> "Join via Discord Link" and paste the link!

FEATURES INCLUDED:
- Synchronized Watch Party playback + Live Chat box + Fullscreen chat toasts
- Works with Jellyfin servers, YouTube links, IPTV streams, and Host-streamed local files
- Automatic NVIDIA RTX VSR + RTX HDR on RTX GPUs, and safe GLSL shader / GPU playback on AMD, Intel, and GTX PCs
- Hotkeys: Space (Pause), F / Double-click (Fullscreen), A (Audio track), S (Subtitles), M (Mute), V (RTX VSR)
"@
Set-Content -Path (Join-Path $stageDir 'README-FOR-FRIENDS.txt') -Value $readme -Encoding UTF8

Write-Host "Compressing $zipPath ..." -ForegroundColor Green
Compress-Archive -Path "$stageDir\*" -DestinationPath $zipPath -CompressionLevel Optimal

$sizeMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Host "DONE! Package ready: $zipPath ($sizeMb MB)" -ForegroundColor Green
