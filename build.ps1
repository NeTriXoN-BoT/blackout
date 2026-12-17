# Builds app\Blackout.exe with the C# compiler that ships with Windows (.NET Framework 4).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$out = Join-Path $root 'app'
New-Item -ItemType Directory -Force $out | Out-Null

Add-Type -Path (Join-Path $root 'tools\MakeIcon.cs') -ReferencedAssemblies System.Drawing
[MakeIcon]::Write((Join-Path $root 'src\Blackout.ico'))

$srcs = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName }
$ico = Join-Path $root 'src\Blackout.ico'
& $csc /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ "/out:$out\Blackout.exe" "/win32icon:$ico" "/resource:$ico,Blackout.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:Microsoft.CSharp.dll $srcs
if ($LASTEXITCODE -ne 0) { throw "csc failed ($LASTEXITCODE)" }
Copy-Item (Join-Path $root 'install.ps1'), (Join-Path $root 'uninstall.ps1') $out -Force
Write-Host "built $out\Blackout.exe"

# Release zip for other PCs: dist\Blackout-<version>.zip
$ver = (Get-Item "$out\Blackout.exe").VersionInfo.FileVersion -replace '\.0$', ''
$stage = Join-Path $root "dist\Blackout-$ver"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item "$out\Blackout.exe", (Join-Path $root 'install.ps1'), (Join-Path $root 'uninstall.ps1') $stage
Copy-Item (Join-Path $root 'package\*') $stage
$zip = Join-Path $root "dist\Blackout-$ver.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path "$stage\*" -DestinationPath $zip
Remove-Item $stage -Recurse -Force   # only the zip stays in dist
Write-Host "packaged $zip"

# Refresh an existing per-user installation after a successful local release build.
$installed = Join-Path $env:LOCALAPPDATA 'Programs\Blackout\Blackout.exe'
if (Test-Path -LiteralPath $installed) {
    $running = @(Get-Process Blackout -ErrorAction SilentlyContinue | Where-Object Path -eq $installed)
    if ($running.Count) {
        Start-Process $installed '--quit' -WindowStyle Hidden -Wait
        foreach ($process in $running) {
            if (!$process.WaitForExit(20000)) { throw 'Blackout is still closing. The installed copy has been preserved.' }
        }
    }
    Copy-Item -LiteralPath "$out\Blackout.exe" -Destination $installed -Force
    if ((Get-FileHash $installed).Hash -ne (Get-FileHash "$out\Blackout.exe").Hash) { throw 'Installed executable hash mismatch' }
    if ($running.Count) { Start-Process $installed -WindowStyle Hidden }
    Write-Host "updated installed Blackout to $ver"
}
