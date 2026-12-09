#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Emit Copilot, Anthropic, and d365fo-cli skill variants from skills/_source/*.md.

.DESCRIPTION
  Reads every Markdown file under skills/_source/ containing a YAML frontmatter
  block and emits three parallel artifacts:

    skills/copilot/<id>.instructions.md   (GitHub Copilot format: applyTo glob)
    skills/anthropic/<id>/SKILL.md        (Anthropic format: YAML description)
    skills/d365fo-cli/references/<id>.md  (Agent-skill resource: body only)

  The three hand-written routers, skills/d365fo-cli/SKILL.md,
  skills/anthropic/d365fo-cli/SKILL.md and skills/copilot/d365fo-cli.instructions.md,
  are preserved. Their generated regions
  (rule canon, topic table) are refreshed only by scripts/emit-skills.py.

  All outputs share the exact same body. Only the frontmatter is adapted to
  the target's semantics. The source file is the single source of truth.

  Runs on Windows PowerShell 5.1 and PowerShell 7+. All files are written as
  UTF-8 without BOM so the output is byte-identical to scripts/emit-skills.py.

.PARAMETER Source
  Path to the source directory. Defaults to ./skills/_source.

.PARAMETER OutRoot
  Root of the emitted artifacts. Defaults to ./skills.
#>
[CmdletBinding()]
param(
    [string]$Source,
    [string]$OutRoot
)

# Windows PowerShell 5.1 evaluates param() defaults in the caller's scope, where
# $PSScriptRoot is empty. Resolve the defaults in the script body instead.
$repoRoot = Join-Path $PSScriptRoot '..'
if (-not $Source)  { $Source  = Join-Path (Join-Path $repoRoot 'skills') '_source' }
if (-not $OutRoot) { $OutRoot = Join-Path $repoRoot 'skills' }

$ErrorActionPreference = 'Stop'
$Utf8NoBom = [System.Text.UTF8Encoding]::new($false)

function Split-Frontmatter {
    param([string]$Content)
    if ($Content -notmatch '^---\r?\n') {
        throw "Frontmatter block missing (must start with '---')."
    }
    $parts = $Content -split "(?m)^---\s*$", 3
    if ($parts.Count -lt 3) { throw "Malformed frontmatter fences." }
    return [pscustomobject]@{
        Frontmatter = $parts[1].Trim()
        Body        = $parts[2].TrimStart("`r", "`n")
    }
}

function Parse-Yaml {
    # Minimal YAML parser: only key: value, lists with "- " prefix on next lines.
    param([string]$Text)
    $map = [ordered]@{}
    $currentKey = $null
    $collecting = $null
    foreach ($line in ($Text -split "`n")) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($line -match '^\s*-\s*(.+)$' -and $collecting) {
            $map[$collecting] += , ($Matches[1].Trim().Trim('"'))
            continue
        }
        if ($line -match '^([a-zA-Z0-9_\-]+)\s*:\s*(.*)$') {
            $key = $Matches[1]
            $value = $Matches[2].Trim()
            if ([string]::IsNullOrWhiteSpace($value)) {
                $map[$key] = @()
                $collecting = $key
            } else {
                $map[$key] = $value.Trim('"')
                $collecting = $null
            }
            continue
        }
    }
    return $map
}

# Kept in lock-step with needs_quoting()/yaml_scalar() in scripts/emit-skills.py.
$script:YamlLeaders = '-?:,[]{}#&*!|>''"%@`'.ToCharArray()
$script:YamlReserved = @('true', 'false', 'yes', 'no', 'on', 'off', 'null', 'none', '~', '')

<#
.SYNOPSIS
    Renders a value as a YAML scalar, quoting only when a bare one would misparse.
