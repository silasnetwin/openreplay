<#
.SYNOPSIS
  Builds a Release zip for GitHub (consumed by the in-app auto updater).
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Version 1.5.1
.EXAMPLE
  gh release create v1.5.1 publish\OpenReplay-v1.5.1-win-x64.zip --title "OpenReplay v1.5.1" --notes "see CHANGELOG.md"
#>
param(
    [string]$Version = "",
    [switch]$SkipFFmpeg
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$proj = Get-Content (Join-Path $root 'OpenReplay.csproj')
    $Version = $proj.Project.PropertyGroup.Version
    if ([string]::IsNullOrWhiteSpace($Version)) { $Version = '1.4.2' }
}
Write-Host "==> OpenReplay v$Version (win-x64, framework-dependent)"

$outDir = Join-Path $root 'publish\app'
$zipDir = Join-Path $root 'publish'
Remove-Item $outDir -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $outDir, $zipDir | Out-Null

# Stop a running instance so publish output is not locked (dev build only).
Get-Process OpenReplay -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600
# Killed app instances can orphan their ffmpeg child - clean those up too.
Get-Process ffmpeg -ErrorAction SilentlyContinue | ForEach-Object {
    try {
        if ($_.Path -and $_.Path.StartsWith($root)) { $_.Kill() }
    } catch {}
}
Start-Sleep -Milliseconds 400

dotnet publish (Join-Path $root 'OpenReplay.csproj') `
    -c Release -r win-x64 --self-contained false `
    -p:Version=$Version `
    -o $outDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# Bundle ffmpeg.exe next to the exe when available (Recorder prefers local ffmpeg.exe).
if (-not $SkipFFmpeg) {
    $ff = $null
    $where = Get-Command ffmpeg -ErrorAction SilentlyContinue
    if ($where) { $ff = $where.Source }
    if (-not $ff) {
        $cand = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Recurse -Filter ffmpeg.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match 'ffmpeg-\d.*\\bin\\ffmpeg\.exe$' } | Select-Object -First 1
        if ($cand) { $ff = $cand.FullName }
    }
    if ($ff -and (Test-Path $ff)) {
        Copy-Item $ff (Join-Path $outDir 'ffmpeg.exe') -Force
        Write-Host "    bundled ffmpeg.exe <- $ff"
    } else {
        Write-Warning "ffmpeg.exe not found - release zip will rely on ffmpeg from PATH."
    }
}

# Bundle Inter (Medal's UI font, SIL OFL) when available - install.ps1 registers it per-user.
$interSrc = @(
    (Join-Path $env:LOCALAPPDATA 'Microsoft\Windows\Fonts\InterVariable.ttf'),
    (Join-Path $env:TEMP 'Inter41\InterVariable.ttf')
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($interSrc) {
    New-Item -ItemType Directory -Force (Join-Path $outDir 'Fonts') | Out-Null
    Copy-Item $interSrc (Join-Path $outDir 'Fonts\InterVariable.ttf') -Force
    Write-Host "    bundled InterVariable.ttf"
}

$zipName = "OpenReplay-v$Version-win-x64.zip"
$zipPath = Join-Path $zipDir $zipName
Remove-Item $zipPath -Force -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $outDir '*') -DestinationPath $zipPath -CompressionLevel Optimal
$sizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
$hash = (Get-FileHash -Algorithm SHA256 $zipPath).Hash.ToLowerInvariant()
$shaPath = Join-Path $zipDir ($zipName + ".sha256")
"$hash  $zipName" | Set-Content -Path $shaPath -Encoding ASCII
Write-Host "==> Created $zipPath ($sizeMb MB)"
Write-Host "==> SHA256: $hash ($shaPath)" "
Write-Host ""
Write-Host "Next steps:"
Write-Host "  git push"
Write-Host "  gh release create v$Version `"$zipPath`" --title `"OpenReplay v$Version`" --notes `"…`""
