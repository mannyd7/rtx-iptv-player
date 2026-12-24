param(
    [string]$Version = '1.0.0',
    [string]$GitHubRepo = '',
    [string]$RelayUrl = '',
    [ValidateSet('Friends', 'Full')]
    [string]$WindowsEdition = 'Friends',
    [switch]$SkipWindows,
    [switch]$SkipAndroid
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$distRoot = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $distRoot | Out-Null

# Convert semantic version (e.g. "1.2.3") to monotonic Android versionCode (e.g. 10203)
$vParts = ($Version.TrimStart('v', 'V') -split '\.') | ForEach-Object { [int]$_ }
$vMaj = if ($vParts.Count -ge 1) { $vParts[0] } else { 1 }
$vMin = if ($vParts.Count -ge 2) { $vParts[1] } else { 0 }
$vPat = if ($vParts.Count -ge 3) { $vParts[2] } else { 0 }
$androidVersionCode = ($vMaj * 10000) + ($vMin * 100) + $vPat
$cleanVersion = "$vMaj.$vMin.$vPat"

Write-Host "============================================================" -ForegroundColor Green
Write-Host "  RTX IPTV Unified Release Builder — v$cleanVersion" -ForegroundColor Green
if ($GitHubRepo) {
    Write-Host "  OTA GitHub Repo: github.com/$GitHubRepo" -ForegroundColor Cyan
}
Write-Host "============================================================" -ForegroundColor Green

if (-not $SkipWindows) {
    $dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
    if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

    $stageDir = Join-Path $distRoot "RtxIptvPlayer-$WindowsEdition-win-x64"
    $zipPath  = Join-Path $distRoot "RtxIptvPlayer-$WindowsEdition-win-x64.zip"
    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
    if (Test-Path $zipPath)  { Remove-Item -Force $zipPath }

    Write-Host "`n[1/2] Building Windows PC ($WindowsEdition Edition) v$cleanVersion..." -ForegroundColor Cyan
    $dotnetArgs = @(
        'publish', (Join-Path $root 'IptvPlayer.csproj'),
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:Platform=x64',
        "-p:Version=$cleanVersion",
        "-p:InformationalVersion=$cleanVersion",
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-o', $stageDir
    )
    if ($GitHubRepo) {
        $dotnetArgs += "-p:GitHubRepo=$GitHubRepo"
    }

    & $dotnet @dotnetArgs
    if ($LASTEXITCODE -ne 0) { throw "Windows dotnet publish failed (exit $LASTEXITCODE)" }

    if ($WindowsEdition -eq 'Friends') {
        Remove-Item -Recurse -Force (Join-Path $stageDir 'vapoursynth') -ErrorAction SilentlyContinue
        Remove-Item -Force (Join-Path $stageDir 'tools\ffmpeg.exe') -ErrorAction SilentlyContinue
        Remove-Item -Force (Join-Path $stageDir 'tools\ffprobe.exe') -ErrorAction SilentlyContinue
        Remove-Item -Force (Join-Path $stageDir 'tools\rnnoise.rnnn') -ErrorAction SilentlyContinue
    }
    Get-ChildItem -Path $stageDir -Filter '*.pdb' -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

    $readme = @"
============================================================
  RTX IPTV Player — Watch Party Edition v$cleanVersion
============================================================

No installation or .NET runtime required!

HOW TO USE:
1. Extract this entire folder somewhere (e.g. Desktop or Documents).
2. Double-click RtxIptvPlayer.exe once to launch it.
   (This registers the rtxiptv:// link handler automatically.)
3. To join a friend's Watch Party from Discord:
   - Click the https://.../join/... link in Discord and click "Open in RTX IPTV Player", OR
   - Click "Party" in the top bar -> "Join via Discord Link" and paste the link!

OTA UPDATES:
- Open the right-hand Settings panel to check for or configure GitHub Releases OTA updates.
"@
    Set-Content -Path (Join-Path $stageDir 'README-FOR-FRIENDS.txt') -Value $readme -Encoding UTF8

    Compress-Archive -Path "$stageDir\*" -DestinationPath $zipPath -CompressionLevel Optimal
    $winMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 1)
    Write-Host "Windows package ready: $zipPath ($winMb MB)" -ForegroundColor Green
}

if (-not $SkipAndroid) {
    Write-Host "`n[2/2] Building Android Lite Signed Release APK v$cleanVersion (code $androidVersionCode)..." -ForegroundColor Cyan
    $jdkRoot = Join-Path $env:LOCALAPPDATA 'Programs\jdk-17'
    if (Test-Path "$jdkRoot\bin\java.exe") {
        $env:JAVA_HOME = $jdkRoot
        $env:PATH = "$jdkRoot\bin;$env:PATH"
    }
    if (-not $env:ANDROID_HOME -and (Test-Path (Join-Path $env:LOCALAPPDATA 'Android\Sdk'))) {
        $env:ANDROID_HOME = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
    }

    Push-Location (Join-Path $root 'android')
    try {
        $gradleArgs = @(
            'assembleRelease',
            "-PappVersionName=$cleanVersion",
            "-PappVersionCode=$androidVersionCode"
        )
        if ($GitHubRepo) {
            $gradleArgs += "-PgithubRepo=$GitHubRepo"
        }
        if ($RelayUrl) {
            $gradleArgs += "-PrelayUrl=$RelayUrl"
        }
        & '.\gradlew.bat' @gradleArgs
        if ($LASTEXITCODE -ne 0) { throw "Android Gradle build failed (exit $LASTEXITCODE)" }
    } finally {
        Pop-Location
    }

    $apkSrc = Join-Path $root 'android\app\build\outputs\apk\release\app-release.apk'
    if (-not (Test-Path $apkSrc)) {
        $apkSrc = Get-ChildItem (Join-Path $root 'android\app\build\outputs\apk\release') -Filter '*.apk' | Select-Object -First 1 -ExpandProperty FullName
    }
    $apkDst = Join-Path $distRoot 'RtxIptvLite-android.apk'
    Copy-Item -Path $apkSrc -Destination $apkDst -Force
    $apkMb = [Math]::Round((Get-Item $apkDst).Length / 1MB, 1)
    Write-Host "Android APK ready: $apkDst ($apkMb MB)" -ForegroundColor Green
}

Write-Host "`nAll requested release artifacts are ready in: $distRoot" -ForegroundColor Green
Write-Host "Upload BOTH files to a GitHub Release tagged 'v$cleanVersion' for 1-click OTA updates on PC & Android!" -ForegroundColor Yellow
