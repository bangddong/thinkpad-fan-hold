<#
  Install the ThinkPad fan control service. Double-click Install.cmd, or run:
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
    Write-Host ''
    Write-Host '먼저 PawnIO 드라이버가 필요합니다. 브라우저에 열린 페이지에서 내려받아 설치하세요.' -ForegroundColor Yellow
    Write-Host '설치가 끝나면 여기서 자동으로 이어집니다. (그만두려면 이 창을 닫으세요)'
    Write-Host 'The PawnIO driver is needed first. Download and install it from the page that just opened.' -ForegroundColor Yellow
    Write-Host 'This window continues by itself once it is installed. (Close it to cancel.)'
    Start-Process explorer.exe 'https://pawnio.eu'
    while (-not (Test-Path "$env:ProgramFiles\PawnIO\PawnIOLib.dll")) { Start-Sleep 2 }
    Start-Sleep 5   # let its installer finish
}

# Files from a downloaded zip carry Mark-of-the-Web; remove it so the unsigned exes aren't blocked.
Get-ChildItem $src -Recurse -File | Unblock-File

# Read-only check of the model and EC registers first
$probe = & $exe probe
$probeExit = $LASTEXITCODE
$probe | Write-Host
if ($probeExit -ne 0) { Fail '이 노트북에서는 사용할 수 없어 설치를 중단합니다. / This laptop is not supported; installation aborted.' }
if ($probe -match '^verified : no') {
    Write-Host ''
    Write-Host '아직 확인되지 않은 기종입니다. 설치해도 팬을 제어하지 않고 대기만 합니다 (README 의 "다른 기종" 참고).' -ForegroundColor Yellow
    Write-Host 'This model is not verified yet. The service would stay idle and not control the fan (see "Other models" in README).' -ForegroundColor Yellow
    if ((Read-Host '그래도 설치할까요? / Install anyway? (y/N)') -notmatch '^[yY]') { exit 1 }
}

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

# Settings > Apps entry, so it can be removed like any other program
$un = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ThinkPadFanHold'
New-Item $un -Force | Out-Null
$ver = [Diagnostics.FileVersionInfo]::GetVersionInfo("$dst\ThinkPadFanService.exe").ProductVersion
@{ DisplayName = 'ThinkPad Fan Hold'; DisplayVersion = $ver; Publisher = 'bangddong'; InstallLocation = $dst
   DisplayIcon = "$dst\ThinkPadFanMonitor.exe"; URLInfoAbout = 'https://github.com/bangddong/thinkpad-fan-hold'
   UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$dst\uninstall.ps1`"" }.GetEnumerator() |
    ForEach-Object { Set-ItemProperty $un -Name $_.Key -Value $_.Value }
Set-ItemProperty $un -Name NoModify -Value 1 -Type DWord
Set-ItemProperty $un -Name NoRepair -Value 1 -Type DWord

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
Write-Host '작업 표시줄 오른쪽 아래 아이콘을 더블클릭하면 창이 열립니다. 이 창은 닫아도 됩니다.'
Write-Host 'Double-click the tray icon to open the monitor. You can close this window.'
Write-Host "Settings: $env:ProgramData\ThinkPadFan\config.ini   Logs: fan.log, fan.csv"
if ($hadMonitor) { Write-Host '다른 사용자 세션의 모니터는 다음 로그인 때 다시 뜹니다. / Monitors in other user sessions restart at next logon.' }
