<#
.SYNOPSIS
  A/B FPS benchmark: records frame times in a game with the automation's parts switched on and off, then compares them.

.DESCRIPTION
  Uses Intel PresentMon (tools\PresentMon.exe) to log every frame. A suite runs each condition for -Seconds
  (default 60), in a mirrored order (A B C D, D C B A) so warm-up and heat even out. The script switches the
  conditions itself while you stay in the game. You hear what's next ("Run 3 of 8: OBS off"); go to the same spot,
  press the hotkey (F10), play the same way for 60 s, and a beep tells you it's done.

  Conditions:
    full     tray app + OBS replay buffer + 4000 Hz   (how you normally play)
    1k       tray app + OBS + 1000 Hz                 (full vs 1k     = cost of 4000 Hz polling)
    no-obs   tray app + 4000 Hz, OBS closed           (full vs no-obs = cost of OBS)
    no-tray  OBS + 4000 Hz, tray app closed           (full vs no-tray = cost of the tray app itself)
    off      nothing: tray app and OBS closed, 1000 Hz (full vs off   = total cost)

  At the end (or if you press Ctrl+C) everything is put back the way it normally is during a game.

.EXAMPLE
  .\Benchmark.ps1
  Start a game first. Runs full, 1k, no-obs, off and back again (8 x 60 s).

.EXAMPLE
  .\Benchmark.ps1 -Conditions full,off -Rounds 3 -Seconds 90

.EXAMPLE
  .\Benchmark.ps1 -Label baseline
  One capture of whatever is running right now; nothing is switched.

.EXAMPLE
  .\Benchmark.ps1 -Report
  Compare the runs of the latest session (or -Session <folder name> for an older one).
#>
[CmdletBinding(DefaultParameterSetName = 'Suite')]
param(
    [Parameter(ParameterSetName = 'Suite')][string[]]$Conditions = @('no-obs', 'full', '1k', 'off'),
    [Parameter(ParameterSetName = 'Suite')][int]$Rounds = 2,
    [Parameter(ParameterSetName = 'Single', Mandatory = $true)][string]$Label,
    [Parameter(ParameterSetName = 'Report', Mandatory = $true)][switch]$Report,
    [Parameter(ParameterSetName = 'Report')][string]$Session,
    [Parameter(ParameterSetName = 'Suite')][Parameter(ParameterSetName = 'Single')][string]$Game,
    [Parameter(ParameterSetName = 'Suite')][Parameter(ParameterSetName = 'Single')][int]$Seconds = 60,
    [Parameter(ParameterSetName = 'Suite')][Parameter(ParameterSetName = 'Single')][string]$Hotkey = 'F10',
    [Parameter(ParameterSetName = 'Suite')][Parameter(ParameterSetName = 'Single')][switch]$Quiet
)

$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot
$BenchDir = Join-Path $Root 'bench'
$Inv = [Globalization.CultureInfo]::InvariantCulture

