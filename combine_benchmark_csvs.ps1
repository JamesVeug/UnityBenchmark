<#
.SYNOPSIS
    Combines the per-configuration benchmark result CSVs into one CSV per
    benchmark, ready to import into Google Sheets.

.DESCRIPTION
    BenchmarkCsvWriter names every results file
    "<base>_<platform>_<unityVersion>_<backend>.csv" (e.g.
    "LoopHashSetBenchmarks_WindowsPlayer_2022.3.62f3_IL2CPP.csv",
    "LoopHashSetBenchmarks_Android_6000.6.0a6_Mono.csv"), so each (platform x
    Unity version x backend) configuration owns its own file.

    This script groups those files by their base name (the part before the first
    underscore) and concatenates every file in a group into a single
    "<base>_combined.csv": the header row is taken once from the first file and
    every file's data rows are appended after it. The files are self-describing
    (Platform / Unity Version / Scripting Backend columns), so a combined file
    stays unambiguous.

    By default it reads from and writes into the shared results folder
    (Application.persistentDataPath):
        %USERPROFILE%\AppData\LocalLow\<companyName>\<productName>\
    Company / product are read from ProjectSettings so this stays correct if the
    project is renamed. Combined files are written into a "combined" subfolder so
    they are never picked up as inputs on a later run.

.NOTES
    Pure file concatenation - no rows are reordered, requoted or dropped, so the
    output matches what BenchmarkCsvWriter produced. If two files in the same
    group have different header rows the group is still combined but a warning is
    printed (column layout is expected to be stable per benchmark).
#>

[CmdletBinding()]
param(
    # Project root, used to read companyName / productName from ProjectSettings.
    # Defaults to the folder this script lives in (resolved below).
    [string] $ProjectPath = '',

    # Folder holding the per-configuration result CSVs. Defaults to the resolved
    # LocalLow persistentDataPath below.
    [string] $SourceDir = '',

    # Where the combined CSVs are written. Defaults to "<SourceDir>\combined".
    [string] $OutputDir = ''
)

$ErrorActionPreference = 'Stop'

# Resolve the project root. $PSScriptRoot is empty in some hosts (e.g. older
# PowerShell, or when not run via -File), so fall back to the invocation path and
# finally the current directory.
if (-not $ProjectPath) {
    if ($PSScriptRoot)        { $ProjectPath = $PSScriptRoot }
    elseif ($PSCommandPath)   { $ProjectPath = Split-Path -Parent $PSCommandPath }
    elseif ($MyInvocation.MyCommand.Path) { $ProjectPath = Split-Path -Parent $MyInvocation.MyCommand.Path }
    else                      { $ProjectPath = (Get-Location).Path }
}

# Reads a flat scalar setting from ProjectSettings.asset (same approach as
# run_benchmark_matrix.ps1) so the LocalLow path stays correct after a rename.
function Get-ProjectSetting {
    param([string] $Key)
    $psAsset = Join-Path $ProjectPath 'ProjectSettings\ProjectSettings.asset'
    if (-not (Test-Path $psAsset)) { return $null }
    $line = Select-String -Path $psAsset -Pattern "^\s*${Key}:\s*(.+)$" | Select-Object -First 1
    if ($line) { return $line.Matches[0].Groups[1].Value.Trim() }
    return $null
}

# Resolve the shared results folder (Application.persistentDataPath):
#   %USERPROFILE%\AppData\LocalLow\<companyName>\<productName>\
if (-not $SourceDir) {
    $companyName = Get-ProjectSetting 'companyName'
    $productName = Get-ProjectSetting 'productName'
    if (-not $companyName) { $companyName = 'DefaultCompany' }
    if (-not $productName) { $productName = 'CSharpBenchmarking' }

    $lowLow    = Join-Path $env:USERPROFILE 'AppData\LocalLow'
    $SourceDir = Join-Path $lowLow (Join-Path $companyName $productName)
}

if (-not $OutputDir) { $OutputDir = Join-Path $SourceDir 'combined' }

if (-not (Test-Path $SourceDir)) {
    Write-Error "Source folder not found: $SourceDir"
    exit 1
}

Write-Host "Source : $SourceDir"
Write-Host "Output : $OutputDir"
Write-Host ''

# Collect the per-configuration CSVs, excluding anything already combined.
$files = Get-ChildItem -Path $SourceDir -Filter '*.csv' -File |
    Where-Object { $_.Name -notlike '*_combined.csv' }

if (-not $files) {
    Write-Host "No result CSVs found in $SourceDir."
    exit 0
}

# Group by base name = text before the first underscore (base names carry no
# underscore; the suffix "_<platform>_<version>_<backend>" always starts at the
# first one).
$groups = $files | Group-Object { ($_.BaseName -split '_', 2)[0] }

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

foreach ($group in $groups) {
    $base    = $group.Name
    $outPath = Join-Path $OutputDir ("{0}_combined.csv" -f $base)

    # Stable order: platform/version/backend ascending by file name.
    $members = $group.Group | Sort-Object Name

    $header     = $null
    $dataLines  = New-Object System.Collections.Generic.List[string]

    foreach ($file in $members) {
        $lines = Get-Content -LiteralPath $file.FullName
        if (-not $lines) { continue }                 # skip empty file

        # First line of the file is its header row.
        if ($null -eq $header) {
            $header = $lines[0]
        }
        elseif ($lines[0] -ne $header) {
            Write-Warning "Header mismatch in $($file.Name) - appending anyway."
        }

        if ($lines.Count -gt 1) {
            $dataLines.AddRange([string[]]$lines[1..($lines.Count - 1)])
        }
    }

    $out = New-Object System.Collections.Generic.List[string]
    if ($null -ne $header) { $out.Add($header) }
    $out.AddRange($dataLines)

    # UTF-8 without BOM keeps Google Sheets import clean.
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllLines($outPath, $out, $utf8NoBom)

    Write-Host ("{0,-32} {1,2} file(s) -> {2}" -f $base, $members.Count, $outPath)
}

Write-Host ''
Write-Host "Done. Combined CSVs are in: $OutputDir"
