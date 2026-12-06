# Builds the Windows app and installs it to a fixed folder with a Start menu shortcut.
# Usage (from the repo root):  powershell -ExecutionPolicy Bypass -File tools\install-local.ps1
# Settings and working copy live separately in %LOCALAPPDATA%\DC192Control and are not touched.
param(
    [string]$Target = (Join-Path $env:LOCALAPPDATA "Programs\DC192Control")
)
$ErrorActionPreference = "Stop"
$repo = Split-Path $PSScriptRoot -Parent

$running = Get-Process DC192Control -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($Target, [StringComparison]::OrdinalIgnoreCase) }
if ($running) { throw "DC192Control läuft aus $Target (PID $($running.Id -join ', ')). Bitte zuerst schließen." }

# The WinUI XAML compiler fails on long paths: build from a short substituted drive if needed.
$proj = Join-Path $repo "windows\Dc192Control"
$drive = $null
if ($proj.Length -gt 80) {
    foreach ($l in "Q","R","S","T","U","V","W") {
        $existing = (subst | Where-Object { $_ -like "$($l):\*" })
        if ($existing -and $existing -like "*=> $repo") { $drive = "$($l):"; break }
        if (-not $existing -and -not (Test-Path "$($l):\")) { subst "$($l):" $repo; $drive = "$($l):"; break }
    }
    if ($drive) { $proj = "$drive\windows\Dc192Control" }
}

$tmp = Join-Path $env:TEMP "DC192Control-publish"
if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
dotnet publish $proj -c Release -r win-x64 -p:Platform=x64 -o $tmp
if ($LASTEXITCODE -ne 0) { throw "Build fehlgeschlagen." }

if (Test-Path $Target) { Remove-Item -Recurse -Force $Target }
New-Item -ItemType Directory -Force (Split-Path $Target -Parent) | Out-Null
Move-Item $tmp $Target

$lnk = Join-Path ([Environment]::GetFolderPath("Programs")) "DC-192 Control.lnk"
$sh = New-Object -ComObject WScript.Shell
$s = $sh.CreateShortcut($lnk)
$s.TargetPath = Join-Path $Target "DC192Control.exe"
$s.WorkingDirectory = $Target
$s.IconLocation = Join-Path $Target "Assets\app.ico"
$s.Description = "DC-192 Control"
$s.Save()

Write-Host "Installiert: $Target"
Write-Host "Startmenü: $lnk"
