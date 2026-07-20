<#
.SYNOPSIS
    Runs the loop/collection benchmarks across multiple Unity versions, scripting
    backends and target platforms, then collects the per-configuration CSVs.

.DESCRIPTION
    For every (Unity version x platform x backend) combination this script:
      1. Copies the project into a clean per-version working folder (so the
         original project is never re-imported / upgraded by another editor).
      2. Builds a player in batchmode via BenchmarkBuildScript.Build for the
         platform's -buildTarget, selecting the scripting backend.
      3. Runs the benchmark and collects its CSVs:
         - Win64  : runs the built .exe headless with -benchmarkQuit and lets it
                    write straight into <persistentDataPath> (LocalLow).
         - Android: installs the .apk via adb, launches it passing the run flags
                    as intent extras, polls for an on-device completion sentinel,
                    then pulls each CSV back into the same LocalLow folder.

    BenchmarkCsvWriter names every results file
    "<base>_<platform>_<unityVersion>_<backend>.csv", so each configuration owns
    its own file and a single configuration can be re-run without disturbing the
    others. The script clears only the files matching the platform(s) it is about
    to run, then leaves every other platform's results in place. Android files,
    pulled host-side, land alongside the Windows ones under the same naming, so the
    folder ends up holding one self-describing file per configuration regardless of
    platform (separable by the Platform / Scripting Backend columns).

.NOTES
    - IL2CPP builds require the IL2CPP module + matching C++ build tools for each
      editor version; Android additionally needs the Android Build Support module
      (+ NDK/SDK/JDK) for each editor. Missing tooling makes that build fail; the
      run continues and the failure is listed in the summary (same as today).
    - Android is IL2CPP-only here (ARM64 is required for current devices/Play and
      Mono only covers ARMv7), so the per-platform descriptor narrows the backend
      axis; backends the platform does not support are listed as
      'backend-unsupported' rather than attempted.
    - Android needs an authorised device/emulator on adb. Pin a specific one with
      -AndroidSerial; confirm the package name with -AndroidPackageName if the
      derived default is wrong.
    - Edit the $Versions array (or pass -Versions) before running.
    - CoreCLR is only available from Unity $CoreClrMinVersion (default 6000.7)
      onward. Older versions in $Versions skip CoreCLR combinations as
      'coreclr-unsupported-version' instead of attempting a build that would
      just fail.
#>

[CmdletBinding()]
param(
    # Unity versions to benchmark. Each must resolve to
    # "$HubEditorRoot\<version>\Editor\Unity.exe". EDIT THIS LIST.
    [string[]] $Versions = @(
#        '6000.7.0a2'
#        '6000.3.10f1'
#         '2022.3.62f3'
#        '2022.3.62f3', '6000.7.0a2'
        '2022.3.62f3', '6000.3.10f1', '6000.7.0a2'
    ),

    [ValidateSet('Mono', 'IL2CPP', 'CoreCLR')]
#    [string[]] $Backends = @('Mono'),
#    [string[]] $Backends = @('IL2CPP'),
#    [string[]] $Backends = @('CoreCLR'),
#    [string[]] $Backends = @('Mono', 'CoreCLR'),
#    [string[]] $Backends = @('Mono', 'IL2CPP'),
    [string[]] $Backends = @('Mono', 'IL2CPP', 'CoreCLR'),

# Target platforms to build/run. Win64 runs locally; Android builds, deploys
# and pulls via adb. Each platform narrows $Backends to what it supports.
    [ValidateSet('Win64', 'Android')]
#    [string[]] $Platforms = @('Android', 'Win64'),
#    [string[]] $Platforms = @('Win64'),
    [string[]] $Platforms = @('Android'),

    # Per-Unity-version package pins, applied to each version's project copy
    # before that version's Editor is ever launched. Packages/manifest.json is a
    # plain file at that point (the copy hasn't been opened by any Editor yet), so
    # this needs no in-Editor package-resolve/domain-reload dance.
    #
    # Why this exists: Packages/manifest.json commits ONE version per package, but
    # this project is opened by three Unity versions. Unity's own resolver already
    # silently substitutes the closest compatible version when the committed pin
    # is wrong for the running Editor (e.g. opening a manifest pinned to URP 17.7.0
    # in 6000.3.10f1 auto-resolves to 17.6.0) — but "closest compatible" is a
    # moving target across Unity/URP point releases, and for
    # com.unity.render-pipelines.universal specifically it's not just a version
    # number: URP's Global Settings asset carries an internal m_AssetVersion that
    # only migrates forward, so once a newer URP release touches it, an older
    # release can't open it at build time ("is not at last version" build
    # failure). See the UniversalRenderPipelineGlobalSettings note in .gitignore
    # for the other half of that fix (the asset itself is no longer committed).
    #
    # Pinning explicitly here makes the resolved version reproducible instead of
    # relying on silent auto-downgrade, and gives each version its own known-good
    # package set. Add an entry only where a package's version needs to differ
    # from what's committed in Packages/manifest.json; a version/package not
    # listed is left exactly as committed.
    [hashtable] $PackageOverrides = @{
        '6000.3.10f1' = @{ 'com.unity.render-pipelines.universal' = '17.6.0' }
        '6000.7.0a2'  = @{ 'com.unity.render-pipelines.universal' = '17.7.0' }
    },

    # Minimum Unity version (major.minor) required to use the CoreCLR backend.
    # Versions older than this skip CoreCLR combinations as
    # 'coreclr-unsupported-version' rather than attempting a build that would fail.
    [string] $CoreClrMinVersion = '6000.7',

    [string] $HubEditorRoot = 'C:\Program Files\Unity\Hub\Editor',

    [string] $ProjectPath = $PSScriptRoot,

    # Where per-version project copies and build outputs are written.
    [string] $WorkRoot = (Join-Path $env:TEMP 'BenchmarkMatrix'),

    # Per-build / per-run timeouts (seconds).
    [int] $BuildTimeoutSec = 3600,
    [int] $RunTimeoutSec   = 1800,

    # --- Android-only options (ignored unless 'Android' is in $Platforms) --------
    # Device/emulator serial (adb -s). Defaults to the only attached device.
    [string] $AndroidSerial = '',
    # Application id used for install / launch / run-as. When empty it is taken from
    # the build log (authoritative), else the Android applicationIdentifier in
    # ProjectSettings, else com.<company>.<product>.
    [string] $AndroidPackageName = '',
    # Launcher activity (or full pkg/activity component) for `am start`. When empty
    # it is resolved from the device after install (handles UnityPlayerActivity vs
    # the GameActivity entry point Unity 6 uses by default).
    [string] $AndroidActivity = '',
    # Path to adb.exe. Defaults to adb on PATH, else the Android SDK platform-tools.
    [string] $AdbPath = ''
)

