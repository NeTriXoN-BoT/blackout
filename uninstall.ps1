# Removes Blackout: stops it (monitors it disconnected are reconnected), removes the logon task and the files.
$exe = Join-Path $env:LOCALAPPDATA 'Programs\Blackout\Blackout.exe'

# Stops a running Blackout of this user (it reconnects every monitor it had disconnected on the way out).
# Only if it doesn't close within 20 s is it ended by force; if it had a monitor disconnected then,
# Win+P "Extend" brings that monitor back.
function Stop-Blackout([string]$quitExe) {
    $session = (Get-Process -Id $PID).SessionId
    $running = @(Get-Process Blackout -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq $session -and $_.Product -eq 'Blackout' })
    if (-not $running.Count) { return }
    if (Test-Path $quitExe) { & $quitExe --quit | Out-Null } else { & $running[0].Path --quit | Out-Null }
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

Stop-Blackout $exe
Unregister-ScheduledTask -TaskName 'Blackout' -Confirm:$false -ErrorAction SilentlyContinue
Remove-Item (Split-Path $exe) -Recurse -Force -ErrorAction SilentlyContinue
Write-Host 'Blackout removed.'
