#requires -Version 7.0
<#
.SYNOPSIS
    Detect or provision the official PDFMathTranslate v1.9.11 Win64 bundle.

.DESCRIPTION
    PDFMathTranslate distributes a self-contained Win64 portable distribution.
    Its canonical layout is:

        tools/pdf2zh/build/pdf2zh.exe          (alongside runtime/, site-packages/, ...)
        tools/pdf2zh/backend.py
        tools/pdf2zh/cache.py
        tools/pdf2zh/config.py
        tools/pdf2zh/converter.py
        tools/pdf2zh/doclayout.py
        tools/pdf2zh/gui.py
        tools/pdf2zh/high_level.py
        tools/pdf2zh/pdf2zh.py
        tools/pdf2zh/pdfinterp.py
        tools/pdf2zh/translator.py
        ...

    The .gitignore excludes tools/pdf2zh/, so the binary is downloaded
    once on demand and never committed.

    Idempotent setup. Strategy in order:

      1. If tools/pdf2zh/build/pdf2zh.exe already exists, report it (and try
         to read its version banner). NO copy, NO download, NO install.
      2. Otherwise attempt to download the official Win64 zip from
         PDFMathTranslate v1.9.11, preserve the entire directory tree of
         the archive (detected by locating backend.py at the distribution
         root), and ensure pdf2zh.exe ends up at tools/pdf2zh/build/pdf2zh.exe
         alongside runtime/, site-packages/ and the offline assets.
      3. If the download fails (offline, blocked, etc.), the script exits
         with a clear error and an explicit URL. We DO NOT fall back to a
         uv/pip install that would produce only an isolated pdf2zh.exe: an
         isolated binary is not a valid install of the Win64 portable
         distribution and would leave the .NET API unable to use it.

    Asset URL (must match the official release; do not invent):

      https://github.com/PDFMathTranslate/PDFMathTranslate/releases/download/v1.9.11/pdf2zh-v1.9.11-with-assets-win64.zip

.LINK
    https://github.com/PDFMathTranslate/PDFMathTranslate
#>

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$RepoRoot         = (Resolve-Path -Path (Join-Path $PSScriptRoot '..')).Path
$ToolsDir         = Join-Path $RepoRoot 'tools'
$Pdf2ZhDir        = Join-Path $ToolsDir 'pdf2zh'
$CanonicalExe     = Join-Path $Pdf2ZhDir 'build' | Join-Path -ChildPath 'pdf2zh.exe'
$ReleaseTag       = 'v1.9.11'
$ZipAssetName     = "pdf2zh-${ReleaseTag}-with-assets-win64.zip"
$DownloadUrl      = "https://github.com/PDFMathTranslate/PDFMathTranslate/releases/download/${ReleaseTag}/${ZipAssetName}"
$ZipTargetPath    = Join-Path $ToolsDir $ZipAssetName

function Write-Section([string]$title) {
    Write-Host ''
    Write-Host "=== $title ===" -ForegroundColor Cyan
}

function Test-PathExists([string]$path) {
    return ($null -ne $path) -and (Test-Path -LiteralPath $path -PathType Leaf)
}

function Get-Pdf2ZhVersion {
    param([string]$exe)

    # Probe the --version banner. The PyStand-based portable distribution
    # may print bootstrap status lines before the version banner regardless
    # of the current working directory; those lines are informational and
    # do not indicate that the executable failed. We treat the LAST
    # non-empty line as the authoritative version when it parses as a
    # version token; otherwise we fall back to "unknown".
    if (-not (Test-PathExists $exe)) { return $null }
    try {
        $rawOutput = & $exe --version 2>&1
        if (-not $rawOutput) { return $null }

        $lines = @($rawOutput | Where-Object { $_ -ne $null } | ForEach-Object { "$_".Trim() } | Where-Object { $_ })
        if ($lines.Count -eq 0) { return $null }

        $versionLine = $lines[-1]
        if ($versionLine -match '(?<v>v?[0-9]+(?:\.[0-9]+){1,3})') { return $Matches['v'] }
        return $null
    }
    catch {
        return $null
    }
}

function Find-DistributionRootInExtractedTree {
    param([string]$extractedRoot)

    # The PDFMathTranslate Win64 distribution always places backend.py at
    # the distribution root, regardless of whether pdf2zh.exe lives at
    # <root>/build/pdf2zh.exe (current layout) or directly at <root>/pdf2zh.exe
    # (possible future layouts). That gives us a robust, layout-independent
    # signal: the directory containing backend.py IS the distribution root.
    $backend = Get-ChildItem -Path $extractedRoot -Recurse -Filter 'backend.py' -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($backend) {
        return Split-Path -Path $backend.FullName -Parent
    }

    return $null
}

