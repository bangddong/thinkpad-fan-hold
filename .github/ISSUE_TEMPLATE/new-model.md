---
name: New model report
about: Report whether ThinkPad Fan Hold works on your ThinkPad
title: "[model] ThinkPad <name> (<machine type>)"
labels: new-model
---

**Model** (e.g. ThinkPad E16 Gen 2, machine type 21MA):

**BIOS / EC version** (`Get-CimInstance Win32_BIOS | Select SMBIOSBIOSVersion, EmbeddedControllerMajorVersion, EmbeddedControllerMinorVersion`):

**Symptom** (does your fan pulse / roar at low RPM?):

**`ThinkPadFanService.exe probe` output:**
```
```

**`ThinkPadFanService.exe test` output:**
```
```

**Result after enabling** (`AllowUnknownModel=1`): quiet? any problems? A few lines of `fan.csv` / `fan.log` help.
