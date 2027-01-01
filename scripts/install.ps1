<#
.SYNOPSIS
  Installs (or updates/repairs) OpenReplay per-user:
    %LOCALAPPDATA%\Programs\OpenReplay (+ Desktop/Start-Menu shortcuts, uninstall entry)
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\install.ps1
  powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -FromZip .\publish\OpenReplay-v1.6.1-win-x64.zip
#>
param(
    [string]$FromZip = "",
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\OpenReplay'),
    [string]$Sha256 = "",
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

# --- resolve source folder -------------------------------------------------
$srcDir = $null
$tempDir = $null
if (-not [string]::IsNullOrWhiteSpace($FromZip)) {
    if (-not (Test-Path $FromZip)) { throw "Zip not found: $FromZip" }
    if (-not [string]::IsNullOrWhiteSpace($Sha256)) {
        $actual = (Get-FileHash -Algorithm SHA256 $FromZip).Hash.ToLowerInvariant()
        $expected = $Sha256.Trim().ToLowerInvariant()
        if ($actual -ne $expected) { throw "SHA-256 mismatch for $FromZip. Expected $expected, got $actual" }
        Write-Host "    SHA-256 verified"
    }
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

# Register bundled Inter font per-user (Medal's UI typeface; app falls back to Segoe UI without it)
$bundledFont = Join-Path $InstallDir 'Fonts\InterVariable.ttf'
if (Test-Path $bundledFont) {
    try {
        $userFonts = Join-Path $env:LOCALAPPDATA 'Microsoft\Windows\Fonts'
        New-Item -ItemType Directory -Force $userFonts | Out-Null
        Copy-Item $bundledFont (Join-Path $userFonts 'InterVariable.ttf') -Force
        $reg = 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Fonts'
        New-ItemProperty $reg -Name 'Inter Variable (TrueType)' -Value 'InterVariable.ttf' -Force | Out-Null
        try {
            Add-Type -TypeDefinition '[DllImport("gdi32.dll", CharSet=CharSet.Unicode)] public static extern int AddFontResourceEx(string path, uint flags, IntPtr res);' -Name FontReg -Namespace Win32 -ErrorAction SilentlyContinue
            [Win32.FontReg]::AddFontResourceEx((Join-Path $userFonts 'InterVariable.ttf'), 0, [IntPtr]::Zero) | Out-Null
        } catch {}
        Write-Host "    registered Inter font (per-user)"
    } catch { Write-Warning "Font registration failed: $($_.Exception.Message)" }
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
# A killed app instance can orphan its bundled ffmpeg, which locks files in the install dir.
Get-Process ffmpeg -ErrorAction SilentlyContinue | Where-Object { `$_.Path -and `$_.Path.StartsWith('$InstallDir', [System.StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force
Start-Sleep -Milliseconds 600
for (`$i = 0; `$i -lt 4; `$i++) {
    Remove-Item '$InstallDir' -Recurse -Force
    if (-not (Test-Path '$InstallDir')) { break }
    Start-Sleep -Milliseconds 500
}
Remove-Item (Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'OpenReplay.lnk') -Force
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'OpenReplay.lnk') -Force
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenReplay' -Recurse -Force
# Remove the per-user Inter font registration created by install.ps1.
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Fonts' -Name 'Inter Variable (TrueType)' -Force
Remove-Item (Join-Path `$env:LOCALAPPDATA 'Microsoft\Windows\Fonts\InterVariable.ttf') -Force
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
