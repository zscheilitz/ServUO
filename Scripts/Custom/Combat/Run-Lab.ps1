<#
.SYNOPSIS
    Runs a CombatLab batch headlessly and prints the summary.

.DESCRIPTION
    Starts the shard with COMBATLAB_BATCH set, which makes CombatLab run that
    batch on ServerStarted and shut the process down when it drains. Results land
    in Logs/CombatLab as two CSVs: one row per trial and one row per cell.

    Do not pass -service. In that mode ServUO redirects the console to a file and
    blocks before ServerStarted ever fires; stdin redirected from $null is what
    actually makes an unattended run safe, because every interactive prompt in
    startup is a Console.ReadKey that returns immediately on a closed stdin.

.PARAMETER Batch
    Batch file to run, relative to the server root.

.PARAMETER TimeoutMinutes
    Give up and kill the shard after this long.

.EXAMPLE
    .\Scripts\Custom\Combat\Run-Lab.ps1 -Batch Config/CombatLabBatch.txt
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Batch,

    [int]$TimeoutMinutes = 30
)

$ErrorActionPreference = 'Stop'

$root = Resolve-Path (Join-Path $PSScriptRoot '..\..\..')
Set-Location $root

if (-not (Test-Path $Batch)) {
    throw "Batch file not found: $Batch"
}

# Scoped to THIS shard directory on purpose. An isolated lab copy runs its own
# port and its own save, so a shard running out of a different directory is not a
# conflict -- and refusing to start because of one would make the copy pointless.
$mine = Get-Process ServUO -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and (Split-Path $_.Path -Parent) -eq $root.Path }

if ($mine) {
    throw "ServUO is already running from $($root.Path) (pid $($mine.Id -join ',')). Stop it first."
}

$log = Join-Path $root '_lab_run.log'
Remove-Item $log -ErrorAction SilentlyContinue

Write-Host "CombatLab: running $Batch" -ForegroundColor Cyan

$env:COMBATLAB_BATCH = $Batch
try {
    # An empty real file, not 'NUL'. Start-Process resolves the redirect target as
    # a path relative to the working directory, so the device name lands as
    # <root>\NUL and throws FileNotFoundException. An empty file reaches EOF on the
    # first read, which is the property that actually matters: every interactive
    # prompt in startup is a Console.ReadKey that must return immediately.
    $nullIn = Join-Path $root '_lab_stdin.tmp'
    Set-Content -Path $nullIn -Value ([string]::Empty) -NoNewline -Encoding Ascii

    $proc = Start-Process -FilePath (Join-Path $root 'ServUO.exe') `
                          -WorkingDirectory $root `
                          -RedirectStandardOutput $log `
                          -RedirectStandardError (Join-Path $root '_lab_run.err.log') `
                          -RedirectStandardInput $nullIn `
                          -NoNewWindow -PassThru

    if (-not $proc.WaitForExit($TimeoutMinutes * 60 * 1000)) {
        Write-Warning "Timed out after $TimeoutMinutes minute(s); killing the shard."
        $proc | Stop-Process -Force
    }
}
finally {
    Remove-Item Env:\COMBATLAB_BATCH -ErrorAction SilentlyContinue
}

Get-Content $log | Select-String -Pattern 'CombatLab|^foe ' -SimpleMatch:$false

$newest = Get-ChildItem (Join-Path $root 'Logs\CombatLab') -Filter '*-summary.csv' -ErrorAction SilentlyContinue |
          Sort-Object LastWriteTime -Descending | Select-Object -First 1

if ($newest) {
    Write-Host ''
    Write-Host "Summary: $($newest.FullName)" -ForegroundColor Green
}
else {
    Write-Warning 'No summary CSV was produced. Check the log above.'
}
