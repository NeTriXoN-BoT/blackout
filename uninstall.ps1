# Removes Blackout: stops it (monitors it disconnected are reconnected), removes the logon task and the files.
$exe = Join-Path $env:LOCALAPPDATA 'Programs\Blackout\Blackout.exe'
if (Get-Process Blackout -ErrorAction SilentlyContinue) {
    if (Test-Path $exe) { & $exe --quit | Out-Null }
    for ($i = 0; $i -lt 20 -and (Get-Process Blackout -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
    Get-Process Blackout -ErrorAction SilentlyContinue | Stop-Process -Force
}
Unregister-ScheduledTask -TaskName 'Blackout' -Confirm:$false -ErrorAction SilentlyContinue
Remove-Item (Split-Path $exe) -Recurse -Force -ErrorAction SilentlyContinue
Write-Host 'Blackout removed.'