# ------------------------------------------------------------------ elevation
# PresentMon has to run as admin to see the hotkey while an admin-level game (VALORANT) is in front, and stopping
# the tray app / OBS (both run as admin) needs it too.
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $Report -and -not $isAdmin) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-NoExit', '-File', "`"$PSCommandPath`"")
    foreach ($kv in $PSBoundParameters.GetEnumerator()) {
        if ($kv.Value -is [switch]) { if ($kv.Value) { $argList += "-$($kv.Key)" } }
        else { $argList += "-$($kv.Key)"; $argList += "`"$((@($kv.Value)) -join ',')`"" }
    }
    Write-Host 'Restarting as administrator (approve the prompt)...'
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argList
    return
}

# ------------------------------------------------------------------ settings (from GamingAutomation.ini)
function Read-Config {
    $c = @{ GameFolder = @(); IgnoreFolder = @(); GameProcess = @(); IgnorePattern = 'crash|report'; ObsProcess = 'obs64'
            ObsTask = 'GamingAutomation - OBS'; GameSettleSeconds = 20; PollSeconds = 5; GameRate = 4000; IdleRate = 1000 }
    $ini = Join-Path $Root 'GamingAutomation.ini'
    if (-not (Test-Path $ini)) { return $c }
    foreach ($line in Get-Content $ini) {
        $t = $line.Trim()
        if ($t -eq '' -or $t.StartsWith(';') -or $t.StartsWith('#') -or $t.IndexOf('=') -lt 1) { continue }
        $k = $t.Substring(0, $t.IndexOf('=')).Trim(); $v = [Environment]::ExpandEnvironmentVariables($t.Substring($t.IndexOf('=') + 1).Trim())
        if ($k -in 'GameFolder', 'IgnoreFolder', 'GameProcess') { if ($v) { $c[$k] += $v } }
        elseif ($k -in 'GameSettleSeconds', 'PollSeconds', 'GameRate', 'IdleRate') { $c[$k] = [int]$v }
        elseif ($k -in 'IgnorePattern', 'ObsProcess', 'ObsTask') { if ($v) { $c[$k] = $v } }
    }
    return $c
}
$cfg = Read-Config
$TrayTask = 'GamingAutomation - Tray'
$TrayProcess = 'GamingAutomation'
$Exe = Join-Path $Root 'GamingAutomation.exe'
$AppLog = Join-Path $Root 'GamingAutomation.log'
$SentinelDir = Join-Path $env:APPDATA 'obs-studio\.sentinel'
$ObsLogDir = Join-Path $env:APPDATA 'obs-studio\logs'

# ------------------------------------------------------------------ frame time statistics
function Get-RunStats([string]$csv, [string]$gameExe) {
    if (-not (Test-Path $csv)) { return $null }
    $rows = @(Import-Csv $csv | Where-Object { $_.Application -eq $gameExe -or -not $gameExe })
    if ($rows.Count -lt 10) { return $null }
    # A game can present on more than one swap chain (launcher overlay, etc.): use the busiest one.
    $rows = @(($rows | Group-Object SwapChainAddress | Sort-Object Count -Descending | Select-Object -First 1).Group)
    $ft = New-Object System.Collections.Generic.List[double]
    $gpu = 0.0; $gpuN = 0
    for ($i = 1; $i -lt $rows.Count; $i++) {   # the first frame's interval reaches back before the capture
        $d = 0.0
        if ([double]::TryParse($rows[$i].MsBetweenPresents, [Globalization.NumberStyles]::Float, $Inv, [ref]$d) -and $d -gt 0) {
            $ft.Add($d)
            $g = 0.0
            if ([double]::TryParse($rows[$i].MsGPUBusy, [Globalization.NumberStyles]::Float, $Inv, [ref]$g)) { $gpu += $g; $gpuN++ }
        }
    }
    if ($ft.Count -lt 10) { return $null }
    $sum = 0.0; foreach ($x in $ft) { $sum += $x }
    $sorted = $ft.ToArray(); [Array]::Sort($sorted)
    $n = $sorted.Length
    $median = $sorted[[int][Math]::Floor($n / 2)]
    $p99 = $sorted[[Math]::Min($n - 1, [int][Math]::Ceiling($n * 0.99) - 1)]
    $p999 = $sorted[[Math]::Min($n - 1, [int][Math]::Ceiling($n * 0.999) - 1)]
    $stutters = 0; foreach ($x in $ft) { if ($x -gt 2.5 * $median -and $x -gt 8) { $stutters++ } }
    [pscustomobject]@{
        Frames   = $n
        Seconds  = $sum / 1000
        AvgFps   = $n * 1000 / $sum
        Low1     = 1000 / $p99      # "1% low": FPS at the 99th-percentile frame time
        Low01    = 1000 / $p999     # "0.1% low"
        Stutters = $stutters        # frames over 2.5x the median frame time
        GpuBusy  = if ($gpuN -gt 0) { 100 * $gpu / $sum } else { $null }   # ~95-100 % = GPU-bound
    }
}

function Show-Report([string]$dir) {
    $runs = @()
    foreach ($meta in Get-ChildItem $dir -Filter '*.json' | Sort-Object Name) {
        $m = Get-Content $meta.FullName -Raw | ConvertFrom-Json
        $s = Get-RunStats ([IO.Path]::ChangeExtension($meta.FullName, '.csv')) $m.GameExe
        if ($s) { $runs += [pscustomobject]@{ Run = $meta.BaseName; Label = $m.Label; Polling = $m.PollingHz; Obs = $m.ObsRunning; Tray = $m.TrayRunning; Stats = $s } }
    }
    if ($runs.Count -eq 0) { Write-Host "No finished runs in $dir"; return }
    Write-Host ''
    Write-Host "Session: $(Split-Path $dir -Leaf)" -ForegroundColor Cyan
    $runs | ForEach-Object {
        [pscustomobject]@{
            Run = $_.Run; Tray = $_.Tray; OBS = $_.Obs; Hz = $_.Polling
            'Avg FPS' = '{0:N1}' -f $_.Stats.AvgFps; '1% low' = '{0:N1}' -f $_.Stats.Low1; '0.1% low' = '{0:N1}' -f $_.Stats.Low01
            Stutters = $_.Stats.Stutters; 'GPU busy' = if ($_.Stats.GpuBusy -ne $null) { '{0:N0}%' -f $_.Stats.GpuBusy } else { '' }
            Secs = '{0:N0}' -f $_.Stats.Seconds
        }
    } | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

    $groups = @($runs | Group-Object Label)
    $sum = foreach ($g in $groups) {
        $avg = @($g.Group | ForEach-Object { $_.Stats.AvgFps }); $low = @($g.Group | ForEach-Object { $_.Stats.Low1 })
        [pscustomobject]@{
            Label = $g.Name; Runs = $g.Count
            AvgFps = ($avg | Measure-Object -Average).Average; AvgMin = ($avg | Measure-Object -Minimum).Minimum; AvgMax = ($avg | Measure-Object -Maximum).Maximum
            Low1 = ($low | Measure-Object -Average).Average; LowMin = ($low | Measure-Object -Minimum).Minimum; LowMax = ($low | Measure-Object -Maximum).Maximum
        }
    }
    $base = $sum | Where-Object Label -eq 'off' | Select-Object -First 1
    if (-not $base) { $base = $sum | Select-Object -First 1 }
    # Run-to-run noise: the biggest spread seen between repeats of the same condition (at least 1 %).
    $noiseAvg = [Math]::Max(1.0, (($sum | Where-Object Runs -gt 1 | ForEach-Object { 100 * ($_.AvgMax - $_.AvgMin) / $_.AvgFps }) + 0 | Measure-Object -Maximum).Maximum)
    $noiseLow = [Math]::Max(2.0, (($sum | Where-Object Runs -gt 1 | ForEach-Object { 100 * ($_.LowMax - $_.LowMin) / $_.Low1 }) + 0 | Measure-Object -Maximum).Maximum)

    Write-Host "Per condition, compared with '$($base.Label)':" -ForegroundColor Cyan
    $sum | ForEach-Object {
        $dA = 100 * ($_.AvgFps - $base.AvgFps) / $base.AvgFps; $dL = 100 * ($_.Low1 - $base.Low1) / $base.Low1
        [pscustomobject]@{
            Condition = $_.Label; Runs = $_.Runs
            'Avg FPS' = '{0:N1}' -f $_.AvgFps; 'Avg diff' = if ($_ -eq $base) { '-' } else { '{0:+0.0;-0.0}%{1}' -f $dA, $(if ([Math]::Abs($dA) -lt $noiseAvg) { ' (noise)' } else { '' }) }
            '1% low' = '{0:N1}' -f $_.Low1; '1% low diff' = if ($_ -eq $base) { '-' } else { '{0:+0.0;-0.0}%{1}' -f $dL, $(if ([Math]::Abs($dL) -lt $noiseLow) { ' (noise)' } else { '' }) }
        }
    } | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
    Write-Host ("'(noise)' = smaller than the run-to-run spread between repeats of the same condition (avg {0:N1} %, 1% low {1:N1} %)." -f $noiseAvg, $noiseLow) -ForegroundColor DarkGray
    Write-Host "GPU busy near 100 % means the GPU is the limit; well below means the CPU (or a frame cap) is." -ForegroundColor DarkGray
}

if ($Report) {
    if (-not (Test-Path $BenchDir)) { Write-Host 'No benchmark results yet (bench\ is empty).'; return }
    $dir = if ($Session) { Join-Path $BenchDir $Session } else { (Get-ChildItem $BenchDir -Directory | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName }
    if (-not $dir -or -not (Test-Path $dir)) { Write-Host "Session not found. Available: $((Get-ChildItem $BenchDir -Directory).Name -join ', ')"; return }
    Show-Report $dir
    return
}

# ------------------------------------------------------------------ voice + beeps (you're in the game, not looking at this window)
$speech = $null
if (-not $Quiet) {
    try { Add-Type -AssemblyName System.Speech; $speech = New-Object System.Speech.Synthesis.SpeechSynthesizer; $speech.Volume = 70; $speech.Rate = 1 } catch { }
}
function Say([string]$text) {
    Write-Host ("[{0:HH:mm:ss}] {1}" -f (Get-Date), $text) -ForegroundColor Yellow
    if ($speech) { try { $speech.Speak($text) } catch { } }
}
# Short tones as WAV through the normal audio output (like the tray app's chimes). [Console]::Beep isn't heard on
# most PCs now: it goes to a legacy beep device, not your headset.
$chimeVolume = 0.25
try { $line = Select-String -Path (Join-Path $Root 'GamingAutomation.ini') -Pattern '^\s*ChimeVolume\s*=\s*([\d.]+)' | Select-Object -First 1
      if ($line) { $chimeVolume = [double]::Parse($line.Matches[0].Groups[1].Value, $Inv) } } catch { }
function New-ToneWav([int[]]$notes) {
    $rate = 44100; $len = [int]($rate * 0.13); $gap = [int]($rate * 0.03); $fade = 400
    $count = ($len + $gap) * $notes.Count
    $buf = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter($buf)
    $w.Write([Text.Encoding]::ASCII.GetBytes('RIFF')); $w.Write([int](36 + $count * 2)); $w.Write([Text.Encoding]::ASCII.GetBytes('WAVEfmt '))
    $w.Write([int]16); $w.Write([int16]1); $w.Write([int16]1); $w.Write([int]$rate); $w.Write([int]($rate * 2)); $w.Write([int16]2); $w.Write([int16]16)
    $w.Write([Text.Encoding]::ASCII.GetBytes('data')); $w.Write([int]($count * 2))
    $amp = 32767 * [Math]::Min(1.0, [Math]::Max(0.0, $chimeVolume))
    foreach ($f in $notes) {
        $k = 2 * [Math]::PI * $f / $rate
        for ($i = 0; $i -lt $len; $i++) { $env = [Math]::Min(1.0, [Math]::Min($i, $len - $i) / $fade); $w.Write([int16]([Math]::Sin($k * $i) * $amp * $env)) }
        for ($i = 0; $i -lt $gap; $i++) { $w.Write([int16]0) }
    }
    $w.Flush(); return $buf.ToArray()
}
$Tones = @{}
function Beep([int[]]$notes) {
    $key = $notes -join ','
    try {
        if (-not $Tones.ContainsKey($key)) { $Tones[$key] = New-ToneWav $notes }
        $player = New-Object Media.SoundPlayer (New-Object IO.MemoryStream (, $Tones[$key]))
        $player.PlaySync(); $player.Dispose()
    } catch { }
}
function Info([string]$text) { Write-Host ("[{0:HH:mm:ss}] {1}" -f (Get-Date), $text) }

# ------------------------------------------------------------------ PresentMon
$PresentMon = Join-Path $Root 'tools\PresentMon.exe'
if (-not (Test-Path $PresentMon)) {
    $onPath = Get-Command PresentMon.exe -ErrorAction SilentlyContinue
    if ($onPath) { $PresentMon = $onPath.Source }
    else { throw 'PresentMon.exe not found. Download PresentMon-<version>-x64.exe from https://github.com/GameTechDev/PresentMon/releases and save it as tools\PresentMon.exe' }
}

# ------------------------------------------------------------------ hotkey (polled, like the tray app's ExitLag key; works over
# an admin-level game because this script runs as admin)
Add-Type -Namespace BenchNative -Name Keys -MemberDefinition '[DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);'
function ConvertTo-Keys([string]$spec) {
    $named = @{ CTRL = 0x11; CONTROL = 0x11; ALT = 0x12; SHIFT = 0x10; SCROLLLOCK = 0x91; PAUSE = 0x13; INSERT = 0x2D; HOME = 0x24; END = 0x23
                PAGEUP = 0x21; PAGEDOWN = 0x22; DELETE = 0x2E; SPACE = 0x20 }
    $keys = @()
    foreach ($part in ($spec.ToUpperInvariant() -split '\+')) {
        $t = $part.Trim()
        if ($named.ContainsKey($t)) { $keys += $named[$t] }
        elseif ($t -match '^F(\d{1,2})$' -and [int]$matches[1] -ge 1 -and [int]$matches[1] -le 24) { $keys += 0x6F + [int]$matches[1] }
        elseif ($t -match '^[A-Z0-9]$') { $keys += [int][char]$t }
        else { throw "Can't read hotkey '$spec' (use e.g. F10, CTRL+F10, SCROLLLOCK)." }
    }
    return $keys
}
$HotkeyVks = ConvertTo-Keys $Hotkey
function Test-HotkeyDown { foreach ($vk in $HotkeyVks) { if (([BenchNative.Keys]::GetAsyncKeyState($vk) -band 0x8000) -eq 0) { return $false } }; return $true }
# Waits for a fresh press (not a key still held from before). False if the game closes meanwhile.
function Wait-Hotkey([string]$gameName) {
    $wasDown = Test-HotkeyDown; $nextCheck = (Get-Date).AddSeconds(2)
    while ($true) {
        $down = Test-HotkeyDown
        if ($down -and -not $wasDown) { return $true }
        $wasDown = $down
        if ((Get-Date) -gt $nextCheck) { if (-not (Test-GameRunning $gameName)) { return $false }; $nextCheck = (Get-Date).AddSeconds(2) }
        Start-Sleep -Milliseconds 25
    }
}

# ------------------------------------------------------------------ game detection (same rules as the tray app)
function Find-Game {
    $procs = Get-Process
    foreach ($p in $procs) { if ($cfg.GameProcess -contains $p.ProcessName) { return $p.ProcessName } }
    foreach ($p in $procs) {
        if ($p.ProcessName -match $cfg.IgnorePattern) { continue }
        $path = $null; try { $path = $p.Path } catch { }
        if (-not $path) { continue }
        if (@($cfg.IgnoreFolder | Where-Object { $path.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }).Count) { continue }
        if (@($cfg.GameFolder | Where-Object { $path.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }).Count) { return $p.ProcessName }
    }
    return $null
}
function Test-GameRunning([string]$name) { return [bool](Get-Process -Name $name -ErrorAction SilentlyContinue) }

# ------------------------------------------------------------------ switching the parts on and off
function Test-Tray { return [bool](Get-Process -Name $TrayProcess -ErrorAction SilentlyContinue) }
function Test-Obs { return [bool](Get-Process -Name $cfg.ObsProcess -ErrorAction SilentlyContinue) }

function Stop-Tray {
    Info 'closing the tray app'
    schtasks /End /TN $TrayTask 2>$null | Out-Null
    Get-Process -Name $TrayProcess -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    $until = (Get-Date).AddSeconds(10); while ((Test-Tray) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 300 }
}

function Start-Tray {
    Info 'starting the tray app'
    schtasks /Run /TN $TrayTask | Out-Null
    $until = (Get-Date).AddSeconds(15); while (-not (Test-Tray) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 300 }
    if (-not (Test-Tray)) { throw "The tray app didn't start (scheduled task '$TrayTask')." }
}

# OBS is killed rather than closed (it sits in the tray, so there's no window to close). Its "still running" marker is
# deleted right after, so the tray app logs "OBS closed" instead of treating it as a crash and restarting it.
function Stop-Obs {
    Info 'closing OBS'
    Get-Process -Name $cfg.ObsProcess, 'obs-ffmpeg-mux' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    $until = (Get-Date).AddSeconds(10); while ((Test-Obs) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 200 }
    Remove-Item (Join-Path $SentinelDir 'run_*') -Force -ErrorAction SilentlyContinue
}

# Starts OBS through its scheduled task (as admin, replay buffer on) and waits for the replay buffer, checking that the
# NVIDIA encoder loaded, like the tray app does.
function Start-Obs {
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        Info 'starting OBS'
        Remove-Item (Join-Path $SentinelDir 'run_*') -Force -ErrorAction SilentlyContinue
        $t0 = Get-Date
        schtasks /Run /TN $cfg.ObsTask | Out-Null
        $until = $t0.AddSeconds(75); $state = 'unknown'
        while ((Get-Date) -lt $until) {
            Start-Sleep -Seconds 2
            $log = Get-ChildItem $ObsLogDir -Filter '*.txt' -ErrorAction SilentlyContinue | Where-Object { $_.CreationTime -ge $t0.AddSeconds(-5) } | Sort-Object CreationTime -Descending | Select-Object -First 1
            if (-not $log) { continue }
            $text = ''
            try { $fs = [IO.File]::Open($log.FullName, 'Open', 'Read', 'ReadWrite, Delete'); $r = New-Object IO.StreamReader($fs); $text = $r.ReadToEnd(); $r.Close() } catch { continue }
            if ($text -match "Failed to initialize module 'obs-nvenc.dll'|NVENC not supported") { $state = 'nvenc-failed'; break }
            if ($text -match '==== Replay Buffer Start') { $state = 'ok'; break }
        }
        if ($state -eq 'ok') { Info 'OBS replay buffer is running'; return $true }
        if ($state -eq 'nvenc-failed' -and $attempt -lt 2) { Info 'OBS failed to load NVENC, retrying'; Stop-Obs; Start-Sleep -Seconds 10; continue }
        Say 'Warning: O B S started but its replay buffer is not confirmed running.'
        return $false
    }
}

function Invoke-Polling([string]$arg) {
    if (-not (Test-Path $Exe)) { return 99 }
    $p = Start-Process $Exe -ArgumentList 'polling', $arg -Wait -PassThru -WindowStyle Hidden
    return $p.ExitCode
}
function Get-Polling {
    if ((Invoke-Polling 'get') -ne 0) { return $null }
    $line = Select-String -Path $AppLog -Pattern 'polling \(cli\): ' -ErrorAction SilentlyContinue | Select-Object -Last 1
    if ($line -and $line.Line -match '(\d+) Hz') { return [int]$matches[1] }
    return $null
}
function Set-Polling([int]$hz) {
    for ($i = 0; $i -lt 10; $i++) {
        if ((Invoke-Polling "$hz") -eq 0) { break }
        Start-Sleep -Seconds 1   # mouse asleep or busy: move the mouse
    }
    $now = Get-Polling
    if ($now -ne $hz) { Say "Warning: could not set the mouse to $hz hertz." }
    return $now
}

$Wanted = @{
    'full'    = @{ Tray = $true; Obs = $true; Hz = $cfg.GameRate; Say = 'everything on' }
    '1k'      = @{ Tray = $true; Obs = $true; Hz = $cfg.IdleRate; Say = "mouse at $($cfg.IdleRate) hertz" }
    'no-obs'  = @{ Tray = $true; Obs = $false; Hz = $cfg.GameRate; Say = 'O B S off' }
    'no-tray' = @{ Tray = $false; Obs = $true; Hz = $cfg.GameRate; Say = 'tray app off' }
    'off'     = @{ Tray = $false; Obs = $false; Hz = $cfg.IdleRate; Say = 'everything off' }
}

function Set-Condition([string]$name) {
    $w = $Wanted[$name]
    $trayStarted = $false; $obsStarted = $false
    if (-not $w.Tray -and (Test-Tray)) { Stop-Tray }
    if (-not $w.Obs -and (Test-Obs)) { Stop-Obs }
    if ($w.Obs -and -not (Test-Obs)) { [void](Start-Obs); $obsStarted = $true }
    if ($w.Tray -and -not (Test-Tray)) {
        Start-Tray; $trayStarted = $true
        # A freshly started tray app sees the game as "just launched": it starts OBS if it isn't running and sets the
        # mouse to GameRate once the game has settled. Let that happen first, then set what this condition needs.
        $wait = $cfg.GameSettleSeconds + $cfg.PollSeconds + 5
        Info "waiting $wait s for the tray app to settle"
        Start-Sleep -Seconds $wait
        if (-not $w.Obs -and (Test-Obs)) { Start-Sleep -Seconds 10; Stop-Obs }
    }
    $hz = if ($w.Hz) { Set-Polling $w.Hz } else { Get-Polling }
    if ($obsStarted -and -not $trayStarted) { Start-Sleep -Seconds 10 }   # let OBS hook the game and switch scenes
    else { Start-Sleep -Seconds 3 }
    return $hz
}

# ------------------------------------------------------------------ one recorded run
function Invoke-Run([string]$dir, [string]$file, [string]$label, [string]$gameName) {
    $csv = Join-Path $dir "$file.csv"
    $state = [ordered]@{
        Label = $label; Game = $gameName; GameExe = "$gameName.exe"; Started = (Get-Date).ToString('s')
        TrayRunning = (Test-Tray); ObsRunning = (Test-Obs); PollingHz = (Get-Polling); Seconds = $Seconds
        Computer = $env:COMPUTERNAME
    }
    # The script watches the hotkey itself (not PresentMon's --hotkey, where a second press stops the run early and
    # then waits for yet another press). Presses during a run are ignored.
    if (-not (Wait-Hotkey $gameName)) { return $null }
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = $PresentMon
    $psi.Arguments = ('--process_name "{0}.exe" --output_file "{1}" --timed {2} --terminate_after_timed --terminate_on_proc_exit ' +
                      '--no_console_stats --session_name GamingAutomationBench --stop_existing_session') -f $gameName, $csv, $Seconds
    $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.CreateNoWindow = $true
    $p = [Diagnostics.Process]::Start($psi)
    $outTask = $p.StandardOutput.ReadToEndAsync(); $errTask = $p.StandardError.ReadToEndAsync()
    # PresentMon's output only arrives when it exits, so the start of recording is spotted by its CSV appearing
    # (about a second after the key press, while its trace session starts).
    $recording = $false
    while (-not $p.HasExited) {
        if (-not $recording -and (Get-ChildItem $dir -Filter "$file*.csv" -ErrorAction SilentlyContinue)) {
            $recording = $true; Beep 880, 1320; Info "recording $Seconds s..."
        }
        Start-Sleep -Milliseconds 100
    }
    $p.WaitForExit()
    $made = Get-ChildItem $dir -Filter "$file*.csv" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $made) {
        $msg = ($outTask.Result + $errTask.Result).Trim()
        if ($msg) { Write-Host $msg -ForegroundColor DarkGray }
        return $null
    }
    Beep 1320, 880
    if ($made.FullName -ne $csv) { Move-Item $made.FullName $csv -Force }
    $state | ConvertTo-Json | Set-Content (Join-Path $dir "$file.json") -Encoding UTF8
    $s = Get-RunStats $csv "$gameName.exe"
    if ($s) { Info ('{0}: avg {1:N1} FPS, 1% low {2:N1}, 0.1% low {3:N1}, {4} stutters' -f $label, $s.AvgFps, $s.Low1, $s.Low01, $s.Stutters) }
    if ($s -and $s.Seconds -lt $Seconds * 0.8) { Info 'note: this run is shorter than asked (did the game close?)' }
    return $s
}

# ------------------------------------------------------------------ main
$gameName = if ($Game) { [IO.Path]::GetFileNameWithoutExtension($Game) } else { Find-Game }
if (-not $gameName) {
    Info 'Waiting for a game to start (or pass -Game <exe name>)...'
    while (-not $gameName) { Start-Sleep -Seconds 2; $gameName = Find-Game }
}
Info "game: $gameName"
New-Item -ItemType Directory -Force $BenchDir | Out-Null

if ($PSCmdlet.ParameterSetName -eq 'Single') {
    $dir = Join-Path $BenchDir ('{0:yyyyMMdd}_{1}' -f (Get-Date), $gameName); New-Item -ItemType Directory -Force $dir | Out-Null
    $file = '{0:HHmmss}_{1}' -f (Get-Date), ($Label -replace '[^\w\-]', '_')
    Say "Ready. In the game, press $Hotkey to record $Seconds seconds."
    $s = Invoke-Run $dir $file $Label $gameName
    if ($s) { Say 'Done.'; Show-Report $dir } else { Say 'Nothing was recorded.' }
    return
}

$names = @($Conditions | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })
foreach ($c in $names) { if (-not $Wanted.ContainsKey($c)) { throw "Unknown condition '$c'. Use: $($Wanted.Keys -join ', ')" } }
$order = @()
for ($r = 0; $r -lt $Rounds; $r++) { if ($r % 2 -eq 0) { $order += $names } else { $order += $names[($names.Count - 1)..0] } }
if (-not (Test-Path $Exe) -or $null -eq (Get-Polling)) {
    Info 'mouse polling rate unavailable (no Pulsar mouse answering): polling is left as it is'
    foreach ($k in @($Wanted.Keys)) { $Wanted[$k].Hz = $null }
}

$dir = Join-Path $BenchDir ('{0:yyyyMMdd-HHmmss}_{1}' -f (Get-Date), $gameName); New-Item -ItemType Directory -Force $dir | Out-Null
$total = $order.Count
Say ("Benchmark: $total runs of $Seconds seconds in $gameName. For each run, go to the same spot, press $Hotkey, " +
     'and play the same way until the beep.')
$done = 0
try {
    for ($i = 0; $i -lt $total; $i++) {
        if (-not (Test-GameRunning $gameName)) { Say 'The game closed. Stopping the benchmark.'; break }
        $c = $order[$i]
        Info "--- run $($i + 1)/$($total): $c"
        Say "Switching to: $($Wanted[$c].Say)."
        [void](Set-Condition $c)
        Say "Run $($i + 1) of $($total): $($Wanted[$c].Say). Press $Hotkey when ready."
        $s = Invoke-Run $dir ('{0:D2}_{1}' -f ($i + 1), $c) $c $gameName
        if ($s) { $done++; Say "Run $($i + 1) done." } else { Say "Run $($i + 1) was not recorded." }
    }
}
finally {
    # Back to normal: everything on, mouse at the in-game rate (or the idle rate if the game is gone).
    $gameUp = Test-GameRunning $gameName
    Info 'restoring the normal setup'
    try {
        if (-not (Test-Obs)) { [void](Start-Obs) }
        if (-not (Test-Tray)) { Start-Tray }
        if ($Wanted['full'].Hz) { [void](Set-Polling $(if ($gameUp) { $cfg.GameRate } else { $cfg.IdleRate })) }
        Say 'Benchmark finished. Everything is back to normal.'
    }
    catch { Write-Host "Couldn't fully restore: $($_.Exception.Message). Use the tray menu or restart the tray task." -ForegroundColor Red }
}
if ($done -gt 0) { Show-Report $dir }
