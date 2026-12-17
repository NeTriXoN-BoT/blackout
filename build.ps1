# Builds app\Blackout.exe with the C# compiler that ships with Windows (.NET Framework 4),
# then the installer dist\Blackout-Setup.exe with Inno Setup 6.7+ (winget install JRSoftware.InnoSetup).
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
Write-Host "built $out\Blackout.exe"

# Installer for other PCs: dist\Blackout-Setup.exe
$ver = (Get-Item "$out\Blackout.exe").VersionInfo.FileVersion -replace '\.0$', ''
$iscc = @((Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
          (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
          (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6.7 or newer is needed for the installer: winget install JRSoftware.InnoSetup' }
& $iscc /Q "/DAppVersion=$ver" (Join-Path $root 'installer\Blackout.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)" }
$setup = Join-Path $root 'dist\Blackout-Setup.exe'
Write-Host "packaged $setup"

# Update an existing installation the normal way: the setup closes Blackout (it reconnects its
# monitors), replaces it and starts the new version.
if (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'Programs\Blackout\Blackout.exe')) {
    $p = Start-Process $setup '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "updating the installed Blackout failed (setup exit code $($p.ExitCode))" }
    Write-Host "updated installed Blackout to $ver"
}
