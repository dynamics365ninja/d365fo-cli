# d365fo CLI - one-line installer (Windows PowerShell 5.1+ / PowerShell 7+)
#
#   irm https://raw.githubusercontent.com/dynamics365ninja/d365fo-cli/main/install.ps1 | iex
#
# Bootstraps a full installation from source and hands off to 'd365fo init',
# which detects your PackagesLocalDirectory, writes the config, and reports
# what's left to do. Safe to re-run — an existing checkout is updated in
# place instead of re-cloned.
#
# `npm install -g d365fo-cli` installs the released binaries (docs/SETUP.md).
# This script is the build-from-source path: it clones the repo, builds a
# self-contained binary with 'dotnet publish', and puts it on PATH. That's the "compilation" step; 'd365fo init'
# is the setup wizard.
#
# Piped through Invoke-Expression, so configuration is env vars, not params:
#
#   $env:D365FO_CLI_DIR = 'D:\tools\d365fo-cli'   # where to clone / look for an existing checkout
#   $env:D365FO_CLI_YES = '1'                     # non-interactive: accept all defaults
#   $env:D365FO_CLI_NO_WIZARD = '1'                # install only, skip 'd365fo init'
#   $env:D365FO_CLI_RUN_EXTRACT = '1'              # also run 'index build' + 'index extract' (can take minutes)
#   $env:D365FO_CLI_NO_BRIDGE = '1'                # skip building D365FO.Bridge.exe (live metadata, --install-to)
#   $env:D365FO_CLI_VERSION = 'v0.2.0'             # install this release tag instead of the latest main
#
# D365FO VMs are Windows Server, where winget is usually unavailable - the
# .NET SDK and Git both fall back to portable/official installers that need
# no elevation.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$MinDotnetMajor = 10
$RepoUrl = 'https://github.com/dynamics365ninja/d365fo-cli.git'
# Pinned MinGit fallback for machines without winget (Windows Server). Portable,
# extracted under %LOCALAPPDATA% - used only when git is not already installed.
$MinGitUrl = 'https://github.com/git-for-windows/git/releases/download/v2.47.1.windows.1/MinGit-2.47.1-64-bit.zip'

function Write-Step([string]$msg)  { Write-Host "==> $msg" -ForegroundColor Cyan }
function Write-Ok([string]$msg)    { Write-Host "  + $msg" -ForegroundColor Green }
function Write-Note([string]$msg)  { Write-Host "  * $msg" -ForegroundColor Yellow }
function Fail([string]$msg) { Write-Host "  x $msg" -ForegroundColor Red; exit 1 }

$NonInteractive = $env:D365FO_CLI_YES -and $env:D365FO_CLI_YES -ne '0' -and $env:D365FO_CLI_YES -ne 'false'

# Re-read PATH from the registry so tools installed a moment ago resolve
# without opening a new shell.
function Refresh-Path {
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = "$machine;$user"
}

function Test-Cmd([string]$name) {
    return [bool](Get-Command $name -ErrorAction SilentlyContinue)
}