$ErrorActionPreference = 'Stop'

# Fallback if the script was run via a selection/paste rather than as a file,
# in which case $PSScriptRoot is empty.
if (-not $ProjectPath) { $ProjectPath = (Get-Location).Path }

# Per-platform build/deploy descriptor. BuildTarget is the Unity -buildTarget;
# Out is the artefact BenchmarkBuildScript writes; Backends narrows the global
# $Backends axis to what the platform actually supports. Adding iOS / Linux later
# is a new row here plus its run branch.
$PlatformSpec = @{
    'Win64'   = @{ BuildTarget = 'Win64';   Out = 'CSharpBenchmarking.exe'; Backends = @('Mono', 'IL2CPP', 'CoreCLR') }
    'Android' = @{ BuildTarget = 'Android'; Out = 'CSharpBenchmarking.apk'; Backends = @('IL2CPP') }
}

# ----------------------------------------------------------------------------
# Resolve the shared results folder (Application.persistentDataPath).
#   %USERPROFILE%\AppData\LocalLow\<companyName>\<productName>\
# Company/product are read from ProjectSettings so this stays correct if renamed.
# ----------------------------------------------------------------------------
function Get-ProjectSetting {
    param([string] $Key)
    $psAsset = Join-Path $ProjectPath 'ProjectSettings\ProjectSettings.asset'
    $line = Select-String -Path $psAsset -Pattern "^\s*${Key}:\s*(.+)$" | Select-Object -First 1
    if ($line) { return $line.Matches[0].Groups[1].Value.Trim() }
    return $null
}

# Reads the per-target Android entry from the nested applicationIdentifier map in
# ProjectSettings.asset (Get-ProjectSetting only handles flat scalars). The scan is
# bounded to the applicationIdentifier block — it stops at the next key indented at
# or below applicationIdentifier's own level — so it can't run on into an unrelated
# 'Android:' subkey (e.g. a numeric setting) further down the file. Returns $null
# when no Android-specific id is set.
function Get-AndroidPackageSetting {
    $psAsset = Join-Path $ProjectPath 'ProjectSettings\ProjectSettings.asset'
    $lines = Get-Content $psAsset
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $head = [regex]::Match($lines[$i], '^(\s*)applicationIdentifier:\s*$')
        if (-not $head.Success) { continue }

        $baseIndent = $head.Groups[1].Value.Length
        for ($j = $i + 1; $j -lt $lines.Count; $j++) {
            $indent = [regex]::Match($lines[$j], '^(\s*)\S')
            if ($indent.Success -and $indent.Groups[1].Value.Length -le $baseIndent) {
                break   # dedented to a sibling/parent key: left the block
            }
            $entry = [regex]::Match($lines[$j], '^\s*Android:\s*(.+)$')
            if ($entry.Success) { return $entry.Groups[1].Value.Trim() }
        }
        return $null
    }
    return $null
}

