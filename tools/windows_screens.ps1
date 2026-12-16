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
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e);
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
function Open-Page([string]$Name) {
    # the help page has headings with the same names, so look for the entry in the navigation
    $e = $A::FromHandle($h).FindFirst($sub, (New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $Name)),
        (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))))
    if (-not $e) { throw "page $Name not found" }
    $e.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
}

function Press([string]$Name, [switch]$Toggle) {
    $pattern = if ($Toggle) { [System.Windows.Automation.TogglePattern]::Pattern } else { [System.Windows.Automation.InvokePattern]::Pattern }
    foreach ($try in 1..10) {   # the page may still be loading
        $all = $A::FromHandle($h).FindAll($sub, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $Name)))
        foreach ($e in $all) {
            $o = $null
            if ($e.TryGetCurrentPattern($pattern, [ref]$o)) { if ($Toggle) { $o.Toggle() } else { $o.Invoke() }; Start-Sleep -Milliseconds 700; return }
        }
        Start-Sleep -Milliseconds 500
    }
    throw "button $Name not found"
}

foreach ($size in @(@("gross", 1400, 900), @("schmal", 900, 760))) {
    [void][Win]::MoveWindow($h, 0, 0, $size[1], $size[2], $true); [void][Win]::SetForegroundWindow($h)
    $n = 0
    foreach ($page in "Szenen", "Geräte", "Chases", "Live-Steuerung", "Pult-Einstellungen", "KI-Zugriff", "Bridge", "Hilfe") {
        Open-Page $page
        Save-Shot "windows-$($size[0])-$((++$n))"
    }
    Open-Page "Szenen"
    Press "Alle Szenen"
    Save-Shot "windows-$($size[0])-alle-szenen"
    Press "Auswählen"
    foreach ($s in 2, 3, 4) { Press "Bank 1 · Szene $s" -Toggle }
    Save-Shot "windows-$($size[0])-auswahl"
    Press "Leeren"
    Save-Shot "windows-$($size[0])-geleert"
    Press "Rückgängig"
    Press "Auswählen"
    Press "Ganze Bank 1 auswählen" -Toggle
    Press "Kopieren"
    Save-Shot "windows-$($size[0])-ziel-waehlen"
    Press "Abbrechen"
    # a real click opens the scene
    $e = $A::FromHandle($h).FindFirst($sub, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, "Bank 1 · Szene 3")))
    $q = $e.Current.BoundingRectangle
    [void][Win]::SetCursorPos($q.X + $q.Width / 2, $q.Y + $q.Height / 2); Start-Sleep -Milliseconds 300
    [Win]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); [Win]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 700
    Save-Shot "windows-$($size[0])-klick"
}
Open-Page "Pult-Einstellungen"
Press "Neu anfangen …"
Save-Shot "windows-schmal-neu-anfangen"
Press "Abbrechen"
[void]$p.CloseMainWindow()
if (-not $p.WaitForExit(8000)) { Stop-Process -Id $p.Id }
