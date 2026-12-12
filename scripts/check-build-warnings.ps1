<#
.SYNOPSIS
    Fail the build when the compiler-warning count rises above the agreed baseline.

.DESCRIPTION
    The compiler-warning backlog has been cleared. Keep the count watched so a genuinely
    new warning cannot disappear among old ones.

    The count may go DOWN freely, and any rise fails the run with
    the new warnings named. When you fix a batch, lower -Baseline in the same commit so the
    ratchet cannot slip back.

    NU* warnings (NuGet: restore problems, vulnerability advisories such as NU1903) are NOT
    part of the gate. They appear when an advisory is published, with no change in this
    repository, so gating on them would fail unrelated pull requests. They are still printed
    in their own section and as a workflow warning annotation, so a known-vulnerable package
    cannot sit unnoticed in the build output (as NU1903 once did). Fix those in a dedicated
    change.

.PARAMETER Baseline
    The highest warning count that passes. Lower it as warnings are fixed; never raise it
    to make a run go green.
#>
[CmdletBinding()]
param(
    [int]$Baseline = 0,
    [string]$Solution = "d365fo-cli.slnx",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

Write-Host "Building $Solution ($Configuration) to count warnings..."
# Windows PowerShell 5.1 wraps a native command's stderr in ErrorRecords, which
# $ErrorActionPreference='Stop' then turns into a terminating error even on exit 0.
# Relax it just for the build call and judge the result by $LASTEXITCODE.
$previousPreference = $ErrorActionPreference
$ErrorActionPreference = "Continue"
$output = & dotnet build $Solution -c $Configuration --no-incremental -v q --nologo 2>&1
$buildExit = $LASTEXITCODE
$ErrorActionPreference = $previousPreference

$text = $output -join "`n"

if ($buildExit -ne 0) {
    Write-Host $text
    Write-Error "Build failed (exit $buildExit) - warning count not meaningful."
    exit 1
}

# MSBuild prints its own deduplicated total; trust that over counting lines, which
# double-counts a warning reported once per referencing project.
$match = [regex]::Match($text, '(?m)^\s*(\d+)\s+Warning\(s\)\s*$')
if (-not $match.Success) {
    Write-Error "Could not find the 'N Warning(s)' summary in the build output."
    exit 1
}

$total = [int]$match.Groups[1].Value

# One entry per distinct warning: MSBuild repeats a line for every project (and target
# framework) that reports it, with the project path in a trailing [..] that is dropped here.
$distinct = [regex]::Matches($text, '(?m)^.*? warning ([A-Za-z]+\d+)\s*:.*$') |
    ForEach-Object { [pscustomobject]@{ Code = $_.Groups[1].Value; Line = ($_.Value.Trim() -replace '\s*\[[^\]]+\]$', '') } } |
    Sort-Object Line -Unique
$nuget = @($distinct | Where-Object { $_.Code -like 'NU*' })
$gated = @($distinct | Where-Object { $_.Code -notlike 'NU*' })

if ($nuget.Count -gt 0) {
    Write-Host ""
    Write-Host "NuGet warnings (reported, not gated):"
    $nuget | ForEach-Object { Write-Host "  $($_.Line)" }
    if ($env:GITHUB_ACTIONS -eq 'true') {
        $nuget | ForEach-Object { Write-Host "::warning title=NuGet warning::$($_.Line)" }
    }
}

# When the build summary reports warnings but none could be read from the lines (an unfamiliar
# format), fall back to MSBuild's own total rather than passing on a count of zero.
$count = if ($distinct.Count -eq 0) { $total } else { $gated.Count }
Write-Host "Warnings: $count (baseline $Baseline)"

if ($count -gt $Baseline) {
    Write-Host ""
    Write-Host "Warnings by code:"
    $gated | ForEach-Object { $_.Code } |
        Group-Object |
        Sort-Object Count -Descending |
        ForEach-Object { "  {0,4}  {1}" -f $_.Count, $_.Name } |
        Write-Host

    Write-Error ("Warning count rose from the baseline of $Baseline to $count. " +
        "Fix the new warnings, or - if they are genuinely acceptable - say so in the PR " +
        "and raise -Baseline deliberately rather than as a reflex.")
    exit 1
}

if ($count -lt $Baseline) {
    Write-Host ""
    Write-Host "Warning count is BELOW the baseline. Lower -Baseline to $count in scripts/check-build-warnings.ps1 and in .github/workflows/ci.yml so the ratchet holds."
}

exit 0
