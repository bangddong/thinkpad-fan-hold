# Remove the ThinkPad fan control service (also reachable from Settings > Apps > ThinkPad Fan Hold). When the service stops, the fan returns to firmware control.
#   -KeepLogs : keep %ProgramData%\ThinkPadFan (settings and logs)
# ThinkPad 팬 제어 서비스 제거 (관리자 PowerShell)
param([switch]$KeepLogs)
$ErrorActionPreference = 'Continue'
$svc = 'ThinkPadFan'
$dst = Join-Path $env:ProgramFiles 'ThinkPadFan'

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    $a = "-NoProfile -ExecutionPolicy Bypass -NoExit -File `"$PSCommandPath`"" + $(if ($KeepLogs) { ' -KeepLogs' } else { '' })
    Start-Process powershell -Verb RunAs -ArgumentList $a
    exit
}

$left = @()
Get-Process ThinkPadFanMonitor -ErrorAction SilentlyContinue | Stop-Process -Force
if (Get-Service $svc -ErrorAction SilentlyContinue) {
    Stop-Service $svc -Force
    try { (Get-Service $svc).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20)) } catch { }
    sc.exe delete $svc | Out-Null
    if ($LASTEXITCODE -ne 0) { $left += "service ($svc): sc delete exit $LASTEXITCODE" }
    for ($i = 0; $i -lt 20 -and (Get-Service $svc -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
}
Remove-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'ThinkPadFanMonitor' -ErrorAction SilentlyContinue
Remove-Item "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\ThinkPad Fan Monitor.lnk" -ErrorAction SilentlyContinue
Remove-Item 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ThinkPadFanHold' -Recurse -ErrorAction SilentlyContinue

for ($i = 0; $i -lt 10 -and (Test-Path $dst); $i++) {
    Remove-Item $dst -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path $dst) { Start-Sleep 1 }
}
if (Test-Path $dst) { $left += $dst }
if (-not $KeepLogs) {
    Remove-Item "$env:ProgramData\ThinkPadFan" -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path "$env:ProgramData\ThinkPadFan") { $left += "$env:ProgramData\ThinkPadFan" }
}

if ($left.Count) {
    Write-Host '일부를 지우지 못했습니다 / Could not remove:' -ForegroundColor Yellow
    $left | ForEach-Object { Write-Host "  $_" }
} else {
    Write-Host '제거 완료 (팬은 펌웨어 자동 제어). PawnIO 드라이버는 그대로 둡니다. / Removed (fan is back on firmware control). PawnIO is left installed.' -ForegroundColor Green
}
