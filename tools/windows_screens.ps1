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
  [DllImport("user32.dll")] public static extern void keybd_event(byte k, byte s, uint f, UIntPtr e);
  [StructLayout(LayoutKind.Sequential)] public struct P { public int X, Y; }
  [StructLayout(LayoutKind.Sequential)] public struct Touch {
    public int type; public uint id, frame, flags; public IntPtr device, target; public P at, himetric, raw, himetricRaw;
    public uint time, history; public int input; public uint keys; public ulong counter; public int button;
    public uint touchFlags, mask; public R contact, contactRaw; public uint orientation, pressure; }
  [DllImport("user32.dll", SetLastError = true)] public static extern bool InitializeTouchInjection(uint max, uint mode);
  [DllImport("user32.dll", SetLastError = true)] public static extern bool InjectTouchInput(uint n, [In] Touch[] t);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
  // A real mouse event; SetCursorPos alone is not reported to the app while a button is held.
  public static void Mouse(int x, int y) {
    mouse_event(0x8001, (int)Math.Ceiling(x * 65536.0 / GetSystemMetrics(0)), (int)Math.Ceiling(y * 65536.0 / GetSystemMetrics(1)), 0, UIntPtr.Zero);
  }
  // Fingers side by side: down at (x1,y1), along to (x2,y2), up again.
  public static void Swipe(int fingers, int x1, int y1, int x2, int y2) {
    const int steps = 40;
    for (int k = 0; k <= steps + 1; k++) {
      var t = new Touch[fingers];
      int m = Math.Min(Math.Max(k - 3, 0), steps - 8);   // rests at the beginning and at the end
      for (int i = 0; i < fingers; i++) {
        t[i].type = 2; t[i].id = (uint)i;
        t[i].at.X = x1 + (x2 - x1) * m / (steps - 8) + (fingers > 1 ? i * 40 - 20 : 0);
        t[i].at.Y = y1 + (y2 - y1) * m / (steps - 8);
        t[i].flags = k == 0 ? 0x10006u : k <= steps ? 0x20006u : 0x40000u;
      }
      if (!InjectTouchInput((uint)fingers, t)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
      System.Threading.Thread.Sleep(20);
    }
  }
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

function Find-Tile([int]$Bank, [int]$Scene) {
    foreach ($n in "Bank $Bank · Szene $Scene", "Bank $Bank · Szene $Scene, leer") {
        $e = $A::FromHandle($h).FindFirst($sub, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $n)))
        if ($e) { return $e }
    }
    throw "scene $Bank/$Scene not found"
}
function Get-Middle([int]$Bank, [int]$Scene) { $q = (Find-Tile $Bank $Scene).Current.BoundingRectangle; , @([int]($q.X + $q.Width / 2), [int]($q.Y + $q.Height / 2)) }
# A real drag with the left mouse button along the points, resting on the last one.
function Move-Mouse([object[]]$Points, [int]$Rest = 100) {
    $f = $Points[0]
    [void][Win]::SetCursorPos($f[0], $f[1]); Start-Sleep -Milliseconds 300
    [Win]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 100
    foreach ($t in $Points | Select-Object -Skip 1) {
        foreach ($k in 1..20) { [Win]::Mouse([int]($f[0] + ($t[0] - $f[0]) * $k / 20), [int]($f[1] + ($t[1] - $f[1]) * $k / 20)); Start-Sleep -Milliseconds 20 }
        $f = $t
    }
    Start-Sleep -Milliseconds $Rest
    [Win]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 700
}
function Get-Selected {
    foreach ($e in $A::FromHandle($h).FindAll($sub, [System.Windows.Automation.Condition]::TrueCondition)) { if ($e.Current.Name -match '^(\d+) ausgewählt$') { return [int]$Matches[1] } }
    return 0
}
function Assert-Selected([int]$Want, [string]$Step) {
    $got = Get-Selected
    if ($got -ne $Want) { throw "dragging, ${Step}: $got selected instead of $Want" }
    "ok dragging, ${Step}: $got"
}

