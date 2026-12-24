# Read-only EC recorder for research: logs fan-related registers once per second to a CSV.
# Writes nothing to the EC. Needs admin + PawnIO. Stop with Ctrl+C or -Minutes.
#   powershell -ExecutionPolicy Bypass -File tools\ec-record.ps1 -Out ec-record.csv -Minutes 30
param([string]$Out = (Join-Path $PSScriptRoot 'ec-record.csv'), [int]$Minutes = 30)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Add-Type -Path (Join-Path $root 'src\Ec.cs')
$ec = New-Object ThinkPadFan.Ec (Join-Path $root 'third_party\PawnIO.Modules\LpcACPIEC.bin')
function W([byte]$lo) { [int]$ec.Read($lo) -bor ([int]$ec.Read($lo + 1) -shl 8) }
function Get-AcpiTemp {
    try { (Get-CimInstance Win32_PerfFormattedData_Counters_ThermalZoneInformation | ForEach-Object { $_.Temperature - 273 } | Measure-Object -Maximum).Maximum } catch { -1 }
}
'time,acpiC,reg2F,reg83,reg0E,rpm84,word A8,word AC,t78,t79,t7B,t7C' | Set-Content $Out -Encoding UTF8
$end = (Get-Date).AddMinutes($Minutes)
try {
    while ((Get-Date) -lt $end) {
        try {
            $line = '{0:yyyy-MM-dd HH:mm:ss},{1},0x{2:X2},{3},0x{4:X2},{5},{6},{7},{8},{9},{10},{11}' -f (Get-Date), (Get-AcpiTemp),
                $ec.Read(0x2F), $ec.Read(0x83), $ec.Read(0x0E), $ec.FanRpm, (W 0xA8), (W 0xAC),
                $ec.Read(0x78), $ec.Read(0x79), $ec.Read(0x7B), $ec.Read(0x7C)
            Add-Content $Out $line
        } catch { }
        Start-Sleep -Milliseconds 1000
    }
} finally { $ec.Dispose() }