function Ensure-DotNet {
    if (Test-Cmd dotnet) {
        $major = [int]((dotnet --version) -replace '^(\d+)\..*', '$1')
        if ($major -ge $MinDotnetMajor) { Write-Ok ".NET SDK $(dotnet --version)"; return }
        Write-Note ".NET SDK $(dotnet --version) found, but $MinDotnetMajor+ is required"
    }
    if (Test-Cmd winget) {
        Write-Step 'Installing .NET SDK via winget'
        winget install --id Microsoft.DotNet.SDK.$MinDotnetMajor --accept-source-agreements --accept-package-agreements
        Refresh-Path
    } else {
        # Official install script - no elevation needed, installs under %LOCALAPPDATA%\dotnet.
        Write-Step "Downloading the .NET SDK $MinDotnetMajor install script from dot.net"
        $installer = Join-Path $env:TEMP 'dotnet-install.ps1'
        Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer
        & $installer -Channel "$MinDotnetMajor.0" -InstallDir "$env:LOCALAPPDATA\Microsoft\dotnet"
        $dotnetDir = "$env:LOCALAPPDATA\Microsoft\dotnet"
        $env:Path = "$dotnetDir;$env:Path"
        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        if ($userPath -notlike "*$dotnetDir*") {
            [Environment]::SetEnvironmentVariable('Path', "$userPath;$dotnetDir", 'User')
        }
    }
    if (-not (Test-Cmd dotnet)) { Fail '.NET SDK still not on PATH - open a new PowerShell window and re-run this script.' }
    $major = [int]((dotnet --version) -replace '^(\d+)\..*', '$1')
    if ($major -lt $MinDotnetMajor) { Fail ".NET SDK $(dotnet --version) is still below $MinDotnetMajor - install it from https://dotnet.microsoft.com/download and re-run." }
    Write-Ok ".NET SDK $(dotnet --version)"
}

function Ensure-Git {
    if (Test-Cmd git) { Write-Ok "$(git --version)"; return }
    if (Test-Cmd winget) {
        Write-Step 'Installing Git via winget'
        winget install --id Git.Git --accept-source-agreements --accept-package-agreements
        Refresh-Path
        if (Test-Cmd git) { Write-Ok "$(git --version)"; return }
    }
    Write-Step 'Installing portable MinGit (no winget on this machine)'
    $minGitDir = Join-Path $env:LOCALAPPDATA 'd365fo-cli\MinGit'
    $zip = Join-Path $env:TEMP 'MinGit.zip'
    Invoke-WebRequest $MinGitUrl -OutFile $zip
    Expand-Archive $zip -DestinationPath $minGitDir -Force
    $gitCmd = Join-Path $minGitDir 'cmd'
    $env:Path = "$gitCmd;$env:Path"
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    if ($userPath -notlike "*$gitCmd*") {
        [Environment]::SetEnvironmentVariable('Path', "$userPath;$gitCmd", 'User')
    }
    if (-not (Test-Cmd git)) { Fail 'Git installation failed - install Git from https://git-scm.com and re-run.' }
    Write-Ok "$(git --version) (portable)"
}

# Probed rather than asked, same reasoning as a fresh npm install has nowhere
# to name: a directory only matters once something is already there.
function Find-Checkout {
    $candidates = @()
    if ($env:D365FO_CLI_DIR) { $candidates += $env:D365FO_CLI_DIR }
    $candidates += 'K:\d365fo-cli'
    $candidates += (Join-Path $env:USERPROFILE 'd365fo-cli')

    foreach ($dir in $candidates) {
        # Not Join-Path: it resolves the drive, so a candidate on a drive this machine does
        # not have (K: outside a cloud-hosted VM) would end the script instead of not matching.
        if (Test-Path -LiteralPath ([IO.Path]::Combine($dir, '.git'))) { return $dir }
    }
    if ($env:D365FO_CLI_DIR -and (Test-Path $env:D365FO_CLI_DIR) -and (Get-ChildItem $env:D365FO_CLI_DIR -Force | Select-Object -First 1)) {
        Fail "$($env:D365FO_CLI_DIR) exists, is not empty, and is not a git checkout. Empty it or point `$env:D365FO_CLI_DIR elsewhere."
    }
    return $null
}

