<#
  Install the ThinkPad fan control service (run from an elevated PowerShell, inside the release folder):
    powershell -ExecutionPolicy Bypass -File .\install.ps1
  - copies the files to C:\Program Files\ThinkPadFan
  - registers the Windows service "ThinkPadFan" (automatic start, restart on failure)
  - starts the tray monitor at every logon
  ThinkPad 팬 제어 서비스 설치 (관리자 PowerShell에서, 릴리스 폴더 안에서 실행)
#>
$ErrorActionPreference = 'Stop'
$src = (Resolve-Path $PSScriptRoot).Path.TrimEnd('\')
$dst = Join-Path $env:ProgramFiles 'ThinkPadFan'
$svc = 'ThinkPadFan'
$exe = Join-Path $src 'ThinkPadFanService.exe'

function Fail([string]$msg) {
    Write-Host $msg -ForegroundColor Red
    if ($Host.Name -eq 'ConsoleHost') { Read-Host 'Enter 를 누르면 닫힙니다 / Press Enter to close' | Out-Null }
    exit 1
}

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    # Re-launch elevated (UAC prompt)
    Start-Process powershell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -NoExit -File `"$PSCommandPath`""
    exit
}

if (-not (Test-Path $exe)) {
    Fail "ThinkPadFanService.exe 가 없습니다. GitHub Releases 의 zip 을 받거나 먼저 build.ps1 을 실행한 뒤 dist\install.ps1 을 실행하세요.`nThinkPadFanService.exe not found. Download the release zip from GitHub Releases, or run build.ps1 first and then dist\install.ps1."
}
if (-not (Test-Path "$env:ProgramFiles\PawnIO\PawnIOLib.dll")) {
    Start-Process 'https://pawnio.eu'
    Fail 'PawnIO 드라이버가 필요합니다. https://pawnio.eu 에서 설치한 뒤 다시 실행하세요. / PawnIO is required: install it from https://pawnio.eu and run this again.'
}

# Files from a downloaded zip carry Mark-of-the-Web; remove it so the unsigned exes aren't blocked.
Get-ChildItem $src -Recurse -File | Unblock-File

# Read-only check of the model and EC registers first
& $exe probe
if ($LASTEXITCODE -ne 0) { Fail 'probe 실패 — 설치를 중단합니다. / probe failed — installation aborted.' }

$existing = Get-Service $svc -ErrorAction SilentlyContinue
if ($existing) {
    Stop-Service $svc -Force -ErrorAction SilentlyContinue
    (Get-Service $svc).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
}
$mySession = (Get-Process -Id $PID).SessionId
$hadMonitor = [bool](Get-Process ThinkPadFanMonitor -ErrorAction SilentlyContinue | Where-Object SessionId -ne $mySession)
Get-Process ThinkPadFanMonitor -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 1

if ($src -ne $dst.TrimEnd('\')) {
    New-Item -ItemType Directory -Force $dst | Out-Null
    Copy-Item (Join-Path $src '*') $dst -Recurse -Force
}

$bin = "`"$dst\ThinkPadFanService.exe`" service"
if (-not $existing) {
    New-Service -Name $svc -BinaryPathName $bin -DisplayName 'ThinkPad Fan Control' `
        -Description 'Holds the ThinkPad fan at a fixed level and switches level when the RPM starts pulsing. Stopping it returns the fan to firmware control.' `
        -StartupType Automatic | Out-Null
} else {
    # sc.exe mangles the embedded quotes, so update the service entry directly
    Set-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$svc" -Name ImagePath -Value $bin
    Set-Service $svc -StartupType Automatic
}
sc.exe failure $svc reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null

# Tray monitor at logon (all users) + Start menu shortcut
Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'ThinkPadFanMonitor' -Value "`"$dst\ThinkPadFanMonitor.exe`" /tray"
$lnk = (New-Object -ComObject WScript.Shell).CreateShortcut("$env:ProgramData\Microsoft\Windows\Start Menu\Programs\ThinkPad Fan Monitor.lnk")
$lnk.TargetPath = "$dst\ThinkPadFanMonitor.exe"; $lnk.WorkingDirectory = $dst; $lnk.Save()

try {
    Start-Service $svc
} catch {
    Write-Host "서비스 시작 실패 / service failed to start: $($_.Exception.Message)" -ForegroundColor Red
    if (Test-Path "$env:ProgramData\ThinkPadFan\fan.log") { Get-Content "$env:ProgramData\ThinkPadFan\fan.log" -Tail 10 }
    Fail '위 로그를 확인하세요. / See the log above.'
}

Start-Sleep 3
# Start the monitor for the current user (not elevated, via Explorer)
Start-Process explorer.exe "`"$dst\ThinkPadFanMonitor.exe`""
Write-Host ''
Write-Host "설치 완료 / Installed: $dst" -ForegroundColor Green
Write-Host "Service: $((Get-Service $svc).Status)"
Write-Host "Settings: $env:ProgramData\ThinkPadFan\config.ini   Logs: fan.log, fan.csv"
if ($hadMonitor) { Write-Host '다른 사용자 세션의 모니터는 다음 로그인 때 다시 뜹니다. / Monitors in other user sessions restart at next logon.' }
