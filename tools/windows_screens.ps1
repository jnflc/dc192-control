# Screenshots of every page of the Windows app with example devices and scenes (used by CI, needs an interactive desktop).
#   pwsh tools/windows_screens.ps1 -Exe path\to\DC192Control.exe -Out screens
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Win {
  public struct R { public int L, T, Rr, B; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out R r);
  [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int he, bool p);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
}
"@
$data = Join-Path ([IO.Path]::GetTempPath()) "dc192-screens"
if (Test-Path $data) { Remove-Item -Recurse -Force $data }
New-Item -ItemType Directory -Force $data, $Out | Out-Null
$key = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24)).ToLower()
@{ McpEnabled = $true; McpPort = 19210; McpToken = $key; Mode = 1; Host = "127.0.0.1:9" } | ConvertTo-Json | Set-Content (Join-Path $data "settings.json")
# An empty console image: everything the demo creates counts as "not yet at the console".
[IO.File]::WriteAllBytes((Join-Path $data "pultstand.bin"), [byte[]]::new(65536))
$env:DC192_DATA_DIR = $data
$p = Start-Process $Exe -PassThru
python (Join-Path $PSScriptRoot "demo_data.py") "http://127.0.0.1:19210/mcp" $key
if ($LASTEXITCODE) { throw "demo data failed" }
$p.Refresh()
$h = $p.MainWindowHandle
$A = [System.Windows.Automation.AutomationElement]
$sub = [System.Windows.Automation.TreeScope]::Descendants

function Save-Shot([string]$Name) {
    Start-Sleep -Milliseconds 1500
    $r = New-Object Win+R
    [void][Win]::GetWindowRect($h, [ref]$r)
    $b = New-Object System.Drawing.Bitmap ($r.Rr - $r.L), ($r.B - $r.T)
    $g = [System.Drawing.Graphics]::FromImage($b)
    $dc = $g.GetHdc(); [void][Win]::PrintWindow($h, $dc, 2); $g.ReleaseHdc($dc)
    $b.Save((Join-Path (Resolve-Path $Out) "$Name.png"))
    "ok $Name $($b.Width)x$($b.Height)"
}
function Find-Named([string]$Name) {
    $A::FromHandle($h).FindFirst($sub, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $Name)))
}
function Open-Page([string]$Name) {
    $e = Find-Named $Name
    if (-not $e) { throw "page $Name not found" }
    $e.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
}

foreach ($size in @(@("gross", 1400, 900), @("schmal", 900, 760))) {
    [void][Win]::MoveWindow($h, 0, 0, $size[1], $size[2], $true); [void][Win]::SetForegroundWindow($h)
    $n = 0
    foreach ($page in "Szenen", "Geräte", "Chases", "Live-Steuerung", "Pult-Einstellungen", "KI-Zugriff", "Bridge", "Hilfe") {
        Open-Page $page
        Save-Shot "windows-$($size[0])-$((++$n))"
    }
}
Open-Page "Pult-Einstellungen"
(Find-Named "Neu anfangen …").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Save-Shot "windows-schmal-neu-anfangen"
(Find-Named "Abbrechen").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Start-Sleep 1
[void]$p.CloseMainWindow()
if (-not $p.WaitForExit(8000)) { Stop-Process -Id $p.Id }
