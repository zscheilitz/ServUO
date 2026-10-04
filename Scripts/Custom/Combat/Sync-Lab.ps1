<#
.SYNOPSIS
    Mirrors this repo into an isolated shard copy and re-applies the lab overrides.

.DESCRIPTION
    A duel matrix must not run in the working tree. The tree's shard is somebody
    else's -- an RL trainer, an interactive session -- and two shards cannot share
    one Scripts.dll, one Saves directory or one port. So the sweeps run out of a
    mirror.

    The mirror is /MIR, which is the whole point and also the trap: it faithfully
    restores every lab-only setting to whatever main says. FastOnStartup is the
    one that costs hours. It is false in main on purpose -- a shard that
    compresses time the moment it loads is not one anybody wants to log into --
    and false in the mirror means an unattended batch runs at wall clock. A 15,840
    duel sweep is minutes compressed and most of a day not.

    So: mirror, then re-apply. Never mirror alone.

.PARAMETER Target
    Shard directory to mirror into. Created if absent.
#>
[CmdletBinding()]
param(
    [string]$Target = 'C:\localdocs\ServUO-duels'
)

$ErrorActionPreference = 'Stop'

$source = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path

if ($source -eq $Target) {
    throw "Source and target are the same directory: $source"
}

$running = Get-Process ServUO -ErrorAction SilentlyContinue |
           Where-Object { $_.Path -and $_.Path.StartsWith($Target, 'OrdinalIgnoreCase') }

if ($running) {
    throw "A shard is running out of $Target (pid $($running.Id -join ',')). Stop it first."
}

# Saves and Backups are excluded so the mirror keeps its own world: a lab shard
# that inherits the working tree's save inherits its characters, its spawn and
# its corruption. Logs are excluded so a sweep's results are not clobbered by the
# next sync. Scripts.dll is excluded because it is built here, not copied.
$excludeDirs = @('.git', '.githooks', '.vs', 'Logs', 'bin', 'obj', 'Saves', 'Backups', 'ml')
$excludeFiles = @('Scripts.dll', '_lab_run.log', '_lab_run.err.log', '_lab_stdin.tmp', '_runall.out')

Write-Host "sync: $source -> $Target" -ForegroundColor Cyan

& robocopy $source $Target /MIR /XD $excludeDirs /XF $excludeFiles /NFL /NDL /NJH /NP /R:1 /W:1 | Out-Null

if ($LASTEXITCODE -ge 8) {
    throw "robocopy failed with exit code $LASTEXITCODE"
}

# -- lab overrides, re-applied after every mirror -------------------------------

$cfg = Join-Path $Target 'Config\CombatLab.cfg'
$text = Get-Content $cfg -Raw

$overrides = @{
    # Compress time as soon as the world loads. AutoRun drains a batch and exits
    # with nobody there to type `set fast max`, so without this an unattended run
    # is a real-time run and the operator finds out hours later.
    'FastOnStartup' = 'true'
}

foreach ($key in $overrides.Keys) {
    $value = $overrides[$key]

    if ($text -notmatch "(?m)^$key=") {
        throw "$cfg has no $key= line to override; the config has moved."
    }

    $text = $text -replace "(?m)^$key=.*$", "$key=$value"
    Write-Host "  override $key=$value"
}

Set-Content -Path $cfg -Value $text -NoNewline -Encoding UTF8

Write-Host 'sync: done. Build the solution in the target before running a batch.' -ForegroundColor Green