# Maps a Unity -buildTarget to the runtime Application.platform string the player
# reports. BenchmarkCsvWriter suffixes that platform (plus version and backend)
# onto every results file, so this lets the harness clear and collect only the
# file(s) for the platform it is actually building/running this pass.
function Get-PlatformName {
    param([string] $BuildTarget)
    switch ($BuildTarget) {
        'Win64'        { 'WindowsPlayer' }
        'Win'          { 'WindowsPlayer' }
        'Android'      { 'Android' }
        'OSXUniversal' { 'OSXPlayer' }
        'Linux64'      { 'LinuxPlayer' }
        default        { $BuildTarget }
    }
}

# Compares a Unity version string's leading major.minor against a
# major.minor threshold (both e.g. "6000.7" or "6000.7.0a2"). Used to gate
# backends that only exist from a given Unity release onward (CoreCLR).
function Test-VersionAtLeast {
    param([string] $Version, [string] $MinVersion)
    $v = [regex]::Match($Version, '^(\d+)\.(\d+)')
    $m = [regex]::Match($MinVersion, '^(\d+)\.(\d+)')
    if (-not $v.Success -or -not $m.Success) {
        throw "Cannot parse major.minor from version '$Version' or '$MinVersion'."
    }
    $vMajor, $vMinor = [int]$v.Groups[1].Value, [int]$v.Groups[2].Value
    $mMajor, $mMinor = [int]$m.Groups[1].Value, [int]$m.Groups[2].Value
    if ($vMajor -ne $mMajor) { return $vMajor -gt $mMajor }
    return $vMinor -ge $mMinor
}

# Patches Packages/manifest.json inside a per-version project copy with the pins
# from $PackageOverrides for that version, then drops packages-lock.json so Unity
# does a full re-resolve against the patched manifest on next launch rather than
# reconciling against a lock file generated for a different pin. No-op when the
# version has no override entries.
function Set-PackageOverrides {
    param([string] $ProjCopy, [hashtable] $Overrides)
    if (-not $Overrides -or $Overrides.Count -eq 0) { return }

    $manifestPath = Join-Path $ProjCopy 'Packages\manifest.json'
    $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
    foreach ($pkg in $Overrides.GetEnumerator()) {
        if ($manifest.dependencies.PSObject.Properties.Name -contains $pkg.Key) {
            $manifest.dependencies.($pkg.Key) = $pkg.Value
        }
        else {
            $manifest.dependencies | Add-Member -MemberType NoteProperty -Name $pkg.Key -Value $pkg.Value
        }
    }
    # Set-Content/Out-File -Encoding utf8 writes a BOM in Windows PowerShell 5.1
    # (there is no utf8NoBOM option before PowerShell 7), and Unity's JSON parser
    # rejects a BOM-prefixed manifest.json ("is not valid JSON ... Char: 65279").
    # Write via .NET directly with a BOM-less UTF8Encoding to match the original
    # file's encoding.
    $json = $manifest | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText($manifestPath, $json, (New-Object System.Text.UTF8Encoding($false)))

    $lockPath = Join-Path $ProjCopy 'Packages\packages-lock.json'
    Remove-Item $lockPath -Force -ErrorAction SilentlyContinue

    $pinsDesc = ($Overrides.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ', '
    Write-Host "  Pinned packages: $pinsDesc"
}

# Resolves adb.exe: explicit -AdbPath, then PATH, then the Android SDK
# platform-tools under the usual SDK roots. Returns $null when not found.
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
    return $null
}

$companyName = Get-ProjectSetting 'companyName'
$productName = Get-ProjectSetting 'productName'
if (-not $companyName) { $companyName = 'DefaultCompany' }
if (-not $productName) { $productName = 'CSharpBenchmarking' }

$lowLow  = Join-Path $env:USERPROFILE 'AppData\LocalLow'
$dataDir = Join-Path $lowLow (Join-Path $companyName $productName)

# Every benchmark writes one CSV per (platform x Unity version x backend), named
# "<benchmark>_<platform>_<version>_<backend>.csv" by BenchmarkCsvWriter. The
# harness matches result files by that naming convention — the platform token in
# the name desktop-side, any ".csv" in the app's files dir device-side — rather
# than a hard-coded list of benchmarks, so adding a benchmark needs no edit here.

# Glob (file pattern) for every results CSV on platform $platformName, across all
# benchmarks, versions and backends: "*_<platform>_*.csv".
function Get-CsvGlob {
    param([string] $PlatformName)
    return "*_${PlatformName}_*.csv"
}

