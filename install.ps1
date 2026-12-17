# Installs Blackout for the current user: copies Blackout.exe to %LOCALAPPDATA%\Programs\Blackout,
# starts it at every logon (Task Scheduler) and starts it now. Run it from the folder that holds Blackout.exe.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$src = Join-Path $here 'Blackout.exe'
if (-not (Test-Path $src)) { $src = Join-Path $here 'app\Blackout.exe' }
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Blackout'
$exe = Join-Path $dest 'Blackout.exe'

# Stops a running Blackout of this user (it reconnects every monitor it had disconnected on the way out).
# Only if it doesn't close within 20 s is it ended by force; if it had a monitor disconnected then,
# Win+P "Extend" brings that monitor back.
function Stop-Blackout([string]$quitExe) {
    $session = (Get-Process -Id $PID).SessionId
    $running = @(Get-Process Blackout -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq $session -and $_.Product -eq 'Blackout' })
    if (-not $running.Count) { return }
    & $quitExe --quit | Out-Null
    $deadline = (Get-Date).AddSeconds(20)
    foreach ($p in $running) {
        $left = [int][Math]::Max(0, ($deadline - (Get-Date)).TotalMilliseconds)
        if (-not $p.WaitForExit($left)) {
            $state = Join-Path (Split-Path $p.Path) 'state.txt'
            $p | Stop-Process -Force -ErrorAction SilentlyContinue
            if (Test-Path $state) { & (Join-Path $env:WINDIR 'System32\DisplaySwitch.exe') /extend }
        }
    }
}

Stop-Blackout $src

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