# Puts the checkout on the requested release tag, or on the tip of main. A
# pinned install leaves HEAD detached, so a later unpinned run has to return to
# main before it can pull. See docs/RELEASING.md.
function Update-Checkout([string]$dir, [bool]$fresh) {
    if ($env:D365FO_CLI_VERSION) {
        $tag = 'v' + ($env:D365FO_CLI_VERSION -replace '^v', '')
        Write-Step "Checking out release $tag"
        git -C $dir fetch --tags origin
        if ($LASTEXITCODE -ne 0) { Fail 'git fetch failed - see the error above.' }
        git -C $dir rev-parse -q --verify "refs/tags/$tag" | Out-Null
        if ($LASTEXITCODE -ne 0) { Fail "There is no release tag $tag. List them with: git -C `"$dir`" tag --list" }
        git -C $dir -c advice.detachedHead=false checkout --detach "refs/tags/$tag"
        if ($LASTEXITCODE -ne 0) { Fail "git checkout $tag failed - commit or discard the local changes in $dir and re-run." }
        return
    }
    if ($fresh) { return }
    Write-Step "Updating $dir"
    git -C $dir symbolic-ref -q HEAD | Out-Null
    if ($LASTEXITCODE -ne 0) {
        git -C $dir checkout main
        if ($LASTEXITCODE -ne 0) { Fail "git checkout main failed in $dir - resolve it and re-run." }
    }
    git -C $dir pull --ff-only
    if ($LASTEXITCODE -ne 0) { Fail 'git pull failed - resolve the conflict in the install directory and re-run.' }
}

# A running d365fo, d365fo-cli-mcp (an editor keeps it running for as long as it is open) or
# D365FO.Bridge holds its files, so copying over them fails, and the only way out was to close
# every session first. Windows does let a file in use be renamed: the running process keeps the
# image it mapped, and the new build takes the name. That is enough to install, not to keep the
# old process healthy: what it has not loaded yet it looks for under the original name, so it has
# to be restarted. The renamed copies are removed by a later run, once nothing holds them any
# more. Returns one object (Path, MovedTo) per moved file.
function Move-InUseFiles([string]$dir, [string[]]$patterns) {
    if (-not (Test-Path -LiteralPath $dir)) { return }
    Get-ChildItem -LiteralPath $dir -Filter '*.old-*' -File -ErrorAction SilentlyContinue | ForEach-Object {
        try { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop } catch { }
    }
    $stamp = Get-Date -Format 'yyyyMMddHHmmss'
    foreach ($pattern in $patterns) {
        foreach ($file in @(Get-ChildItem -LiteralPath $dir -Filter $pattern -File -ErrorAction SilentlyContinue)) {
            if ($file.Name -like '*.old-*') { continue }
            $inUse = $false
            try { ([IO.File]::Open($file.FullName, 'Open', 'ReadWrite', 'None')).Dispose() } catch { $inUse = $true }
            if (-not $inUse) { continue }
            try {
                Rename-Item -LiteralPath $file.FullName -NewName "$($file.Name).old-$stamp" -ErrorAction Stop
                [pscustomobject]@{ Path = $file.FullName; MovedTo = "$($file.FullName).old-$stamp" }
            } catch {
                Write-Note "Could not move $($file.FullName) aside - $($_.Exception.Message)"
            }
        }
    }
}

# Closes what Move-InUseFiles opened: a moved file that nothing replaced (the copy failed) gets
# its name back, so the installation is never left without it.
function Complete-MovedFiles([object[]]$moved) {
    $replaced = 0
    foreach ($item in $moved) {
        if (Test-Path -LiteralPath $item.Path) { $replaced++; continue }
        try {
            Rename-Item -LiteralPath $item.MovedTo -NewName (Split-Path $item.Path -Leaf) -ErrorAction Stop
        } catch {
            Write-Note "Could not restore $($item.Path) - rename $($item.MovedTo) back by hand. $($_.Exception.Message)"
        }
    }
    if ($replaced -gt 0) {
        Write-Note "$replaced file(s) in use were moved aside as *.old-<time> and replaced."
        Write-Note 'Restart what was running. It holds the old build, and can fail on code it had not'
        Write-Note 'loaded yet (a d365fo daemon then answers FileNotFoundException).'
    }
}

# Copies a finished publish over an installation that may be running. Only the files the new
# build brings are moved aside, so anything else in the folder is left alone.
function Copy-OverInstall([string]$from, [string]$dir) {
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $names = @(Get-ChildItem -LiteralPath $from -File |
        Where-Object { $_.Extension -eq '.exe' -or $_.Extension -eq '.dll' } |
        ForEach-Object { $_.Name })
    $moved = @(Move-InUseFiles $dir $names)
    try {
        Copy-Item -Path (Join-Path $from '*') -Destination $dir -Recurse -Force
    } finally {
        Complete-MovedFiles $moved
    }
}

function Get-InstallDir {
    if ($env:D365FO_CLI_DIR) { return $env:D365FO_CLI_DIR }
    return (Join-Path $env:USERPROFILE 'd365fo-cli')
}

# D365FO.Bridge is a separate .NET Framework 4.8 process - the D365FO metadata
# assemblies only ship for net48 - so publishing the CLI does not produce it, and
# without it 'generate --install-to', 'find --xref' and every live-metadata
# operation are unavailable (issue #212). It goes to
# %LOCALAPPDATA%\d365fo-cli\D365FO.Bridge\, which the CLI already probes as
# ..\D365FO.Bridge\ next to d365fo.exe, so no D365FO_BRIDGE_PATH is needed; its
# own folder keeps its net48 assemblies away from the CLI's. Runs from the
# checkout root. A failure here is reported, not fatal: index-backed commands
# work without the bridge.
function Install-Bridge {
    if ($env:D365FO_CLI_NO_BRIDGE -and $env:D365FO_CLI_NO_BRIDGE -ne '0' -and $env:D365FO_CLI_NO_BRIDGE -ne 'false') {
        Write-Note 'Skipping D365FO.Bridge (D365FO_CLI_NO_BRIDGE set).'
        return
    }

    Write-Step 'Building D365FO.Bridge (dotnet publish -c Release, .NET Framework 4.8)'
    $bridgeDir = Join-Path $env:LOCALAPPDATA 'd365fo-cli\D365FO.Bridge'
    $staging = Join-Path $env:TEMP 'd365fo-cli-bridge'
    if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
    dotnet publish src\D365FO.Bridge\D365FO.Bridge.csproj -c Release -o $staging
    if ($LASTEXITCODE -ne 0) {
        Write-Note 'D365FO.Bridge did not build - see the error above. Index-backed commands still work;'
        Write-Note 'live-metadata commands need the bridge. Build it later with:'
        Write-Note "  dotnet publish src\D365FO.Bridge -c Release -o `"$bridgeDir`""
        return
    }

    try {
        # A running bridge (spawned by d365fo, the daemon or an MCP session) holds its files.
        Copy-OverInstall $staging $bridgeDir
    } catch {
        Write-Note "Could not update $bridgeDir - $($_.Exception.Message)"
        Write-Note 'Close any d365fo / d365fo-cli-mcp sessions that use the bridge and re-run the installer.'
        return
    } finally {
        Remove-Item -Recurse -Force $staging -ErrorAction SilentlyContinue
    }
    Write-Ok "Bridge installed to $bridgeDir"

    $enabled = [Environment]::GetEnvironmentVariable('D365FO_BRIDGE_ENABLED')
    $settingsJson = Join-Path $env:LOCALAPPDATA 'd365fo-cli\settings.json'
    if (-not $enabled -and (Test-Path $settingsJson)) {
        try { $enabled = (Get-Content $settingsJson -Raw | ConvertFrom-Json).D365FO_BRIDGE_ENABLED } catch { }
    }
    if ($enabled -ne '1' -and $enabled -ne 'true') {
        Write-Note 'The bridge is off until you enable it: d365fo doctor shows bridge.enabled, and'
        Write-Note '  set D365FO_BRIDGE_ENABLED="1" in settings.json (or the environment) to turn it on.'
    }
}

# Publishes a self-contained single-file binary and puts it on the user PATH,
# so 'd365fo' resolves from any shell the way a global npm/dotnet-tool install
# would - without needing a package registry.
function Build-And-Install([string]$dir) {
    Push-Location $dir
    try {
        Write-Step 'Publishing d365fo (dotnet publish -c Release)'
        $binDir = Join-Path $env:LOCALAPPDATA 'd365fo-cli\bin'
        # Published aside first: a build that fails leaves the installation as it was, and the
        # installed d365fo keeps its name for the minutes the build takes.
        $staging = Join-Path $env:TEMP 'd365fo-cli-publish'
        if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
        dotnet publish src\D365FO.Cli -c Release -r win-x64 --self-contained `
            -p:PublishSingleFile=true -p:PublishTrimmed=true -o $staging
        if ($LASTEXITCODE -ne 0) { Fail 'dotnet publish failed - see the error above.' }
        try {
            Copy-OverInstall $staging $binDir
        } catch {
            Fail "Could not update $binDir - $($_.Exception.Message)"
        } finally {
            Remove-Item -Recurse -Force $staging -ErrorAction SilentlyContinue
        }

        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        if ($userPath -notlike "*$binDir*") {
            [Environment]::SetEnvironmentVariable('Path', "$userPath;$binDir", 'User')
        }
        $env:Path = "$env:Path;$binDir"
        Write-Ok "Installed to $binDir"

        Install-Bridge
    } finally {
        Pop-Location
    }

    if (-not (Test-Cmd 'd365fo')) {
        Fail 'd365fo built but is not on PATH - open a new PowerShell window and run: d365fo doctor'
    }

    if ($env:D365FO_CLI_NO_WIZARD) {
        Write-Note 'Skipping the setup wizard (D365FO_CLI_NO_WIZARD set).'
        Write-Host ''
        Write-Host 'Next: d365fo init --persist-profile' -ForegroundColor Magenta
        return
    }

    Write-Step "Running 'd365fo init' (interactive wizard in a real terminal; detects PackagesLocalDirectory)"
    $initArgs = @('--persist-profile')
    if ($env:D365FO_CLI_RUN_EXTRACT) { $initArgs += '--run-extract' }
    # D365FO_CLI_YES means "accept defaults, don't ask" - 'd365fo init' has its
    # own wizard now, so honor that env var by skipping straight to it instead
    # of leaving the promise in the header comment unfulfilled.
    if ($NonInteractive) { $initArgs += '--no-wizard' }
    d365fo init @initArgs

    Write-Step "Running 'd365fo doctor'"
    d365fo doctor

    Write-Host ''
    Write-Host 'Useful commands (from anywhere):' -ForegroundColor Magenta
    Write-Host '  d365fo doctor                    health check'
    Write-Host '  d365fo index build; d365fo index extract   populate the index (skip if D365FO_CLI_RUN_EXTRACT was set)'
    Write-Host '  d365fo --help                    command list'
    Write-Host ''
    Write-Host 'Connect an AI agent: docs/SETUP.md#step-5--connect-your-ai-agent' -ForegroundColor Magenta
}

# --- main -------------------------------------------------------------------

if ($env:OS -ne 'Windows_NT') {
    Fail 'This installer targets Windows (D365FO development VMs). On other platforms: git clone, then dotnet publish - see docs/SETUP.md, or run install.sh.'
}
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

Write-Host ''
Write-Host 'd365fo CLI - installer' -ForegroundColor Magenta
Write-Host ''

Write-Step 'Checking prerequisites'
Ensure-DotNet
Ensure-Git

$checkout = Find-Checkout
if ($checkout) {
    Write-Note "Existing checkout found at $checkout - updating it in place."
    Update-Checkout $checkout $false
    Build-And-Install $checkout
} else {
    $installDir = Get-InstallDir
    Write-Step "Cloning into $installDir"
    git clone $RepoUrl $installDir
    if ($LASTEXITCODE -ne 0) { Fail 'git clone failed - see the error above.' }
    Update-Checkout $installDir $true
    Build-And-Install $installDir
}
