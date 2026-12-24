# ThinkPad Fan Hold

A Windows service and tray app for one specific ThinkPad fan noise problem. The fan pulses at low RPM, moving back and forth between about 1900 and 3300 RPM, and makes a loud droning roar even though temperatures are normal. This program holds the fan at a fixed EC level instead. If the RPM collapses anyway, it stops the fan for a few seconds and restarts it cleanly.

![Monitor window: temperature, RPM, fan level, state, and a 10-minute chart](docs/monitor-en.png)

> **Unofficial. Not affiliated with Lenovo.** This program writes directly to the laptop's embedded controller (EC). It has been tested only on a **ThinkPad E16 Gen 2 (Intel, 21MA)**. Use it at your own risk. It may void your warranty, and it comes with no guarantee against overheating or hardware damage.

[한국어 설명은 아래에 있습니다](#한국어)

## What it does

| Situation | Action |
|---|---|
| Normal | Holds EC fan register `0x2F` at level 2 (≈2800 rpm on E16 Gen 2). If the firmware changes the level, it is set back within 1 s. |
| RPM collapse | After a level change, the service waits 15 s, then measures a baseline RPM over 5 s windows until the RPM is steady. If the RPM then falls 300 rpm below the baseline in one sample, or 150 rpm for 2 s in a row, it **realigns** the fan: it stops the fan until it reaches 0 rpm (≈5 s, at most 10 s), then restarts it at the held level. Restarting from standstill comes up clean, while changing levels on a spinning, pulsing fan made it dip further (down to 600 rpm in testing). Above 70 °C, or after 3 realigns in 5 minutes, it switches levels instead. |
| Manual | From the tray: **Fix roar** (stop and restart now) and **Stop fan**. Stop fan keeps it off until 70 °C, 10 minutes, Resume, or a Hold command, whichever comes first. |
| *(observed)* | The roar coincides with these collapses: on E16 Gen 2, the RPM fell from 2500 to 1100 while the fan was held at level 1. Switching levels brought it back within about 15 s. |
| Hot (≥ 75 °C) | Hands the fan back to firmware auto (`0x80`) until the temperature drops to 65 °C or below. |
| Temperature unreadable, repeated EC errors, pause, sleep/hibernate, service stop | Writes `0x80` (firmware auto), on a best-effort basis. |

- The temperature is the highest **ACPI thermal zone** reading (`Win32_PerfFormattedData_Counters_ThermalZoneInformation`). It is not the CPU package sensor.
- The program writes 1–7, `0x80` (auto) or `0x00` (stop) to register `0x2F`. It writes `0x00` only through realign or manual stop, and only below the temperature limits above. A time limit then restarts the fan.
- On the test machine, the EC came back up in firmware auto after every reboot.
- If the process is killed, it cannot restore anything. The fan then stays at the held level until the firmware overrides it or you reboot. If it is killed during a realign or manual stop, the fan stays **off** until the firmware overrides it or you reboot.

## Requirements
- Windows 10 or 11, 64-bit, with .NET Framework 4.8 (built into Windows).
- The [PawnIO](https://pawnio.eu) driver: a signed, open-source kernel driver that FanControl and LibreHardwareMonitor also use.
- Do **not** run it alongside other fan controllers (FanControl with EC control, TPFanCtrl2, NBFC, etc.).

## Install
1. Download `ThinkPadFanHold-x.y.z.zip` from the [latest release](https://github.com/bangddong/thinkpad-fan-hold/releases/latest).
2. Right-click the zip, choose **Extract All**, and open the extracted folder.
3. Double-click **`Install.cmd`** and answer **Yes** when Windows asks for permission.
   - If the PawnIO driver is missing, its download page opens. Install it, and the setup continues by itself.

That's it. The fan is held right away and after every restart, and the monitor sits in the tray.

If Windows shows a security warning: the program isn't code-signed, so Windows can't tell who made it. The source is in this repository, and each release lists the SHA-256 of its zip. Go on (**Run**, or **More info → Run anyway**) only if you downloaded it from the release page above.

The installer first runs a read-only check of the laptop, then copies the files to `C:\Program Files\ThinkPadFan`, registers the `ThinkPadFan` service, and starts the tray monitor at every logon.

To build from source instead, run `build.ps1`, then run `dist\install.ps1`.

## Uninstall
Open **Settings → Apps → Installed apps**, find **ThinkPad Fan Hold**, and choose **Uninstall**. The fan goes back to firmware control. Or run:
```powershell
powershell -ExecutionPolicy Bypass -File "C:\Program Files\ThinkPadFan\uninstall.ps1"
```
Add `-KeepLogs` to keep the settings and logs.

## Tray monitor
- The tray icon and taskbar button show the fan level on a colored circle: green = holding, orange = hot/auto, blue = paused, gray = no service or error. **A** means auto.
- Double-click the icon to open a live 10-minute chart of RPM and temperature.
- Buttons and the right-click menu let you hold levels 1–5, pause, or resume.
  - Pause keeps the fan on firmware auto **until you press Resume**, even across reboots.
  - Levels 6–7 can be set in `config.ini`.
- If you hear the roar, click **Fix roar**. That is the only button most people need.

![Tray icon right-click menu](docs/menu-en.png)

## Settings
Settings live in `C:\ProgramData\ThinkPadFan\config.ini`. Edit the file as administrator; changes apply within a few seconds.

| Key | Default | Range | Meaning |
|---|---|---|---|
| HoldLevel | 2 | 1–7 | Level held in normal operation |
| HotTemp | 75 | 50–95 | At or above this (°C), hand the fan to firmware auto |
| CoolTemp | 65 | 40–90 | At or below this, hold again (kept below HotTemp) |
| KickDrop | 150 | ≥ 50 | RPM drop below the baseline, 2 samples in a row, that triggers a switch |
| FastDrop | 300 | ≥ 100 | RPM drop below the baseline that triggers a switch on a single sample |
| ReturnSeconds | 120 | ≥ 30 | Steady time on the partner level before going back to HoldLevel |
| Realign | 1 | 0/1 | On RPM collapse, stop and restart the fan (0 = switch levels instead) |
| RealignMaxTemp | 70 | 40–80 | Never stop the fan at or above this temperature |
| RealignMaxSeconds | 10 | 3–30 | Restart limit if the fan doesn't reach 0 rpm |
| StopMaxTemp | 70 | 40–70 | Manual stop: restart at this temperature (and refuse to stop at or above it) |
| StopMaxMinutes | 10 | 1–30 | Manual stop: restart after this long |
| SettleSeconds | 15 | ≥ 5 | Wait after a level change before measuring the baseline |
| RecordEvery | 2 | ≥ 1 | Interval (s) for `fan.csv` |
| Enabled | 1 | 0/1 | 0 = paused |
| AllowUnknownModel | 0 | 0/1 | Run on models not in the verified list |

- Logs: `fan.log` (events) and `fan.csv` (time, temperature, RPM, register, state).
- Measured RPM on E16 Gen 2: level 1 ≈ 2500, 2 ≈ 2800, 3 ≈ 3100, 4 ≈ 3400, 5 ≈ 3700. Firmware maximum ≈ 5000.

## Other models
Most ThinkPads use EC `0x2F` for the fan level and `0x84`–`0x85` for RPM, but not all of them do.
- On any model not in the verified list, the service stays idle and writes nothing.
- On non-Lenovo machines it always refuses to run, even with `AllowUnknownModel=1`.

To try it on another ThinkPad:
```powershell
cd "C:\Program Files\ThinkPadFan"
.\ThinkPadFanService.exe probe   # read-only: level near 0x80 and a plausible RPM = good sign
.\ThinkPadFanService.exe test    # level 1 -> 3 -> auto; level 3 should spin faster
```
If both look right, set `AllowUnknownModel=1` in `config.ini` and restart the service. Please open a **New model report** issue with the output, so the model can be added to the verified list.

## Security notes
- The service runs as LocalSystem.
- Any interactive local user can change the level or pause it through the named pipe `\\.\pipe\ThinkPadFan`. Remote clients are denied.
- `C:\ProgramData\ThinkPadFan` is writable only by SYSTEM and Administrators.

## License
- Project code: [MIT](LICENSE).
- `third_party/PawnIO.Modules/LpcACPIEC.bin` is the unmodified, signed PawnIO.Modules 0.2.11 build by namazso, under LGPL-2.1-or-later. Its source and license text are included. See [THIRD_PARTY.md](THIRD_PARTY.md).

---

## 한국어

온도는 정상(50°C대)인데 ThinkPad 팬이 **저속에서 회전수가 출렁이면서 "우우웅" 굉음**을 내는 증상을 줄이는 Windows 서비스입니다.
- 팬을 EC에서 고정 레벨로 묶어 둡니다.
- 고정 중에도 회전수가 무너지면 팬을 몇 초 멈췄다가 다시 켭니다.

![모니터 창: 온도, RPM, 팬 레벨, 상태와 최근 10분 그래프](docs/monitor-ko.png)

> **비공식 프로그램이며 Lenovo와 관계없습니다.** 노트북의 내장 컨트롤러(EC)에 직접 씁니다. **ThinkPad E16 Gen 2 Intel(21MA)에서만 검증**했습니다. 사용에 따른 책임은 사용자에게 있습니다.

### 설치 (3단계)
1. [최신 릴리스](https://github.com/bangddong/thinkpad-fan-hold/releases/latest)에서 `ThinkPadFanHold-x.y.z.zip`을 받습니다.
2. zip을 오른쪽 클릭해서 **압축 풀기**를 하고, 풀린 폴더를 엽니다.
3. **`Install.cmd`**를 더블클릭하고, 권한을 묻는 창에서 **예**를 누릅니다.
   - PawnIO 드라이버가 없으면 내려받는 페이지가 열립니다. 설치하면 나머지는 자동으로 이어집니다.

이걸로 끝입니다. 바로 팬이 고정되고, 컴퓨터를 다시 켜도 유지됩니다.

- **보안 경고가 뜨면:** 서명 인증서가 없는 프로그램이라 뜨는 경고입니다. 위 릴리스 페이지에서 받은 파일이 맞을 때만 **실행**(또는 **추가 정보 → 실행**)을 누르세요.
- **지우려면:** Windows **설정 → 앱 → 설치된 앱**에서 **ThinkPad Fan Hold**를 제거합니다. 팬은 원래의 자동 제어로 돌아갑니다.

### 자세한 설명

**동작**
- 평소: 레벨 2(약 2800 RPM)로 고정합니다. 테스트에서 레벨 1은 두 번 무너졌고, 레벨 2는 안정적이었습니다.
- 굉음은 회전수가 갑자기 무너질 때 납니다(E16 Gen 2에서 확인: 레벨 1 고정 중 2500 → 1100 RPM).
- 회전수 붕괴: 고정 중 회전수가 기준보다 300 RPM 이상 한 번에 떨어지거나 150 RPM 이상 2초 연속 떨어지면, **팬을 완전히 멈췄다가(약 5초) 다시 켭니다(재정렬).** 멈춘 상태에서 다시 켜면 바로 정상 회전수로 올라옵니다. 반대로 도는 중에 레벨을 바꾸면 회전수가 600 RPM까지 더 떨어졌습니다.
  - 70°C 이상이거나 5분 안에 이미 3번 재정렬했으면, 팬을 멈추지 않고 레벨 전환으로 대신합니다.
- 트레이 메뉴의 두 버튼:
  - **굉음 멈추기:** 팬을 정지했다가 바로 재시작합니다.
  - **팬 정지:** 70°C, 10분, 재개, 레벨 고정 중 먼저 오는 시점까지 팬을 멈춥니다.
- 75°C 이상: 펌웨어 자동 제어로 넘기고, 65°C 이하가 되면 다시 고정합니다.
- 다음 경우에는 자동 제어(0x80)로 되돌립니다(최선 노력).
  - 온도를 읽지 못할 때
  - EC 오류가 반복될 때
  - 일시중지, 절전, 서비스 중지
- 프로세스가 강제 종료되면 되돌릴 수 없습니다. 이때는 재부팅하면 자동 제어로 돌아옵니다(검증 기종에서 확인).

**설정과 기록**
- 설정: `C:\ProgramData\ThinkPadFan\config.ini` (관리자 권한으로 편집, 키는 위 표 참고)
- 기록: `fan.log`, `fan.csv`

**트레이 아이콘**
- 숫자는 팬 레벨이고, A는 자동입니다.
- 색: 초록 = 고정, 주황 = 고온-자동, 파랑 = 일시중지, 회색 = 서비스 없음 또는 오류
- 더블클릭하면 그래프가 열립니다.
- 일시중지는 **재개를 누를 때까지 유지됩니다**(재부팅 후에도).
- 굉음이 들리면 **굉음 멈추기**를 누르세요. 대부분은 이 버튼 하나면 충분합니다.

![트레이 아이콘 오른쪽 클릭 메뉴](docs/menu-ko.png)

**다른 기종**
- 검증 목록에 없으면 아무것도 쓰지 않고 대기합니다.
- `probe`(읽기 전용)와 `test`로 확인한 뒤 `AllowUnknownModel=1`로 켤 수 있습니다.
- 결과를 이슈("New model report")로 알려 주세요.
