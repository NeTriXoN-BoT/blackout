# Installs Blackout for the current user: copies Blackout.exe to %LOCALAPPDATA%\Programs\Blackout,
# starts it at every logon (Task Scheduler) and starts it now. Run it from the folder that holds Blackout.exe.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$src = Join-Path $here 'Blackout.exe'
if (-not (Test-Path $src)) { $src = Join-Path $here 'app\Blackout.exe' }
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Blackout'
$exe = Join-Path $dest 'Blackout.exe'

# Stop a running copy (it reconnects any monitor it had disconnected).
if (Get-Process Blackout -ErrorAction SilentlyContinue) {
    if (Test-Path $exe) { & $exe --quit | Out-Null }
    for ($i = 0; $i -lt 20 -and (Get-Process Blackout -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
    Get-Process Blackout -ErrorAction SilentlyContinue | Stop-Process -Force
}

New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item $src $exe -Force
Unblock-File $exe -ErrorAction SilentlyContinue   # downloaded zips mark files as "from the internet"
Copy-Item (Join-Path $here 'uninstall.ps1') $dest -Force -ErrorAction SilentlyContinue

$user = "$env:USERDOMAIN\$env:USERNAME"
$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $dest
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskName 'Blackout' -Description 'Disconnects monitors that are switched off and reconnects them when they are switched on.' `
    -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
Start-ScheduledTask -TaskName 'Blackout'
Write-Host "Blackout installed to $dest and running."