# Resolves the Android application id for a built apk. Preference order: explicit
# -AndroidPackageName, then the id Unity logged at build time (authoritative), then
# an Android-specific ProjectSettings id, then a com.<company>.<product> derivation.
function Resolve-AndroidPackage {
    param([string] $BuildLog)
    if ($AndroidPackageName) { return $AndroidPackageName }
    if ($BuildLog -and (Test-Path $BuildLog)) {
        $m = Select-String -Path $BuildLog -Pattern 'ApplicationIdentifier:\s*(\S+)' | Select-Object -Last 1
        if ($m) { return $m.Matches[0].Groups[1].Value.Trim() }
    }
    $fromSettings = Get-AndroidPackageSetting
    if ($fromSettings) { return $fromSettings }
    $sanitizedProduct = ($productName -replace '[^A-Za-z0-9_]', '')
    return "com.$companyName.$sanitizedProduct"
}

$logRoot    = Join-Path $WorkRoot 'logs'
$buildRoot  = Join-Path $WorkRoot 'builds'
$srcRoot    = Join-Path $WorkRoot 'src'
New-Item -ItemType Directory -Force -Path $logRoot, $buildRoot, $srcRoot | Out-Null

Write-Host "Project        : $ProjectPath"
Write-Host "Company/Product: $companyName / $productName"
Write-Host "Results folder : $dataDir"
Write-Host "Work folder    : $WorkRoot"
Write-Host "Versions       : $($Versions -join ', ')"
Write-Host "Backends       : $($Backends -join ', ')"
Write-Host "CoreCLR min ver: $CoreClrMinVersion"
Write-Host "Platforms      : $($Platforms -join ', ')"
if ($Platforms -contains 'Android') {
    Write-Host ("Android        : pkg={0} activity={1} serial={2}" -f `
        $(if ($AndroidPackageName) { $AndroidPackageName } else { '(from build log)' }), `
        $(if ($AndroidActivity) { $AndroidActivity } else { '(resolve on device)' }), `
        $(if ($AndroidSerial) { $AndroidSerial } else { '(auto)' }))
}
Write-Host ''

# Delete stale results for THE REQUESTED PLATFORM(S) only so their combined set of
# per-configuration CSVs contains just this run; other platforms' files are left in
# place. The players truncate-on-first-write per file by default, so a re-run of a
# given configuration overwrites its own file — clearing here removes files for
# configurations that are NOT part of this run (e.g. a backend dropped from the
# list) so the folder reflects the current matrix.
foreach ($plat in $Platforms) {
    $pn = Get-PlatformName $PlatformSpec[$plat].BuildTarget
    Get-ChildItem -Path $dataDir -Filter (Get-CsvGlob $pn) -ErrorAction SilentlyContinue | ForEach-Object {
        Remove-Item -Path $_.FullName -Force
        Write-Host "Deleted existing CSV -> $($_.FullName)"
    }
}

$results = New-Object System.Collections.Generic.List[object]

function Invoke-Process {
    param(
        [string]   $FilePath,
        [string[]] $Arguments,
        [int]      $TimeoutSec,
        [string]   $Label
    )
    $p = Start-Process -FilePath $FilePath -ArgumentList $Arguments -PassThru -NoNewWindow
    # Touch .Handle so the Process object can read .ExitCode after the process
    # exits; without this, Start-Process -PassThru returns a null ExitCode.
    $null = $p.Handle
    if (-not $p.WaitForExit($TimeoutSec * 1000)) {
        try { $p.Kill() } catch { }
        Write-Warning "$Label timed out after ${TimeoutSec}s -killed."
        return 124
    }
    return $p.ExitCode
}

# Runs adb capturing stdout+stderr and the exit code. Returns
# [pscustomobject]@{ ExitCode; Output }. Used for control commands (state/install/
# launch/ls); the CSV pull uses Invoke-AdbToFile to keep bytes intact.
function Invoke-Adb {
    param([string[]] $AdbArgs, [int] $TimeoutSec = 120)
    $outFile = Join-Path $env:TEMP ("adb-" + [guid]::NewGuid().ToString('N') + ".out")
    $errFile = "$outFile.err"
    try {
        $p = Start-Process -FilePath $Adb -ArgumentList $AdbArgs -NoNewWindow -PassThru `
            -RedirectStandardOutput $outFile -RedirectStandardError $errFile
        $null = $p.Handle
        if (-not $p.WaitForExit($TimeoutSec * 1000)) {
            try { $p.Kill() } catch { }
            return [pscustomobject]@{ ExitCode = 124; Output = '(adb timed out)' }
        }
        $stdout = (Get-Content $outFile -Raw -ErrorAction SilentlyContinue)
        $stderr = (Get-Content $errFile -Raw -ErrorAction SilentlyContinue)
        return [pscustomobject]@{ ExitCode = $p.ExitCode; Output = (($stdout, $stderr) -join "`n").Trim() }
    }
    finally {
        Remove-Item $outFile, $errFile -Force -ErrorAction SilentlyContinue
    }
}

