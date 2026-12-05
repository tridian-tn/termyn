# Starts Termyn over a seeded profile again and again and reports how long each start took to become
# interactive, from the line the performance trace writes. Given a second build and profile, it
# alternates the two start by start, so both see the same noise from whatever else the machine is
# doing. The first start of each is a warm-up and left out, as the budget says.
#
# The first sync goes through HTTPS_PROXY to a closed port on this machine, so nothing reaches
# Todoist. Each copy runs over its own profile, so the everyday copy and its account are left alone.
#
#   pwsh tools/perf/coldstart.ps1 -Exe <publish>\Termyn.exe -Profile <folder> [-Runs 31] [-Affinity F]
#       [-CompareExe <other publish>\Termyn.exe -CompareProfile <other folder>]
#
# -Affinity is a hex mask of the logical processors to run on, as `start /affinity` takes it.
param(
    [Parameter(Mandatory)] [string] $Exe,
    [Parameter(Mandatory)] [string] $Profile,
    [string] $CompareExe = '',
    [string] $CompareProfile = '',
    [int] $Runs = 31,
    [string] $Affinity = ''
)

$ErrorActionPreference = 'Stop'
$env:TERMYN_PERF_TRACE = '1'
$env:HTTPS_PROXY = 'http://127.0.0.1:9'
$env:HTTP_PROXY = 'http://127.0.0.1:9'
$env:NO_PROXY = ''

function Start-Once([string] $exe, [string] $folder) {
    $env:TERMYN_PROFILE = $folder
    $log = Join-Path $folder 'logs\startup.log'
    $exePath = (Resolve-Path $exe).Path
    $before = if (Test-Path $log) { @(Get-Content $log).Count } else { 0 }

    # What's already running, so only the copy this starts is closed afterwards: through `start`
    # its id isn't known, and an everyday copy may be running from the same build.
    $running = @(Get-Process Termyn -ErrorAction SilentlyContinue | ForEach-Object Id)

    if ($Affinity) {
        # Through Start-Process, and waited on alone: a plain `cmd /c start` hands the new process
        # this function's output pipe, and Start-Process -Wait waits for its children as well, and
        # either way this would wait for Termyn to close.
        Start-Process -FilePath cmd.exe -ArgumentList "/c start `"`" /affinity $Affinity `"$exePath`"" -WindowStyle Hidden -PassThru |
            ForEach-Object { $_.WaitForExit() }
    } else {
        Start-Process -FilePath $exePath | Out-Null
    }

    $deadline = (Get-Date).AddSeconds(20)
    $line = $null
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $log) {
            $lines = @(Get-Content $log)
            if ($lines.Count -gt $before) { $line = $lines[-1]; break }
        }
        Start-Sleep -Milliseconds 50
    }

    # Left a moment for what follows the first paint, then closed as a user would.
    Start-Sleep -Milliseconds 700
    foreach ($p in @(Get-Process Termyn -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exePath -and $_.Id -notin $running })) {
        [void]$p.CloseMainWindow()
        if (-not $p.WaitForExit(10000)) { $p.Kill() }
    }
    Start-Sleep -Milliseconds 1200

    if (-not $line) { Write-Warning "$exe wrote no trace"; return $null }
    return [int](($line -split "`t")[1] -replace '[^0-9]', '')
}

function Report([string] $name, $times) {
    if (-not $times.Count) { Write-Warning "$name had no start that wrote a trace"; return }

    $sorted = @($times | Sort-Object)
    $n = $sorted.Count
    $at = { param($q) $sorted[[math]::Min($n - 1, [math]::Ceiling($q * $n) - 1)] }
    Write-Host ("{0}: n={1} median={2} p90={3} p95={4} max={5} (ms)" -f $name, $n, (& $at 0.5), (& $at 0.9), (& $at 0.95), $sorted[-1])
    Write-Host ('   ' + ($sorted -join ' '))
}

$first = @()
$second = @()
for ($i = 0; $i -lt $Runs; $i++) {
    $a = Start-Once $Exe $Profile
    $b = if ($CompareExe) { Start-Once $CompareExe $CompareProfile } else { $null }
    if ($i -eq 0) { continue }
    if ($a) { $first += $a }
    if ($b) { $second += $b }
}

Report $Exe $first
if ($CompareExe) { Report $CompareExe $second }