.DESCRIPTION
    The failure this guards against is a description containing ": " — YAML reads
    that as a nested mapping key and the whole frontmatter block stops parsing
    (issue #172). Deliberately conservative: quoting a value that would have been
    fine costs nothing, missing one breaks every consumer of the generated file.
#>
function ConvertTo-YamlScalar {
    param([string]$Value)

    $text = [string]$Value
    $needsQuoting =
        $text -ne $text.Trim() -or
        $script:YamlReserved -contains $text.ToLowerInvariant() -or
        ($text.Length -gt 0 -and $script:YamlLeaders -contains $text[0]) -or
        $text.Contains(': ') -or
        $text.EndsWith(':') -or
        $text.Contains(' #')

    if (-not $needsQuoting) { return $text }
    return '"' + ($text -replace '\\', '\\' -replace '"', '\"') + '"'
}

# Kept in lock-step with rewrite_topic_links() in scripts/emit-skills.py.
# A source link to another topic is written `](<id>.md)`; only the d365fo-cli
# references folder keeps that file name, so the other targets need it renamed
# (issue #216 - every emitted file is copied into a customer repository alone).
$script:TopicLinkFormat = @{
    'copilot'    = '{0}.instructions.md'
    'anthropic'  = '../{0}/SKILL.md'
    'd365fo-cli' = '{0}.md'
}

function Convert-TopicLinks {
    param([string]$Body, [string]$Target, [string[]]$TopicIds)
    $format = $script:TopicLinkFormat[$Target]
    return [regex]::Replace($Body, '\]\(([A-Za-z0-9+_.-]+)\.md(#[^)]*)?\)', {
        param($m)
        if ($TopicIds -notcontains $m.Groups[1].Value) { return $m.Value }
        $linkId = $m.Groups[1].Value
        if ($Target -eq 'anthropic') { $linkId = $linkId.Replace('++', 'pp') }
        return '](' + ($format -f $linkId) + $m.Groups[2].Value + ')'
    }.GetNewClosure())
}

function Emit-Copilot {
    param($Meta, [string]$Body, [string]$OutDir)
    $id = $Meta.id
    $desc = ConvertTo-YamlScalar $Meta.description
    $applyTo = @($Meta.applyTo) | Where-Object { $_ }
    $glob = if ($applyTo.Count -gt 0) { $applyTo -join ',' } else { '**/*' }

    $fm = @"
---
description: $desc
applyTo: '$glob'
---
"@
    $path = Join-Path $OutDir "$id.instructions.md"
    New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
    [System.IO.File]::WriteAllText($path, "$fm`n$Body", $Utf8NoBom)
    Write-Host "  [copilot]   $path"
}

function Emit-Anthropic {
    param($Meta, [string]$Body, [string]$OutDir)
    $id = $Meta.id
    $name = $id.Replace('++', 'pp')
    $desc = ConvertTo-YamlScalar $Meta.description
    $appliesWhen = if ($Meta.appliesWhen) { ConvertTo-YamlScalar $Meta.appliesWhen } else { $null }

    $fm = @"
---
name: $name
description: $desc
"@
    if ($appliesWhen) {
        $fm += "`napplies_when: $appliesWhen"
    }
    $fm += "`n---"

    $dir = Join-Path $OutDir $name
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $path = Join-Path $dir 'SKILL.md'
    [System.IO.File]::WriteAllText($path, "$fm`n$Body", $Utf8NoBom)
    Write-Host "  [anthropic] $path"
}

function Emit-CopilotSkill {
    # Writes body-only (no frontmatter) to skills/d365fo-cli/references/<id>.md
    # so Copilot can lazily load topic guidance from the bundled d365fo-cli skill.
    param($Meta, [string]$Body, [string]$OutDir)
    $id = $Meta.id
    $path = Join-Path $OutDir "$id.md"
    New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
    [System.IO.File]::WriteAllText($path, $Body, $Utf8NoBom)
    Write-Host "  [d365fo-cli] $path"
}

Write-Host "Source: $Source"
$copilotOut      = Join-Path $OutRoot 'copilot'
$anthropicOut    = Join-Path $OutRoot 'anthropic'
$copilotSkillOut = Join-Path (Join-Path $OutRoot 'd365fo-cli') 'references'

# skills/copilot/d365fo-cli.instructions.md is the hand-written always-on router, not a topic.
if (Test-Path $copilotOut) {
    Get-ChildItem -Path $copilotOut | Where-Object { $_.Name -ne 'd365fo-cli.instructions.md' } |
        Remove-Item -Recurse -Force
}
# skills/anthropic/d365fo-cli is the hand-written Claude router skill, not a topic:
# keep it, and clear every topic folder so a retired topic does not linger.
if (Test-Path $anthropicOut) {
    Get-ChildItem -Path $anthropicOut | Where-Object { $_.Name -ne 'd365fo-cli' } |
        Remove-Item -Recurse -Force
}
# Note: d365fo-cli/references is regenerated (not fully removed) so SKILL.md is preserved.
if (Test-Path $copilotSkillOut) { Remove-Item -Recurse -Force $copilotSkillOut }

$files = Get-ChildItem -Path $Source -Filter '*.md' -File
if ($files.Count -eq 0) { Write-Warning "No source skills found."; exit 0 }

$parsed = foreach ($f in $files) {
    $raw = [System.IO.File]::ReadAllText($f.FullName, [System.Text.Encoding]::UTF8)
    $split = Split-Frontmatter -Content $raw
    $meta = Parse-Yaml -Text $split.Frontmatter
    if (-not $meta.id)          { throw "Missing 'id' in $($f.Name)." }
    if (-not $meta.description) { throw "Missing 'description' in $($f.Name)." }
    [pscustomobject]@{ File = $f; Meta = $meta; Body = $split.Body }
}
$topicIds = @($parsed | ForEach-Object { $_.Meta.id })
if ($topicIds -contains 'd365fo-cli') { throw "Topic id 'd365fo-cli' is reserved for the router skill." }

foreach ($p in $parsed) {
    # ASCII only: these .ps1 files have no BOM, so Windows PowerShell 5.1 reads
    # them as ANSI and would mangle non-ASCII output. (A BOM is not an option --
    # it would break the #!/usr/bin/env pwsh shebang on Linux/macOS.)
    Write-Host "-> $($p.File.Name)"
    Emit-Copilot      -Meta $p.Meta -Body (Convert-TopicLinks $p.Body 'copilot' $topicIds) -OutDir $copilotOut
    Emit-Anthropic    -Meta $p.Meta -Body (Convert-TopicLinks $p.Body 'anthropic' $topicIds) -OutDir $anthropicOut
    Emit-CopilotSkill -Meta $p.Meta -Body (Convert-TopicLinks $p.Body 'd365fo-cli' $topicIds) -OutDir $copilotSkillOut
}

Write-Host "`nDone. $($files.Count) skill(s) emitted to all three targets (copilot, anthropic, d365fo-cli)."
