# Regenerate docs\monitor-<lang>.png and docs\menu-<lang>.png from the built monitor (run build.ps1 first, service running).
# Captures only the monitor's own windows, never the desktop. Run once per language, each in its own process:
#   powershell -ExecutionPolicy Bypass -File tools\capture-screenshots.ps1 -Lang en
param([ValidateSet('ko', 'en')] [string]$Lang = 'ko')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$docs = Join-Path $root 'docs'
New-Item -ItemType Directory -Force $docs | Out-Null

Add-Type -AssemblyName System.Windows.Forms, System.Drawing, System.Windows.Forms.DataVisualization
Add-Type -ReferencedAssemblies System.Drawing @'
using System; using System.Drawing; using System.Runtime.InteropServices;
public static class Shot {
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    // Render the window itself (PW_RENDERFULLCONTENT) and crop the invisible resize border.
    public static void Save(IntPtr h, string path) {
        RECT w, f; GetWindowRect(h, out w);
        if (DwmGetWindowAttribute(h, 9, out f, 16) != 0) f = w;
        using (var bmp = new Bitmap(w.R - w.L, w.B - w.T)) {
            using (var g = Graphics.FromImage(bmp)) { IntPtr dc = g.GetHdc(); PrintWindow(h, dc, 2); g.ReleaseHdc(dc); }
            using (var crop = bmp.Clone(new Rectangle(f.L - w.L, f.T - w.T, f.R - f.L, f.B - f.T), bmp.PixelFormat)) crop.Save(path);
        }
    }
}
'@
[void][Shot]::SetProcessDPIAware()
[Threading.Thread]::CurrentThread.CurrentUICulture = $(if ($Lang -eq 'ko') { 'ko-KR' } else { 'en-US' })
[Windows.Forms.Application]::EnableVisualStyles()

$asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $root 'dist\ThinkPadFanMonitor.exe')))
$form = [Activator]::CreateInstance($asm.GetType('ThinkPadFan.Monitor.MainForm'), @($false))
$tray = $form.GetType().GetField('_tray', 'NonPublic,Instance').GetValue($form)
$form.Show()

function Pump([double]$sec) { $sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.Elapsed.TotalSeconds -lt $sec) { [Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 30 } }
try {
    Pump 4
    [Shot]::Save($form.Handle, (Join-Path $docs "monitor-$Lang.png"))
    $menu = $tray.ContextMenuStrip
    $menu.Show($form, 40, 40)
    Pump 1
    [Shot]::Save($menu.Handle, (Join-Path $docs "menu-$Lang.png"))
    $menu.Close()
}
finally { $tray.Visible = $false; $tray.Dispose(); $form.Dispose() }
Get-ChildItem $docs -Filter "*-$Lang.png" | Select-Object Name, Length
