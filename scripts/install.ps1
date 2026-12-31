<#
.SYNOPSIS
  Installs (or updates/repairs) OpenReplay per-user:
    %LOCALAPPDATA%\Programs\OpenReplay (+ Desktop/Start-Menu shortcuts, uninstall entry)
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\install.ps1
  powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -FromZip .\publish\OpenReplay-v1.4.2-win-x64.zip
#>
param(
    [string]$FromZip = "",
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\OpenReplay'),
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

# --- resolve source folder -------------------------------------------------
$srcDir = $null
$tempDir = $null
if (-not [string]::IsNullOrWhiteSpace($FromZip)) {
    if (-not (Test-Path $FromZip)) { throw "Zip not found: $FromZip" }
    $tempDir = Join-Path $env:TEMP ("OpenReplay-install-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $tempDir | Out-Null
    Expand-Archive -Path $FromZip -DestinationPath $tempDir -Force
    # zip may wrap files in a subfolder
    $exe = Get-ChildItem $tempDir -Recurse -Filter OpenReplay.exe | Select-Object -First 1
    if (-not $exe) { throw "OpenReplay.exe not found in zip." }
    $srcDir = $exe.Directory.FullName
} else {
    $publishDir = Join-Path $root 'publish\app'
    if (Test-Path (Join-Path $publishDir 'OpenReplay.exe')) {
        $srcDir = $publishDir
    } elseif (Test-Path (Join-Path $root 'bin\x64\Debug\net8.0-windows\OpenReplay.exe')) {
        $srcDir = Join-Path $root 'bin\x64\Debug\net8.0-windows'
        Write-Warning "No publish output found - falling back to Debug build. Run scripts\publish.ps1 for a Release install."
    } else {
        throw "No build output found. Run scripts\publish.ps1 first, or pass -FromZip <path>."
    }
}
Write-Host "==> Source : $srcDir"
Write-Host "==> Target : $InstallDir"

# --- stop app if it runs from the install dir ------------------------------
$exeTarget = Join-Path $InstallDir 'OpenReplay.exe'
Get-Process OpenReplay -ErrorAction SilentlyContinue | ForEach-Object {
    try {
        if ($_.Path -and ($_.Path -eq $exeTarget -or $_.Path.StartsWith($InstallDir))) {
            Write-Host "    stopping running OpenReplay ($($_.Id))"
            $_.Kill()
        }
    } catch {}
}
Start-Sleep -Milliseconds 700

# Orphan ffmpeg from a killed app instance would lock ffmpeg.exe in the install dir.
Get-Process ffmpeg -ErrorAction SilentlyContinue | ForEach-Object {
    try {
        if ($_.Path -and $_.Path.StartsWith($InstallDir)) { $_.Kill() }
    } catch {}
}
Start-Sleep -Milliseconds 700

New-Item -ItemType Directory -Force $InstallDir | Out-Null
try {
    Copy-Item -Path (Join-Path $srcDir '*') -Destination $InstallDir -Recurse -Force -ErrorAction Stop
} catch {
    Start-Sleep -Seconds 2
    Copy-Item -Path (Join-Path $srcDir '*') -Destination $InstallDir -Recurse -Force -ErrorAction Stop
}

# --- ensure bundled ffmpeg.exe ---------------------------------------------
$ffTarget = Join-Path $InstallDir 'ffmpeg.exe'
if (-not (Test-Path $ffTarget)) {
    $ff = $null
    $where = Get-Command ffmpeg -ErrorAction SilentlyContinue
    if ($where) { $ff = $where.Source }
    if (-not $ff) {
        $cand = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Recurse -Filter ffmpeg.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match 'ffmpeg-\d.*\\bin\\ffmpeg\.exe$' } | Select-Object -First 1
        if ($cand) { $ff = $cand.FullName }
    }
    if ($ff -and (Test-Path $ff)) {
        Copy-Item $ff $ffTarget -Force
        Write-Host "    bundled ffmpeg.exe <- $ff"
    } else {
        Write-Warning "ffmpeg.exe not found - OpenReplay will look for ffmpeg on PATH."
    }
}

$version = (Get-Item $exeTarget).VersionInfo.FileVersion
if ([string]::IsNullOrWhiteSpace($version)) { $version = '1.4.2' }
Write-Host "    installed version: $version"

# --- shortcuts --------------------------------------------------------------
$wsh = New-Object -ComObject WScript.Shell
$desktop = [Environment]::GetFolderPath('DesktopDirectory')
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'OpenReplay.lnk'
foreach ($lnk in @((Join-Path $desktop 'OpenReplay.lnk'), $startMenu)) {
    $s = $wsh.CreateShortcut($lnk)
    $s.TargetPath = $exeTarget
    $s.WorkingDirectory = $InstallDir
    $s.IconLocation = "$exeTarget,0"
    $s.Description = 'OpenReplay – Instant Replay & Clip Recorder'
    $s.Save()
}

# --- uninstaller + registry entry -------------------------------------------
$uninstallPs1 = Join-Path $InstallDir 'uninstall.ps1'
@"
`$ErrorActionPreference = 'SilentlyContinue'
Get-Process OpenReplay -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
Remove-Item '$InstallDir' -Recurse -Force
Remove-Item (Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'OpenReplay.lnk') -Force
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'OpenReplay.lnk') -Force
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenReplay' -Recurse -Force
"@ | Set-Content $uninstallPs1 -Encoding UTF8

$reg = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenReplay'
New-Item $reg -Force | Out-Null
New-ItemProperty $reg -Name DisplayName -Value 'OpenReplay' -Force | Out-Null
New-ItemProperty $reg -Name DisplayVersion -Value $version -Force | Out-Null
New-ItemProperty $reg -Name Publisher -Value 'OpenReplay' -Force | Out-Null
New-ItemProperty $reg -Name InstallLocation -Value $InstallDir -Force | Out-Null
New-ItemProperty $reg -Name DisplayIcon -Value $exeTarget -Force | Out-Null
New-ItemProperty $reg -Name UninstallString -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$uninstallPs1`"" -Force | Out-Null
New-ItemProperty $reg -Name NoModify -Value 1 -PropertyType DWord -Force | Out-Null
New-ItemProperty $reg -Name NoRepair -Value 1 -PropertyType DWord -Force | Out-Null

if ($tempDir) { Remove-Item $tempDir -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host "==> Installed: $exeTarget"
Write-Host "    Shortcuts: Desktop + Start Menu | Uninstall: Settings > Apps (OpenReplay)"

if (-not $NoLaunch) {
    Start-Process $exeTarget
    Write-Host "    launched"
}
