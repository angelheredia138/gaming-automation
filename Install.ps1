<#
  Install.ps1 - sets up Gaming Automation on this PC. Safe to run again (it updates everything in place).

  What it does:
    1. Builds GamingAutomation.exe from source (uses the C# compiler that ships with Windows).
    2. Creates the "GamingAutomation - OBS" task: starts OBS as admin, replay buffer on, minimized to tray,
       with no UAC prompt (OBS running as admin gets GPU priority while you game).
    3. Creates the "GamingAutomation - Tray" task: starts the tray app (as admin, no prompt) 10 s after you log in.
    4. Turns on OBS's built-in websocket server (needed for scene switching + mic watchdog) if OBS is closed.
    5. Starts the tray app.

  Run it from PowerShell:   powershell -ExecutionPolicy Bypass -File .\Install.ps1
  It asks for admin once (UAC) because the OBS task needs "run with highest privileges".
  Optional: -ObsPath "D:\obs-studio\bin\64bit\obs64.exe" if OBS isn't found automatically.
#>
param([string]$ObsPath)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

# --- elevate (once) ---
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$($MyInvocation.MyCommand.Path)`""
    if ($ObsPath) { $argList += " -ObsPath `"$ObsPath`"" }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait
    exit
}

function Step($msg) { Write-Host "`n==> $msg" -ForegroundColor Cyan }
$user = "$env:USERDOMAIN\$env:USERNAME"

# --- 1. find OBS ---
Step "Finding OBS"
if (-not $ObsPath) {
    $keys = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
    $obs = Get-ItemProperty $keys -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like 'OBS Studio*' } | Select-Object -First 1
    if ($obs -and $obs.DisplayIcon -match 'obs64\.exe') { $ObsPath = ($obs.DisplayIcon -split ',')[0].Trim('"') }
    elseif (Test-Path "$env:ProgramFiles\obs-studio\bin\64bit\obs64.exe") { $ObsPath = "$env:ProgramFiles\obs-studio\bin\64bit\obs64.exe" }
}
if (-not $ObsPath -or -not (Test-Path $ObsPath)) { throw "OBS not found. Re-run with -ObsPath 'C:\path\to\obs64.exe'." }
Write-Host "OBS: $ObsPath"

# --- 2. build ---
Step "Building GamingAutomation.exe"
Get-Process GamingAutomation -ErrorAction SilentlyContinue | Stop-Process -Force
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /optimize /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Net.Http.dll `
       "/out:$here\GamingAutomation.exe" "$here\GamingAutomation.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

# --- 3. OBS task (admin, no UAC prompt) ---
Step "Creating task 'GamingAutomation - OBS'"
$obsDir = Split-Path -Parent $ObsPath
$a = New-ScheduledTaskAction -Execute $ObsPath -Argument '--startreplaybuffer --minimize-to-tray --disable-shutdown-check' -WorkingDirectory $obsDir
$p = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -Priority 5
Register-ScheduledTask -TaskName 'GamingAutomation - OBS' -Action $a -Principal $p -Settings $s -Force `
    -Description 'Starts OBS elevated with replay buffer, minimized to tray (no UAC prompt).' | Out-Null

# --- 4. tray app task (normal user, at logon) ---
Step "Creating task 'GamingAutomation - Tray'"
$a = New-ScheduledTaskAction -Execute "$here\GamingAutomation.exe" -WorkingDirectory $here
$t = New-ScheduledTaskTrigger -AtLogOn -User $user; $t.Delay = 'PT10S'
# Runs as admin: games like VALORANT run elevated, and Windows hides the keyboard (e.g. ExitLag's restart key)
# from normal-level apps while an admin window is in front.
$p = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable
Register-ScheduledTask -TaskName 'GamingAutomation - Tray' -Action $a -Trigger $t -Principal $p -Settings $s -Force `
    -Description 'Starts the Gaming Automation tray app at login.' | Out-Null

# --- 5. OBS websocket ---
Step "OBS websocket server"
$wsCfg = "$env:APPDATA\obs-studio\plugin_config\obs-websocket\config.json"
if (Get-Process obs64 -ErrorAction SilentlyContinue) {
    Write-Host "OBS is running - close it and run this again, or turn it on yourself: OBS > Tools > WebSocket Server Settings > Enable." -ForegroundColor Yellow
} elseif (Test-Path $wsCfg) {
    $j = Get-Content $wsCfg -Raw | ConvertFrom-Json
    $j.server_enabled = $true
    if (-not $j.server_password) { $j.auth_required = $true; $j.server_password = -join ((48..57) + (65..90) + (97..122) | Get-Random -Count 16 | ForEach-Object { [char]$_ }) }
    $j | ConvertTo-Json | Set-Content $wsCfg -Encoding Ascii
    Write-Host "Enabled (password kept in OBS's own config; the tray app reads it from there)."
} else {
    Write-Host "OBS hasn't created its websocket config yet. Open and close OBS once, then run this again." -ForegroundColor Yellow
}

# --- 6. start ---
Step "Starting the tray app"
Start-ScheduledTask -TaskName 'GamingAutomation - Tray'
Write-Host "`nDone. Look for the 1K/4K icon in the system tray (under the ^ arrow)." -ForegroundColor Green
Write-Host "Still to do by hand in OBS (once): Settings > Output > Replay Buffer: enable it and set a hotkey."
Read-Host "Press Enter to close"