function Move-DistributionRootPreservingStructure {
    param(
        [string]$sourceRoot,
        [string]$destinationDir
    )

    if (Test-Path -LiteralPath $destinationDir) {
        Write-Host "Replacing existing $destinationDir"
        Remove-Item -LiteralPath $destinationDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $destinationDir | Out-Null

    # Move the whole distribution root (backend.py + converter.py + pdf2zh.py +
    # build/pdf2zh.exe + runtime/ + site-packages/ + offline_assets_*.zip + ...)
    # wholesale into tools/pdf2zh/ without splitting it apart.
    Move-Item -LiteralPath $sourceRoot -Destination $destinationDir
}

function Expand-OfficialBundle {
    Write-Section "Downloading official PDFMathTranslate Win64 bundle"
    Write-Host "URL:   $DownloadUrl"
    Write-Host "Zip:   $ZipTargetPath"

    if (-not (Test-Path -LiteralPath $ToolsDir)) {
        New-Item -ItemType Directory -Path $ToolsDir | Out-Null
    }

    $progressPref = $ProgressPreference
    $ProgressPreference = 'SilentlyContinue'
    try {
        $args = @{
            Uri               = $DownloadUrl
            OutFile           = $ZipTargetPath
            UseBasicParsing   = $true
            ErrorAction       = 'Stop'
            MaximumRedirection = 5
        }
        Invoke-WebRequest @args
    }
    finally {
        $ProgressPreference = $progressPref
    }

    if (-not (Test-PathExists $ZipTargetPath)) {
        throw "Download failed; ZIP not present at $ZipTargetPath."
    }
    Write-Host "Downloaded $([math]::Round((Get-Item -LiteralPath $ZipTargetPath).Length / 1MB, 2)) MB."

    $tempExtract = Join-Path ([System.IO.Path]::GetTempPath()) ('pdf2zh_extract_' + [System.Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempExtract | Out-Null
    try {
        Expand-Archive -LiteralPath $ZipTargetPath -DestinationPath $tempExtract -Force

        $sourceRoot = Find-DistributionRootInExtractedTree -extractedRoot $tempExtract
        if (-not $sourceRoot) {
            throw "Downloaded archive did not contain 'backend.py'; the PDFMathTranslate distribution layout was not recognised."
        }

        Move-DistributionRootPreservingStructure -sourceRoot $sourceRoot -destinationDir $Pdf2ZhDir
    }
    finally {
        if (Test-Path -LiteralPath $tempExtract) {
            Remove-Item -LiteralPath $tempExtract -Recurse -Force
        }
    }

    if (-not (Test-PathExists $CanonicalExe)) {
        throw "Extraction succeeded but pdf2zh.exe is not at $CanonicalExe."
    }
}

# 1. Already present in the expected layout: detect, report, exit. NO copy, NO download.
Write-Section 'PDFMathTranslate detection (tools/pdf2zh/build/pdf2zh.exe)'

if (Test-PathExists $CanonicalExe) {
    $absolute = (Resolve-Path -LiteralPath $CanonicalExe).Path
    Write-Host 'PDFMathTranslate detected'
    Write-Host 'Executable:'
    Write-Host $absolute
    $version = Get-Pdf2ZhVersion $absolute
    if ($version) {
        Write-Host 'Version:'
        Write-Host $version
    }
    else {
        Write-Host 'Version: unknown (no version banner parsed from --version output).'
    }
    Write-Section 'Done'
    exit 0
}

Write-Host "No pdf2zh.exe found at $CanonicalExe"

# 2. Try to download + extract the official Win64 bundle.
try {
    Expand-OfficialBundle
    $absolute = (Resolve-Path -LiteralPath $CanonicalExe).Path
    $version = Get-Pdf2ZhVersion $absolute
    Write-Section 'Done'
    Write-Host 'PDFMathTranslate detected'
    Write-Host 'Executable:'
    Write-Host $absolute
    Write-Host 'Version:'
    if ($version) { Write-Host $version } else { Write-Host 'unknown' }
    exit 0
}
catch {
    Write-Warning "Could not download/expand the official Windows bundle: $($_.Exception.Message)"
}

Write-Section 'Setup incomplete'
Write-Host "Expected executable: $CanonicalExe"
Write-Host ""
Write-Host "We do NOT fall back to a uv/pip install that would produce a single"
Write-Host "pdf2zh.exe: an isolated executable is not a valid install of the Win64"
Write-Host "portable distribution (it would be missing runtime/, site-packages/ and"
Write-Host "offline_assets_*.zip, and PDFTraductor.Api would not be able to use it)."
Write-Host ""
Write-Host "To provision this machine manually, either:"
Write-Host "  1. Download the official zip from"
Write-Host "       $DownloadUrl"
Write-Host "     extract it so that backend.py and build/pdf2zh.exe end up under tools/pdf2zh/,"
Write-Host "     then re-run this script; or"
Write-Host "  2. Copy an already-extracted PDFMathTranslate distribution so that backend.py"
Write-Host "     and build/pdf2zh.exe are at tools/pdf2zh/, then re-run this script."
exit 1
