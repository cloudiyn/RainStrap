param([switch]$Offline)
# Compiles the RainIME core (non-UI files) with verify/Verify.cs and runs the checks.
# Offline tests use a fake guard environment and temporary files only. The native probe creates
# a throw-away window in a child process (this EXE with --probe-ime) and toggles only that
# window's IME state through the real WM_IME_CONTROL path; it never loads/unloads layouts.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path (Join-Path $framework 'csc.exe'))) { $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$csc = Join-Path $framework 'csc.exe'
if (-not (Test-Path $csc)) { Write-Error 'csc.exe (.NET Framework 4.x) was not found.'; exit 2 }
$out = Join-Path $env:TEMP 'rainime-verify.exe'
$files = @(
    (Join-Path $PSScriptRoot 'Verify.cs'),
    (Join-Path $src 'ImeNative.cs'),
    (Join-Path $src 'ImeGuard.cs'),
    (Join-Path $src 'ExtensionSettings.cs')
)
& $csc /nologo /noconfig /codepage:65001 /utf8output /target:exe "/out:$out" `
    "/r:$(Join-Path $framework 'System.dll')" `
    "/r:$(Join-Path $framework 'System.Core.dll')" `
    "/r:$(Join-Path $framework 'System.Runtime.Serialization.dll')" `
    "/r:$(Join-Path $framework 'System.Xml.dll')" `
    @files
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$arguments = @()
if ($Offline) { $arguments += '--no-native' }
& $out @arguments
exit $LASTEXITCODE