if (-not [Win]::InitializeTouchInjection(5, 3)) { throw "no touch input: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }
foreach ($size in @(@("gross", 1400, 900), @("schmal", 900, 760))) {
    [void][Win]::MoveWindow($h, 0, 0, $size[1], $size[2], $true); [void][Win]::SetForegroundWindow($h)
    $n = 0
    foreach ($page in "Szenen", "Geräte", "Chases", "Live", "Pult", "KI-Zugriff", "Bridge", "Hilfe") {
        Open-Page $page
        Save-Shot "windows-$($size[0])-$((++$n))"
    }
    Open-Page "Szenen"
    Press "Alle Szenen"
    Save-Shot "windows-$($size[0])-alle-szenen"
    Move-Mouse (Get-Middle 1 2), (Get-Middle 2 4)
    Assert-Selected 11 "from nothing"
    Save-Shot "windows-$($size[0])-ziehen"
    Move-Mouse (Get-Middle 3 1), (Get-Middle 3 6), (Get-Middle 3 1)
    Assert-Selected 12 "turned back to the start"
    Move-Mouse (Get-Middle 1 3), (Get-Middle 1 8)
    Assert-Selected 6 "taken out"
    Press "Fertig"
    $keys = @{ ctrl = 0x11; shift = 0x10 }
    foreach ($c in @("ctrl", 1, 2, 1), @("shift", 2, 3, 10), @("ctrl", 1, 5, 9)) {
        [Win]::keybd_event($keys[$c[0]], 0, 0, [UIntPtr]::Zero)
        Move-Mouse @(, (Get-Middle $c[1] $c[2]))
        [Win]::keybd_event($keys[$c[0]], 0, 2, [UIntPtr]::Zero); Start-Sleep -Milliseconds 300
        Assert-Selected $c[3] "$($c[0]) + click"
    }
    Press "Fertig"
    $a1 = Get-Middle 1 2; $b1 = Get-Middle 2 4
    [Win]::Swipe(2, $a1[0], $a1[1], $b1[0], $b1[1]); Start-Sleep -Milliseconds 700
    Assert-Selected 11 "two fingers"
    Save-Shot "windows-$($size[0])-zwei-finger"
    $a1 = Get-Middle 1 3; $b1 = Get-Middle 1 8
    [Win]::Swipe(2, $a1[0], $a1[1], $b1[0], $b1[1]); Start-Sleep -Milliseconds 700
    Assert-Selected 5 "two fingers, taken out"
    $a1 = Get-Middle 7 3
    [Win]::Swipe(1, $a1[0], $a1[1], $a1[0], $a1[1] - 150); Start-Sleep -Milliseconds 1500
    if ((Get-Middle 7 3)[1] -gt $a1[1] - 60) { throw "one finger did not scroll" }
    Assert-Selected 5 "one finger scrolls"
    [Win]::Swipe(1, $a1[0], $a1[1] - 150, $a1[0], $a1[1] + 120); Start-Sleep -Milliseconds 1500
    Press "Fertig"
    $r = New-Object Win+R; [void][Win]::GetWindowRect($h, [ref]$r)
    $from = Get-Middle 1 1
    Move-Mouse $from, @($from[0], ($r.B - 25)) 4000
    $n2 = Get-Selected
    if ($n2 -lt 120) { throw "dragging: the page did not scroll along ($n2 selected)" }
    "ok dragging, scrolled along: $n2"
    Save-Shot "windows-$($size[0])-ziehen-rand"
    Press "Fertig"
    Press "Zurück zur Szene"   # opened again, the page starts at the top
    Press "Alle Szenen"
    Start-Sleep -Milliseconds 700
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
# several chases (Ctrl + real click) and several devices ("Auswählen", as with touch)
function Get-Items([string]$Id) {
    $l = $A::FromHandle($h).FindFirst($sub, (New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $Id)))
    if (-not $l) { throw "list $Id not found" }
    , @($l.FindAll($sub, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))))
}
function Click-Item($e, [switch]$Ctrl) {
    $q = $e.Current.BoundingRectangle
    if ($Ctrl) { [Win]::keybd_event(0x11, 0, 0, [UIntPtr]::Zero) }
    [void][Win]::SetCursorPos($q.X + 40, $q.Y + $q.Height / 2); Start-Sleep -Milliseconds 300
    [Win]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); [Win]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 300
    if ($Ctrl) { [Win]::keybd_event(0x11, 0, 2, [UIntPtr]::Zero) }
    Start-Sleep -Milliseconds 500
}
function Assert-Text([string]$Text, [string]$Step) {
    $e = $A::FromHandle($h).FindFirst($sub, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $Text)))
    if (-not $e) {
        Save-Shot "windows-fehler"
        foreach ($x in $A::FromHandle($h).FindAll($sub, [System.Windows.Automation.Condition]::TrueCondition)) { if ($x.Current.Name -match 'ausgewählt|Gerät') { "  shown: $($x.Current.Name)" } }
        throw "${Step}: '$Text' not shown"
    }
    "ok ${Step}"
}
function Undo-Key { [Win]::keybd_event(0x11, 0, 0, [UIntPtr]::Zero); [Win]::keybd_event(0x5A, 0, 0, [UIntPtr]::Zero); [Win]::keybd_event(0x5A, 0, 2, [UIntPtr]::Zero); [Win]::keybd_event(0x11, 0, 2, [UIntPtr]::Zero); Start-Sleep -Milliseconds 700 }
[void][Win]::MoveWindow($h, 0, 0, 1400, 900, $true); [void][Win]::SetForegroundWindow($h)
Open-Page "Chases"
$items = Get-Items "ChaseListView"
Click-Item $items[0]
Click-Item $items[2] -Ctrl
Click-Item $items[3] -Ctrl
Assert-Text "3 Chases ausgewählt" "chases, ctrl + click"
Save-Shot "windows-chases-auswahl"
Press "Leeren"
Save-Shot "windows-chases-geleert"
Undo-Key
Open-Page "Geräte"
foreach ($i in 1..3) { Press "Gerät hinzufügen" }
Press "Auswählen" -Toggle
$items = Get-Items "DeviceList"
"devices in the list: $($items.Count)"
foreach ($e in $items) { $o = $null; if ($e.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$o) -and -not $o.Current.IsSelected) { Click-Item $e } }
Assert-Text "$($items.Count) Geräte ausgewählt" "devices, picked like with touch"
Save-Shot "windows-geraete-auswahl"
Press "Löschen"
Save-Shot "windows-geraete-geloescht"
Undo-Key
Open-Page "Pult"
Press "Neu anfangen …"
Save-Shot "windows-schmal-neu-anfangen"
Press "Abbrechen"
[void]$p.CloseMainWindow()
if (-not $p.WaitForExit(8000)) { Stop-Process -Id $p.Id }
