<#
.SYNOPSIS
    Pulls the benchmark result CSVs off a connected Android device into the shared
    LocalLow results folder (the same place the desktop / matrix runs write to).

.DESCRIPTION
    Development builds keep their CSVs in the app's private files/ dir, so the
    files are read via `run-as` (with an external-storage fallback) and streamed
    out with `exec-out cat` -- plain `adb pull` of app-private / Android/data
    storage is blocked on Android 11+. Output is redirected straight to disk to
    avoid any PowerShell text re-encoding, keeping the bytes intact.

    Package id and destination default to the values derived from ProjectSettings
    (so they match the matrix run), and can be overridden by parameter.
#>

[CmdletBinding()]
param(
    # Application id. Defaults to com.<company>.<product> from ProjectSettings.
    [string] $AndroidPackageName = '',
    # Device/emulator serial (adb -s). Required only when several are attached.
    [string] $AndroidSerial = '',
    # Path to adb.exe. Defaults to adb on PATH, else the Android SDK platform-tools.
    [string] $AdbPath = '',
    # Where to write the pulled CSVs. Defaults to the LocalLow results folder.
    [string] $DestDir = '',
    [string] $ProjectPath = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'
if (-not $ProjectPath) { $ProjectPath = (Get-Location).Path }

# Reads a flat scalar out of ProjectSettings.asset (company/product names).
function Get-ProjectSetting {
    param([string] $Key)
    $psAsset = Join-Path $ProjectPath 'ProjectSettings\ProjectSettings.asset'
    $line = Select-String -Path $psAsset -Pattern "^\s*${Key}:\s*(.+)$" | Select-Object -First 1
    if ($line) { return $line.Matches[0].Groups[1].Value.Trim() }
    return $null
}

# Resolves adb.exe: explicit -AdbPath, then PATH, then the Android SDK platform-tools.
function Resolve-Adb {
    param([string] $Explicit)
    if ($Explicit) {
        if (Test-Path $Explicit) { return $Explicit }
        throw "adb not found at -AdbPath '$Explicit'."
    }
    $cmd = Get-Command adb -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($root in @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT, (Join-Path $env:LOCALAPPDATA 'Android\Sdk'))) {
        if ($root) {
            $cand = Join-Path $root 'platform-tools\adb.exe'
            if (Test-Path $cand) { return $cand }
        }
    }
    throw "adb not found (set -AdbPath or ANDROID_HOME)."
}

$Adb   = Resolve-Adb $AdbPath
$sargs = if ($AndroidSerial) { @('-s', $AndroidSerial) } else { @() }

# Runs adb capturing combined stdout+stderr and the exit code (control commands).
function Invoke-AdbText {
    param([string[]] $AdbArgs)
    $out = & $Adb @AdbArgs 2>&1
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = (($out | Out-String).Trim()) }
}

# Streams one device file straight into $Dest (raw bytes, no PS re-encoding).
function Copy-DeviceFile {
    param([string[]] $AdbArgs, [string] $Dest)
    $errFile = "$Dest.adberr"
    try {
        $p = Start-Process -FilePath $Adb -ArgumentList $AdbArgs -NoNewWindow -PassThru `
            -RedirectStandardOutput $Dest -RedirectStandardError $errFile
        $null = $p.Handle
        $p.WaitForExit()
        return $p.ExitCode
    }
    finally {
        Remove-Item $errFile -Force -ErrorAction SilentlyContinue
    }
}

# Company/product drive both the default package id and the LocalLow path.
$companyName = Get-ProjectSetting 'companyName'; if (-not $companyName) { $companyName = 'DefaultCompany' }
$productName = Get-ProjectSetting 'productName'; if (-not $productName) { $productName = 'CSharpBenchmarking' }

if (-not $AndroidPackageName) {
    $AndroidPackageName = "com.$companyName." + ($productName -replace '[^A-Za-z0-9_]', '')
}
if (-not $DestDir) {
    $DestDir = Join-Path $env:USERPROFILE (Join-Path 'AppData\LocalLow' (Join-Path $companyName $productName))
}
New-Item -ItemType Directory -Force -Path $DestDir | Out-Null

# A present, authorised device/emulator.
$state = Invoke-AdbText ($sargs + @('get-state'))
if ($state.ExitCode -ne 0 -or $state.Output -notmatch '(^|\s)device(\s|$)') {
    throw "Android device not ready (get-state: '$($state.Output)'). Pass -AndroidSerial if several are attached."
}

# Locate the CSVs: internal (run-as, default Write Permission) first, then the
# external app dir, so it works whichever the project is configured for.
$mode = 'run-as'
$ls = Invoke-AdbText ($sargs + @('shell', 'run-as', $AndroidPackageName, 'ls', 'files/'))
if ($ls.ExitCode -ne 0) {
    $mode = 'external'
    $ls = Invoke-AdbText ($sargs + @('shell', 'ls', "/sdcard/Android/data/$AndroidPackageName/files"))
    if ($ls.ExitCode -ne 0) {
        throw "Could not list the app's files dir for $AndroidPackageName (run-as and external both failed): $($ls.Output)"
    }
}

$csvNames = $ls.Output -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '\.csv$' }
if (-not $csvNames) {
    Write-Warning "No CSVs found on device for $AndroidPackageName."
    return
}

Write-Host "Package : $AndroidPackageName ($mode)"
Write-Host "Dest    : $DestDir"

$pulled = 0
foreach ($name in $csvNames) {
    $dest = Join-Path $DestDir $name
    $catArgs = if ($mode -eq 'external') {
        $sargs + @('exec-out', 'cat', "/sdcard/Android/data/$AndroidPackageName/files/$name")
    }
    else {
        $sargs + @('exec-out', 'run-as', $AndroidPackageName, 'cat', "files/$name")
    }
    $code = Copy-DeviceFile -AdbArgs $catArgs -Dest $dest
    if ($code -eq 0 -and (Test-Path $dest) -and (Get-Item $dest).Length -gt 0) {
        $pulled++
        Write-Host "  Pulled -> $dest"
    }
    else {
        # `cat` of a missing file leaves an empty/garbage file behind; drop it.
        Remove-Item $dest -Force -ErrorAction SilentlyContinue
        Write-Warning "  Could not pull '$name'."
    }
}

Write-Host "Done. $pulled of $($csvNames.Count) CSV(s) pulled to $DestDir."
