<#
.SYNOPSIS
    Deploys the d365fo-cli Anthropic skill variant to an X++ project repo.

.DESCRIPTION
    Copies the bundled Anthropic skill folders:
      - skills/anthropic/d365fo-cli/SKILL.md (router: first steps, tool mapping, rule canon)
      - skills/anthropic/<id>/SKILL.md      (one folder per topic)
    into <XppRepo>/.claude/skills/ so that Claude Code (CLI, VS Code and
    JetBrains extensions) and Claude Desktop pick them up automatically.

    This is the Anthropic-format sibling of Install-D365FoCopilotSkills.ps1.
    Both are emitted from the same single source, skills/_source/*.md, so the
    two ecosystems cannot disagree about a rule.

    If skills/anthropic/ is empty (first run or clean clone), this script
    regenerates it first, using whichever host is available: pwsh, Windows
    PowerShell, or python.

    The installer records the files it wrote in .claude/skills/.d365fo-cli-skills.json,
    the same record `d365fo skills install` keeps, so either installer can take
    over from the other. On the next run it removes the recorded files this
    version no longer ships (a renamed or retired topic). Files it never
    recorded (project skills, other tools) are never touched. Installs made
    before the record existed have none, so the renamed x++-class-authoring
    topic is still reported with a warning.

    Re-run after pulling updates to d365fo-cli to keep the skills current.

.PARAMETER CliRepo
    Absolute path to your d365fo-cli clone.
    Default: the parent of the directory that contains this script.

.PARAMETER XppRepo
    Absolute path to the root of your X++ project repository (the folder that
    contains - or will contain - the .claude/ directory).

.EXAMPLE
    .\Install-D365FoClaudeSkills.ps1 `
        -CliRepo  "C:\source\d365fo-cli" `
        -XppRepo  "K:\D365FO\MyProject"

.EXAMPLE
    # Run from inside the d365fo-cli scripts folder - CliRepo is auto-detected
    .\Install-D365FoClaudeSkills.ps1 -XppRepo "K:\D365FO\MyProject"

.NOTES
    The skills teach the agent which `d365fo` commands to run; they do not
    replace the CLI. Install it first (see docs/SETUP.md) or the guidance has
    nothing to drive.

    After running, commit .claude/ in your X++ repo so teammates get the same
    context automatically:
        git add .claude/
        git commit -m "chore: add d365fo Claude skills"
#>

[CmdletBinding()]
param(
    [string] $CliRepo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path,
    [Parameter(Mandatory)][string] $XppRepo
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# -- Resolve paths --------------------------------------------------------------
$skillSrc = Join-Path $CliRepo 'skills\anthropic'
$dstRoot  = Join-Path $XppRepo '.claude\skills'

Write-Host "d365fo-cli repo : $CliRepo"
Write-Host "X++ project repo: $XppRepo"
Write-Host ""

# -- Validate source ------------------------------------------------------------
if (-not (Test-Path $CliRepo)) {
    Write-Error "CliRepo not found: $CliRepo"
}
if (-not (Test-Path $XppRepo)) {
    Write-Error "XppRepo not found: $XppRepo"
}

# -- Regenerate skills if the folder is empty (first run / clean clone) ---------
# Note: @(...) keeps .Count valid under Set-StrictMode when the folder is absent.
# The d365fo-cli router is hand-written and survives a re-emit, so it alone does not
# count: with no topic folders next to it, the topics still have to be generated.
$skillDirs = @(Get-ChildItem -Path $skillSrc -Directory -ErrorAction SilentlyContinue)
if (@($skillDirs | Where-Object { $_.Name -ne 'd365fo-cli' }).Count -eq 0) {
    Write-Warning "No skills found in $skillSrc - regenerating..."
    $emitPs1 = Join-Path $CliRepo 'scripts\emit-skills.ps1'
    $emitPy  = Join-Path $CliRepo 'scripts\emit-skills.py'

    # Prefer whichever host is actually installed: pwsh 7, Windows PowerShell 5.1,
    # then python. A stock Windows / D365FO dev VM has no pwsh, so never assume it.
    $ran = $false
    if (Test-Path $emitPs1) {
        foreach ($hostExe in 'pwsh', 'powershell') {
            $cmd = Get-Command $hostExe -ErrorAction SilentlyContinue
            if ($cmd) {
                & $cmd.Source -NoProfile -File $emitPs1
                $ran = $true
                break
            }
        }
    }
    if (-not $ran -and (Test-Path $emitPy)) {
        foreach ($pyExe in 'python', 'python3') {
            $cmd = Get-Command $pyExe -ErrorAction SilentlyContinue
            if ($cmd) {
                & $cmd.Source $emitPy
                $ran = $true
                break
            }
        }
    }
    if ($ran) {
        $skillDirs = @(Get-ChildItem -Path $skillSrc -Directory -ErrorAction SilentlyContinue)
    } else {
        Write-Warning "Could not run an emitter (no PowerShell host or python found, or scripts missing under $CliRepo\scripts). Run 'scripts/emit-skills.ps1' manually, then re-run this script."
    }
}

if ($skillDirs.Count -eq 0) {
    Write-Error "No skills to install. Expected skills/anthropic/<id>/SKILL.md under $CliRepo."
}

# -- Read the record of the previous install ------------------------------------
# Same file and format as `d365fo skills install` (SkillInstaller.ManifestName), so either
# installer can take over from the other: { "Version": ..., "Files": [ "<topic>/SKILL.md", ... ] }.
New-Item -ItemType Directory -Force -Path $dstRoot | Out-Null
$rootFull     = [System.IO.Path]::GetFullPath($dstRoot).TrimEnd('\', '/')
$manifestPath = Join-Path $dstRoot '.d365fo-cli-skills.json'
$recorded = @()
if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
    try {
        $record = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        if ($record.PSObject.Properties.Name -contains 'Files') { $recorded = @($record.Files | ForEach-Object { [string]$_ }) }
    } catch {
        # An unreadable record removes nothing, as in `d365fo skills install`.
        Write-Warning "Could not read $manifestPath. No retired skill is removed on this run."
        $recorded = @()
    }
}

# -- Copy each skill folder ----------------------------------------------------
$copied = 0
$files = New-Object System.Collections.Generic.List[string]
foreach ($dir in $skillDirs) {
    $src = Join-Path $dir.FullName 'SKILL.md'
    if (-not (Test-Path $src)) {
        Write-Warning "skipping $($dir.Name): no SKILL.md"
        continue
    }
    $dst = Join-Path $dstRoot $dir.Name
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    Copy-Item -Path $src -Destination $dst -Force
    $files.Add("$($dir.Name)/SKILL.md")
    Write-Host "[OK] .claude\skills\$($dir.Name)\SKILL.md"
    $copied++
}

# -- Remove recorded files this version no longer ships ------------------------
# Only files the record names are removed: a skill someone else put here is never touched.
# An entry that resolves outside the skills folder is ignored.
$removed = 0
foreach ($relative in @($recorded | Sort-Object -Unique)) {
    if ([string]::IsNullOrWhiteSpace($relative) -or [System.IO.Path]::IsPathRooted($relative)) { continue }
    if ($files.Contains($relative)) { continue }
    $full = [System.IO.Path]::GetFullPath((Join-Path $rootFull $relative))
    if (-not $full.StartsWith($rootFull + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::Ordinal)) { continue }
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
    Remove-Item -LiteralPath $full -Force
    $parent = Split-Path -Parent $full
    while ($parent.Length -gt $rootFull.Length -and -not (Get-ChildItem -LiteralPath $parent -Force)) {
        Remove-Item -LiteralPath $parent -Force
        $parent = Split-Path -Parent $parent
    }
    Write-Host "[--] removed retired skill file .claude\skills\$($relative -replace '/', '\')"
    $removed++
}

# -- Write the record for the next run -----------------------------------------
$version = 'scripts/Install-D365FoClaudeSkills.ps1'
if (Get-Command git -ErrorAction SilentlyContinue) {
    $sha = & git -C $CliRepo rev-parse --short HEAD 2>$null
    if ($LASTEXITCODE -eq 0 -and $sha) { $version = "$version@$sha" }
}
$json = [ordered]@{ Version = $version; Files = @($files) } | ConvertTo-Json -Depth 3
[System.IO.File]::WriteAllText($manifestPath, $json + "`n", (New-Object System.Text.UTF8Encoding($false)))

# -- Warn about the renamed topic from installs that kept no record -------------
$legacy = Join-Path $dstRoot 'x++-class-authoring'
if (Test-Path -LiteralPath (Join-Path $legacy 'SKILL.md') -PathType Leaf) {
    Write-Warning "Legacy x++-class-authoring skill remains at '$legacy'. Review and remove it manually if it was installed by d365fo-cli (or run 'd365fo skills install', which reports it)."
}

Write-Host ""
Write-Host "$copied skill(s) installed to $dstRoot, $removed retired skill(s) removed"
Write-Host "Next: install the CLI itself if you have not already - see docs/SETUP.md."
