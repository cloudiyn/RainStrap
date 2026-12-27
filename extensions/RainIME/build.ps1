param(
    [string]$InstallDir = ""
)
# Builds extensions/RainIME/dist/RainIME.exe with the .NET Framework C# 5 compiler.
# RainStrap itself requires .NET Framework 4.8, so the produced EXE runs on any RainStrap machine
# without extra runtimes. Pass -InstallDir to copy the EXE into a RainStrap extension folder,
# for example: -InstallDir "D:\...\RainStrapData\Expand\RainIME"
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $PSScriptRoot 'src'
$dist = Join-Path $PSScriptRoot 'dist'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path (Join-Path $framework 'csc.exe'))) { $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$csc = Join-Path $framework 'csc.exe'
if (-not (Test-Path $csc)) { Write-Error 'csc.exe (.NET Framework 4.x) was not found.'; exit 2 }
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$out = Join-Path $dist 'RainIME.exe'
$files = Get-ChildItem $src -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName }
$arguments = @(
    '/nologo', '/noconfig', '/codepage:65001', '/utf8output', '/target:winexe', '/optimize+',
    "/out:$out",
    "/win32manifest:$(Join-Path $src 'app.manifest')",
    "/r:$(Join-Path $framework 'System.dll')",
    "/r:$(Join-Path $framework 'System.Core.dll')",
    "/r:$(Join-Path $framework 'System.Drawing.dll')",
    "/r:$(Join-Path $framework 'System.Windows.Forms.dll')",
    "/r:$(Join-Path $framework 'System.Runtime.Serialization.dll')",
    "/r:$(Join-Path $framework 'System.Xml.dll')"
) + $files
& $csc @arguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Built $out ($((Get-Item $out).Length) bytes)"
if ($InstallDir) {
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    $target = Join-Path $InstallDir 'RainIME.exe'
    $running = Get-Process RainIME -ErrorAction SilentlyContinue
    if ($running) {
        Write-Host 'RainIME is running; stopping it before replacing the EXE.'
        $running | Stop-Process -Force
        Start-Sleep -Milliseconds 400
    }
    Copy-Item -Force $out $target
    Write-Host "Installed $target"
}
exit 0
