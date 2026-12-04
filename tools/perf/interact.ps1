# Starts Termyn over a seeded profile, pages and steps through its outline a frame apart, brings the
# quick-add box up and puts it away a number of times, then closes it and reports what the
# performance trace recorded of each.
#
# The box is asked for the way a second launch with --quick-add asks for it. That ends in the same
# call the hotkey does, and the profile copy can't take the hotkey while the everyday copy holds it.
# The time is from the request reaching the window to the box being painted.
#
#   pwsh tools/perf/interact.ps1 -Exe <publish>\Termyn.exe -Profile <folder> [-Steps 100] [-Summons 21]
param(
    [Parameter(Mandatory)] [string] $Exe,
    [Parameter(Mandatory)] [string] $Profile,
    [int] $Steps = 100,
    [int] $Summons = 21
)

$ErrorActionPreference = 'Stop'
$env:TERMYN_PROFILE = $Profile
$env:TERMYN_PERF_TRACE = '1'
$env:HTTPS_PROXY = 'http://127.0.0.1:9'
$env:HTTP_PROXY = 'http://127.0.0.1:9'
$env:NO_PROXY = ''

Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class Win {
    public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);

    public static List<IntPtr> Shown(uint pid) {
        var found = new List<IntPtr>();
        EnumWindows((h, _) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h)) found.Add(h); return true; }, IntPtr.Zero);
        return found;
    }

    public static List<IntPtr> Children(IntPtr parent, string cls) {
        var found = new List<IntPtr>();
        EnumChildWindows(parent, (h, _) => { var b = new StringBuilder(256); GetClassName(h, b, 256); if (b.ToString().Contains(cls)) found.Add(h); return true; }, IntPtr.Zero);
        return found;
    }

    public static string Title(IntPtr h) { var b = new StringBuilder(256); GetWindowText(h, b, 256); return b.ToString(); }

    public static string Class(IntPtr h) { var b = new StringBuilder(256); GetClassName(h, b, 256); return b.ToString(); }
}
"@

$exePath = (Resolve-Path $Exe).Path
$logs = Join-Path $Profile 'logs'
$started = Join-Path $logs 'startup.log'
$before = if (Test-Path $started) { @(Get-Content $started).Count } else { 0 }
foreach ($old in 'times.log', 'quickadd.log') { Remove-Item (Join-Path $logs $old) -ErrorAction SilentlyContinue }

$proc = Start-Process -FilePath $exePath -PassThru
$deadline = (Get-Date).AddSeconds(20)
while (-not (Test-Path $started) -or @(Get-Content $started).Count -le $before) {
    if ((Get-Date) -gt $deadline -or $proc.HasExited) {
        if (-not $proc.HasExited) { $proc.Kill() }
        throw "$Exe wrote no start to $started. Is it a build with the performance trace?"
    }
    Start-Sleep -Milliseconds 100
}
Start-Sleep -Seconds 2

$main = [Win]::Shown([uint32]$proc.Id) | Where-Object { [Win]::Title($_) -eq 'Termyn' } | Select-Object -First 1
$outline = [Win]::Children($main, 'SysListView32') | Select-Object -First 1

# Down a page at a time and back, then a line at a time, a frame apart. A page redraws every row
# showing, as dragging the scroll bar does; a line is what the wheel does, three to a notch.
$WmVScroll = 0x115
foreach ($code in 3, 2, 1, 0) {
    for ($i = 0; $i -lt $Steps; $i++) {
        [void][Win]::SendMessage($outline, $WmVScroll, [IntPtr]$code, [IntPtr]::Zero)
        Start-Sleep -Milliseconds 16
    }
}

for ($i = 0; $i -lt $Summons; $i++) {
    Start-Process -FilePath $exePath -ArgumentList '--quick-add' -Wait
    Start-Sleep -Milliseconds 400

    # Put away with Escape, as the user would, so the next one comes up from hidden. The box is the
    # form other than the main window with a text field in it, not a tooltip or a message box.
    $box = [Win]::Shown([uint32]$proc.Id) |
        Where-Object { $_ -ne $main -and [Win]::Class($_).StartsWith('WindowsForms') -and [Win]::Children($_, '.Edit.').Count } |
        Select-Object -First 1
    if ($box) { [void][Win]::PostMessage($box, 0x100, [IntPtr]0x1B, [IntPtr]::Zero) }
    else { Write-Warning "The quick-add box wasn't found to put away, summons $($i + 1) of $Summons" }
    Start-Sleep -Milliseconds 400
}

[void]$proc.CloseMainWindow()
if (-not $proc.WaitForExit(10000)) { $proc.Kill() }

Get-Content (Join-Path $logs 'times.log') -ErrorAction SilentlyContinue | ForEach-Object { ($_ -split "`t", 2)[1] }

$times = @(Get-Content (Join-Path $logs 'quickadd.log') -ErrorAction SilentlyContinue |
    ForEach-Object { [double](($_ -split "`t")[1] -replace 'ms', '') }) | Sort-Object
if ($times.Count) {
    $at = { param($q) $times[[math]::Min($times.Count - 1, [math]::Ceiling($q * $times.Count) - 1)] }
    Write-Host ("quick-add: n={0} median={1} p95={2} max={3} (ms)" -f $times.Count, (& $at 0.5), (& $at 0.95), $times[-1])
}
