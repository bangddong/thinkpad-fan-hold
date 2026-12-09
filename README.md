# ThinkPad Fan Hold

A Windows service and tray app for one specific ThinkPad fan noise problem. The fan pulses at low RPM, moving back and forth between about 1900 and 3300 RPM, and makes a loud droning roar even though temperatures are normal. This program holds the fan at a fixed EC level instead. When the RPM starts to drift anyway, it nudges the fan to a neighboring level.

> **Unofficial. Not affiliated with Lenovo.** This program writes directly to the laptop's embedded controller (EC). It has been tested only on a **ThinkPad E16 Gen 2 (Intel, 21MA)**. Use it at your own risk. It may void your warranty, and it comes with no guarantee against overheating or hardware damage.

[한국어 설명은 아래에 있습니다](#한국어)

## What it does

| Situation | Action |
|---|---|
| Normal | Holds EC fan register `0x2F` at level 2 (≈2800 rpm on E16 Gen 2). If the firmware changes the level, it is set back within 1 s. |
| RPM collapse | After a level change, the service waits 15 s, then measures a baseline RPM over 5 s windows until the RPM is steady. If the RPM then falls 300 rpm below the baseline in one sample, or 150 rpm for 2 s in a row, it switches to the partner level (one lower, or 2 when holding level 1). After 2 minutes of steady running there, it goes back to the held level. |
| *(observed)* | The roar coincides with these collapses: on E16 Gen 2, the RPM fell from 2500 to 1100 while the fan was held at level 1. Switching levels brought it back within about 15 s. |
| Hot (≥ 75 °C) | Hands the fan back to firmware auto (`0x80`) until the temperature drops to 65 °C or below. |
| Temperature unreadable, repeated EC errors, pause, sleep/hibernate, service stop | Writes `0x80` (firmware auto), on a best-effort basis. |

- The temperature is the highest **ACPI thermal zone** reading (`Win32_PerfFormattedData_Counters_ThermalZoneInformation`). It is not the CPU package sensor.
- The program only ever writes 1–7 or `0x80` to register `0x2F`. Fan stop (`0x00`) is rejected in code.
- On the test machine, the EC came back up in firmware auto after every reboot.
- If the process is killed, it cannot restore anything. The fan then stays at the held level until the firmware overrides it or you reboot.

## Requirements
- Windows 10 or 11, 64-bit, with .NET Framework 4.8 (built into Windows).
- The [PawnIO](https://pawnio.eu) driver: a signed, open-source kernel driver that FanControl and LibreHardwareMonitor also use.
- Do **not** run it alongside other fan controllers (FanControl with EC control, TPFanCtrl2, NBFC, etc.).

## Install
1. Install PawnIO from https://pawnio.eu.
2. Download the latest `ThinkPadFanHold-x.y.z.zip` from **Releases** and extract it.
3. Open the extracted folder, right-click `install.ps1` and choose **Run with PowerShell**. Or run this from an elevated PowerShell:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```
   The installer does the following:
   - Asks for elevation.
   - Runs a read-only `probe` of the EC.
   - Copies the files to `C:\Program Files\ThinkPadFan`.
   - Registers and starts the `ThinkPadFan` service.
   - Starts the tray monitor at every logon.

To build from source instead, run `build.ps1`, then run `dist\install.ps1`.

## Uninstall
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
- 고정 중에도 회전수가 떨어지기 시작하면 레벨을 한 칸 바꿔 줍니다.

> **비공식 프로그램이며 Lenovo와 관계없습니다.** 노트북의 내장 컨트롤러(EC)에 직접 씁니다. **ThinkPad E16 Gen 2 Intel(21MA)에서만 검증**했습니다. 사용에 따른 책임은 사용자에게 있습니다.

**동작**
- 평소: 레벨 2(약 2800 RPM)로 고정합니다. 테스트에서 레벨 1은 두 번 무너졌고, 레벨 2는 안정적이었습니다.
- 회전수 붕괴: 고정 중 회전수가 기준보다 300 RPM 이상 한 번에 떨어지거나 150 RPM 이상 2초 연속 떨어지면, 한 단계 낮은 레벨로 전환합니다(레벨 1을 고정 중이면 레벨 2로). 거기서 2분 동안 안정적으로 돌면 원래 레벨로 돌아옵니다.
- 굉음은 이 회전수 붕괴 때 납니다(E16 Gen 2에서 확인: 레벨 1 고정 중 2500 → 1100 RPM). 레벨을 바꾸면 15초 안팎으로 회복합니다.
- 75°C 이상: 펌웨어 자동 제어로 넘기고, 65°C 이하가 되면 다시 고정합니다.
- 다음 경우에는 자동 제어(0x80)로 되돌립니다(최선 노력).
  - 온도를 읽지 못할 때
  - EC 오류가 반복될 때
  - 일시중지, 절전, 서비스 중지
- 프로세스가 강제 종료되면 되돌릴 수 없습니다. 이때는 재부팅하면 자동 제어로 돌아옵니다(검증 기종에서 확인).

**설치**
1. [PawnIO](https://pawnio.eu)를 설치합니다.
2. Releases에서 zip을 받아 압축을 풉니다.
3. `install.ps1`을 마우스 오른쪽 클릭하고 **PowerShell에서 실행**을 고릅니다. 관리자 권한은 자동으로 요청됩니다.

제거: `C:\Program Files\ThinkPadFan\uninstall.ps1`

**설정과 기록**
- 설정: `C:\ProgramData\ThinkPadFan\config.ini` (관리자 권한으로 편집, 키는 위 표 참고)
- 기록: `fan.log`, `fan.csv`

**트레이 아이콘**
- 숫자는 팬 레벨이고, A는 자동입니다.
- 색: 초록 = 고정, 주황 = 고온-자동, 파랑 = 일시중지, 회색 = 서비스 없음 또는 오류
- 더블클릭하면 그래프가 열립니다.
- 일시중지는 **재개를 누를 때까지 유지됩니다**(재부팅 후에도).

**다른 기종**
- 검증 목록에 없으면 아무것도 쓰지 않고 대기합니다.
- `probe`(읽기 전용)와 `test`로 확인한 뒤 `AllowUnknownModel=1`로 켤 수 있습니다.
- 결과를 이슈("New model report")로 알려 주세요.