# Runs adb with stdout redirected straight to $Dest (raw, no PowerShell text
# re-encoding) — used for `exec-out run-as ... cat`. Returns the exit code.
function Invoke-AdbToFile {
    param([string[]] $AdbArgs, [string] $Dest, [int] $TimeoutSec = 120)
    $errFile = "$Dest.adberr"
    try {
        $p = Start-Process -FilePath $Adb -ArgumentList $AdbArgs -NoNewWindow -PassThru `
            -RedirectStandardOutput $Dest -RedirectStandardError $errFile
        $null = $p.Handle
        if (-not $p.WaitForExit($TimeoutSec * 1000)) {
            try { $p.Kill() } catch { }
            return 124
        }
        return $p.ExitCode
    }
    finally {
        Remove-Item $errFile -Force -ErrorAction SilentlyContinue
    }
}

# Lists the app's persistentDataPath, returning @{ Mode; Names }. Tries internal
# storage first (run-as; the default Android Write Permission), then the external
# app dir, so it works whichever the project is configured for. Mode is
# 'run-as' | 'external' | 'none' and tells Copy-AndroidFile how to read the files.
function Get-AndroidFiles {
    param([string[]] $Sargs, [string] $Pkg)
    $ra = Invoke-Adb ($Sargs + @('shell', 'run-as', $Pkg, 'ls', 'files/'))
    if ($ra.ExitCode -eq 0) {
        $names = $ra.Output -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_ }
        if ($names) { return @{ Mode = 'run-as'; Names = $names } }
    }
    $ext = "/sdcard/Android/data/$Pkg/files"
    $ex = Invoke-Adb ($Sargs + @('shell', 'ls', $ext))
    if ($ex.ExitCode -eq 0 -and $ex.Output -notmatch 'No such file|Permission denied|Not a directory') {
        $names = $ex.Output -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_ }
        return @{ Mode = 'external'; Names = $names }
    }
    return @{ Mode = 'none'; Names = @() }
}

# Reads one file out of the app's files dir into $Dest, via run-as (internal) or a
# plain cat (external). exec-out keeps the bytes intact.
function Copy-AndroidFile {
    param([string[]] $Sargs, [string] $Pkg, [string] $Mode, [string] $Name, [string] $Dest)
    if ($Mode -eq 'external') {
        return Invoke-AdbToFile ($Sargs + @('exec-out', 'cat', "/sdcard/Android/data/$Pkg/files/$Name")) -Dest $Dest
    }
    return Invoke-AdbToFile ($Sargs + @('exec-out', 'run-as', $Pkg, 'cat', "files/$Name")) -Dest $Dest
}

# Dumps the on-device file listings (both locations) and recent logcat to $RunLog so
# a failed run can be diagnosed without re-running. logcat shows BenchmarkCsvWriter's
# "Wrote/Appended: <path>" lines and any crash/AOT error.
function Save-AndroidDiagnostics {
    param([string[]] $Sargs, [string] $Pkg, [string] $RunLog)
    $internal = Invoke-Adb ($Sargs + @('shell', 'run-as', $Pkg, 'ls', '-la', 'files/'))
    $external = Invoke-Adb ($Sargs + @('shell', 'ls', '-la', "/sdcard/Android/data/$Pkg/files"))
    $log      = Invoke-Adb ($Sargs + @('logcat', '-d', '-t', '600'))
    @(
        "==== run-as ls -la files/ (exit $($internal.ExitCode)) ===="
        $internal.Output
        ''
        "==== ls -la /sdcard/Android/data/$Pkg/files (exit $($external.ExitCode)) ===="
        $external.Output
        ''
        '==== logcat (last 600 lines) ===='
        $log.Output
    ) -join "`n" | Set-Content -Path $RunLog -Encoding utf8
    Write-Warning "  Wrote device diagnostics -> $RunLog"
}

# Installs, launches, waits for and pulls the results of one Android configuration.
# Returns a status string for the summary ('ok' or the failed stage).
function Invoke-AndroidRun {
    param([string] $ApkPath, [string] $PackageName, [string] $RunLog)

    $sargs = if ($AndroidSerial) { @('-s', $AndroidSerial) } else { @() }

    # Give a booting emulator / freshly-attached device a bounded chance to come
    # online before the state check, rather than skipping one that's seconds from
    # ready. On timeout (124) the get-state below still yields the correct skip
    # status, so no extra handling is needed here.
    Invoke-Adb ($sargs + @('wait-for-device')) -TimeoutSec 60 | Out-Null

    # Pre-flight: a present, authorised device/emulator (analogous to "editor for
    # this version is installed" on the build side). Branch the failure modes so
    # the summary is actionable rather than a blanket 'device-offline' — in
    # particular 'more than one device' (pass -AndroidSerial) and 'unauthorized'
    # (accept the RSA prompt on the device) are user-fixable. The 'device' match
    # is anchored to a word boundary so an error string like "no devices" can't be
    # misread as a ready state.
    $state = Invoke-Adb ($sargs + @('get-state'))
    if ($state.ExitCode -ne 0 -or $state.Output -notmatch '(^|\s)device(\s|$)') {
        $o = $state.Output
        $status =
            if     ($o -match 'more than one') { 'device-ambiguous' }
            elseif ($o -match 'unauthorized')  { 'device-unauthorized' }
            elseif ($o -match 'offline')       { 'device-offline' }
            else                               { 'device-absent' }
        Write-Warning "Android device not ready ($status; get-state: '$o'). Skipping."
        return $status
    }

    Write-Host "  Installing apk (package $PackageName) ..."
    $install = Invoke-Adb ($sargs + @('install', '-r', '-d', $ApkPath)) -TimeoutSec $BuildTimeoutSec
    if ($install.ExitCode -ne 0 -or $install.Output -notmatch 'Success') {
        Write-Warning "adb install failed: $($install.Output)"
        return 'install-failed'
    }

    # Resolve the component to launch. An explicit -AndroidActivity wins (a bare
    # class name is qualified with the package); otherwise ask the device for the
    # package's launcher activity, which is robust to the UnityPlayerActivity vs
    # UnityPlayerGameActivity (Unity 6 default) difference. Fall back to the classic
    # activity if resolution is unavailable.
    if ($AndroidActivity) {
        $component = if ($AndroidActivity -match '/') { $AndroidActivity } else { "$PackageName/$AndroidActivity" }
    }
    else {
        $component = $null
        $resolve = Invoke-Adb ($sargs + @('shell', 'cmd', 'package', 'resolve-activity', '--brief', $PackageName))
        if ($resolve.ExitCode -eq 0) {
            $line = $resolve.Output -split '\r?\n' | Where-Object { $_ -match '/' } | Select-Object -Last 1
            if ($line) { $component = $line.Trim() }
        }
        if (-not $component) { $component = "$PackageName/com.unity3d.player.UnityPlayerActivity" }
    }

    # Clear any previous results + sentinel so the poll can't be satisfied by a stale
    # flag and the pull can't grab old data. Listed-then-removed because run-as has no
    # shell glob; matches both result CSVs and the completion sentinel.
    $existing = Get-AndroidFiles -Sargs $sargs -Pkg $PackageName
    foreach ($f in ($existing.Names | Where-Object { $_ -match '^benchmark_done_.*\.flag$' -or $_ -match '\.csv$' })) {
        if ($existing.Mode -eq 'external') {
            Invoke-Adb ($sargs + @('shell', 'rm', '-f', "/sdcard/Android/data/$PackageName/files/$f")) | Out-Null
        }
        else {
            Invoke-Adb ($sargs + @('shell', 'run-as', $PackageName, 'rm', '-f', "files/$f")) | Out-Null
        }
    }

    Write-Host "  Launching benchmark ($component) ..."
    $launch = Invoke-Adb ($sargs + @(
        'shell', 'am', 'start', '-W',
        '-n', $component,
        '--ez', 'benchmarkQuit', 'true',
        '--ez', 'benchmarkAppend', 'true'))
    if ($launch.ExitCode -ne 0 -or $launch.Output -match 'Error:') {
        Write-Warning "am start failed: $($launch.Output)"
        return 'launch-failed'
    }

    # Poll for the completion sentinel (the device has no "process exited 0"),
    # bounded by the run timeout. Also watch the app process: if it disappears
    # without leaving a sentinel it crashed or was killed (e.g. low memory / ANR),
    # which is reported at once instead of waiting out the whole timeout. The
    # sentinel is matched by glob so a slightly different on-device version string
    # never causes a false timeout.
    $deadline = (Get-Date).AddSeconds($RunTimeoutSec)
    $files    = @{ Mode = 'none'; Names = @() }
    $done     = $false
    $crashed  = $false
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5

        $files = Get-AndroidFiles -Sargs $sargs -Pkg $PackageName
        if ($files.Names | Where-Object { $_ -match '^benchmark_done_.*\.flag$' }) {
            $done = $true
            break
        }

        $procPid = Invoke-Adb ($sargs + @('shell', 'pidof', $PackageName))
        if (-not $procPid.Output.Trim()) {
            # Process gone — give the sentinel a moment to flush, then decide.
            Start-Sleep -Seconds 3
            $files = Get-AndroidFiles -Sargs $sargs -Pkg $PackageName
            if ($files.Names | Where-Object { $_ -match '^benchmark_done_.*\.flag$' }) { $done = $true }
            else { $crashed = $true }
            break
        }
    }

    if (-not $done) {
        Save-AndroidDiagnostics -Sargs $sargs -Pkg $PackageName -RunLog $RunLog
        if ($crashed) {
            Write-Warning "App exited before writing the completion sentinel (crash / killed). See $RunLog."
            return 'run-crashed'
        }
        Write-Warning "Completion sentinel not seen within ${RunTimeoutSec}s. See $RunLog."
        return 'run-timeout'
    }

    # Pull every results CSV in the app's files dir (names already carry the
    # platform/version/backend suffix), reading through whichever access mode the
    # poll found them in. Plain `adb pull` of Android/data is blocked on Android 11+,
    # so internal reads go via run-as (the development build is debuggable). Files
    # land in $dataDir under the same per-configuration names the desktop runs use.
    $csvOnDevice = $files.Names | Where-Object { $_ -match '\.csv$' }
    $pulledAny = $false
    foreach ($name in $csvOnDevice) {
        $dest = Join-Path $dataDir $name
        $code = Copy-AndroidFile -Sargs $sargs -Pkg $PackageName -Mode $files.Mode -Name $name -Dest $dest
        if ($code -eq 0 -and (Test-Path $dest) -and (Get-Item $dest).Length -gt 0) {
            $pulledAny = $true
            Write-Host "  Pulled -> $dest"
        }
        else {
            # `cat` of a missing file leaves an empty/garbage file behind; drop it.
            Remove-Item $dest -Force -ErrorAction SilentlyContinue
            Write-Warning "  Could not pull '$name' from device."
        }
    }
    if (-not $pulledAny) {
        Save-AndroidDiagnostics -Sargs $sargs -Pkg $PackageName -RunLog $RunLog
        Write-Warning "Sentinel present but no CSV could be pulled. See $RunLog."
        return 'pull-failed'
    }
    return 'ok'
}

