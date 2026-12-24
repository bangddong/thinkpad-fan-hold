# Build with the C# compiler that ships with Windows (.NET Framework 4.x csc.exe). No SDK needed.
#   powershell -ExecutionPolicy Bypass -File build.ps1   ->  dist\
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'dist'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found: $csc (.NET Framework 4.x is required)" }

$module = Join-Path $root 'third_party\PawnIO.Modules\LpcACPIEC.bin'
$expected = 'C38FD116E7AFF4D1FDB0A494E296BE0A6708E5A22FC72F14587442FB7F8F7906'   # PawnIO.Modules 0.2.11
if ((Get-FileHash $module).Hash -ne $expected) { throw "LpcACPIEC.bin hash mismatch (expected PawnIO.Modules 0.2.11)" }

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null

& $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:exe `
    /out:"$out\ThinkPadFanService.exe" `
    /r:System.ServiceProcess.dll /r:System.Management.dll /r:System.Core.dll `
    "$root\src\*.cs"
if ($LASTEXITCODE) { throw 'service build failed' }

$ico = Join-Path $root 'monitor\app.ico'
& (Join-Path $root 'monitor\make-icon.ps1') -Out $ico
if (-not (Test-Path $ico)) { throw 'icon generation failed' }
& $csc /nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe `
    /out:"$out\ThinkPadFanMonitor.exe" /win32icon:"$ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Windows.Forms.DataVisualization.dll /r:System.Core.dll `
    "$root\monitor\*.cs"
if ($LASTEXITCODE) { throw 'monitor build failed' }

Copy-Item $module $out
Copy-Item "$root\Install.cmd", "$root\install.ps1", "$root\uninstall.ps1", "$root\README.md", "$root\THIRD_PARTY.md", "$root\LICENSE" $out -ErrorAction SilentlyContinue
Copy-Item "$root\docs" $out -Recurse   # README screenshots
New-Item -ItemType Directory -Force "$out\third_party" | Out-Null
Copy-Item "$root\third_party\PawnIO.Modules" "$out\third_party" -Recurse   # LGPL: license text and module source go with the binary
Write-Host "Build OK: $out"