# ----------------------------------------------------------------------------
# Android prerequisites (only when Android is requested). Placed here, after the
# adb helpers are defined, so the server pre-warm below can use Invoke-Adb.
# ----------------------------------------------------------------------------
$Adb = $null
if ($Platforms -contains 'Android') {
    $Adb = Resolve-Adb $AdbPath
    if (-not $Adb) {
        Write-Warning "adb not found (set -AdbPath or ANDROID_HOME). Android combinations will be skipped."
    }
    else {
        # Cold-start the daemon now (Resolve-Adb only proves adb.exe exists, not
        # that the server is up). Doing it here keeps the start banner / any
        # server-version restart out of the first per-run get-state's parsed
        # output and timeout budget. A server that cannot come up disables Android
        # via the existing -not $Adb -> 'adb-missing' path below.
        $start = Invoke-Adb @('start-server')
        if ($start.ExitCode -ne 0) {
            Write-Warning "adb start-server failed ($($start.Output)). Android combinations will be skipped."
            $Adb = $null
        }
    }
}

# ----------------------------------------------------------------------------
# Matrix: version -> platform -> backend
# ----------------------------------------------------------------------------
foreach ($version in $Versions) {
    $unityExe = Join-Path $HubEditorRoot (Join-Path $version 'Editor\Unity.exe')
    if (-not (Test-Path $unityExe)) {
        Write-Warning "Unity $version not found at $unityExe -skipping."
        foreach ($plat in $Platforms) {
            foreach ($b in $Backends) {
                $results.Add([pscustomobject]@{ Version = $version; Platform = $plat; Backend = $b; Status = 'editor-missing' })
            }
        }
        continue
    }

    # Clean per-version copy of the project (skip caches & VS/Rider artefacts).
    $projCopy = Join-Path $srcRoot $version
    Write-Host "[$version] Copying project -> $projCopy"
    if (Test-Path $projCopy) { Remove-Item -Recurse -Force $projCopy }
    New-Item -ItemType Directory -Force -Path $projCopy | Out-Null
    $robocopyLog = Join-Path $logRoot "copy-$version.log"
    # UniversalRenderPipelineGlobalSettings.asset(.meta) is excluded here, not just
    # gitignored: robocopy mirrors whatever is physically on disk in $ProjectPath
    # regardless of git-tracking state, and the asset reappears on disk any time
    # any Editor (of any version) opens the main project directly — a newer
    # Editor's copy would otherwise get carried into an older version's build
    # folder and reproduce the "is not at last version" failure this exclusion
    # exists to avoid (see the longer explanation in .gitignore).
    robocopy $ProjectPath $projCopy /E `
        /XD Library Temp obj Builds Logs .git .idea .vs `
        /XF *.csproj *.sln *.user UniversalRenderPipelineGlobalSettings.asset UniversalRenderPipelineGlobalSettings.asset.meta `
        /NFL /NDL /NJH /NJS /NP /R:1 /W:1 /LOG:$robocopyLog | Out-Null
    if ($LASTEXITCODE -ge 8) {
        Write-Warning "[$version] robocopy failed (code $LASTEXITCODE) -see $robocopyLog. Skipping."
        foreach ($plat in $Platforms) {
            foreach ($b in $Backends) {
                $results.Add([pscustomobject]@{ Version = $version; Platform = $plat; Backend = $b; Status = 'copy-failed' })
            }
        }
        continue
    }

    Set-PackageOverrides -ProjCopy $projCopy -Overrides $PackageOverrides[$version]

    foreach ($plat in $Platforms) {
        $spec = $PlatformSpec[$plat]

        foreach ($backend in $Backends) {
            # Skip backends the platform does not support rather than building an
            # invalid combination (e.g. Mono on Android).
            if ($spec.Backends -notcontains $backend) {
                $results.Add([pscustomobject]@{ Version = $version; Platform = $plat; Backend = $backend; Status = 'backend-unsupported' })
                continue
            }

            # CoreCLR is only available from $CoreClrMinVersion onward; older editors
            # would just fail the build, so skip and report instead of attempting it.
            if ($backend -eq 'CoreCLR' -and -not (Test-VersionAtLeast -Version $version -MinVersion $CoreClrMinVersion)) {
                $results.Add([pscustomobject]@{ Version = $version; Platform = $plat; Backend = $backend; Status = 'coreclr-unsupported-version' })
                continue
            }

            # Android with no usable adb cannot be deployed/run.
            if ($plat -eq 'Android' -and -not $Adb) {
                $results.Add([pscustomobject]@{ Version = $version; Platform = $plat; Backend = $backend; Status = 'adb-missing' })
                continue
            }

            $tag      = "$version-$plat-$backend"
            $buildDir = Join-Path $buildRoot $tag
            $outPath  = Join-Path $buildDir $spec.Out
            $buildLog = Join-Path $logRoot "build-$tag.log"
            $runLog   = Join-Path $logRoot "run-$tag.log"

            if (Test-Path $buildDir) { Remove-Item -Recurse -Force $buildDir }
            New-Item -ItemType Directory -Force -Path $buildDir | Out-Null

            Write-Host "[$tag] Building -> $buildDir"
            $buildArgs = @(
                '-batchmode', '-quit', '-nographics',
                '-projectPath', $projCopy,
                '-buildTarget', $spec.BuildTarget,
                '-executeMethod', 'BenchmarkBuildScript.Build',
                '-backend', $backend,
                '-out', $outPath,
                '-logFile', $buildLog
            )
            # Android players are launched by adb (no command line); a development
            # build makes the package debuggable so the CSV can be pulled via run-as.
            if ($plat -eq 'Android') { $buildArgs += '-development' }

            $code = Invoke-Process -FilePath $unityExe -Arguments $buildArgs -TimeoutSec $BuildTimeoutSec -Label "$tag build"
            if ($code -ne 0 -or -not (Test-Path $outPath)) {
                Write-Warning "[$tag] Build failed (exit $code) -see $buildLog."
                $results.Add([pscustomobject]@{ Version = $version; Platform = $plat; Backend = $backend; Status = "build-failed($code)" })
                continue
            }

            if ($plat -eq 'Android') {
                Write-Host "[$tag] Deploying & running on device..."
                $pkg = Resolve-AndroidPackage -BuildLog $buildLog
                $status = Invoke-AndroidRun -ApkPath $outPath -PackageName $pkg -RunLog $runLog
                $results.Add([pscustomobject]@{ Version = $version; Platform = $plat; Backend = $backend; Status = $status })
            }
            else {
                Write-Host "[$tag] Running benchmark..."
                $runArgs = @('-batchmode', '-nographics', '-benchmarkQuit', '-benchmarkAppend', '-logFile', $runLog)
                $code = Invoke-Process -FilePath $outPath -Arguments $runArgs -TimeoutSec $RunTimeoutSec -Label "$tag run"
                if ($code -ne 0) {
                    Write-Warning "[$tag] Player exited $code -see $runLog."
                    $results.Add([pscustomobject]@{ Version = $version; Platform = $plat; Backend = $backend; Status = "run-failed($code)" })
                    continue
                }
                $results.Add([pscustomobject]@{ Version = $version; Platform = $plat; Backend = $backend; Status = 'ok' })
            }
        }
    }
}

# ----------------------------------------------------------------------------
# Collect & summarise
# ----------------------------------------------------------------------------
Write-Host ''
Write-Host '================ Matrix summary ================'
$results | Format-Table -AutoSize | Out-String | Write-Host

$produced = $false
foreach ($plat in $Platforms) {
    $pn = Get-PlatformName $PlatformSpec[$plat].BuildTarget
    Get-ChildItem -Path $dataDir -Filter (Get-CsvGlob $pn) -ErrorAction SilentlyContinue | ForEach-Object {
        $rowCount = (Import-Csv $_.FullName | Measure-Object).Count
        Write-Host "Results CSV ($rowCount data rows) -> $($_.FullName)"
        $produced = $true
    }
}

if ($produced) {
    Start-Process explorer.exe $dataDir
}
else {
    Write-Warning "No CSV was produced in $dataDir -every combination failed. Check the logs in $logRoot."
}
