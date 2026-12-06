# DC-192 Control

Szenen-Editor und Fernsteuerung für das DMX-Pult **Botex DC-192**. Es gibt eine Windows-11-App, eine iPad-/iPhone-App und eine ESP32-S3-Bridge.

```
 Windows-App ──USB/WLAN──┐
                         ├── ESP32-S3-Bridge ──RS-485── vordere „USB PORT“-Buchse ── DC-192
 iPad-App ─────WLAN──────┘          └──DIN-MIDI (optional)── MIDI IN ──────────────┘
```

- **Szenen lesen, bearbeiten und zurückschreiben:** alle 30 Bänke × 8 Szenen × 192 Kanäle, über die vordere Buchse des Pults. Die ist in Wahrheit RS-485 und kein USB, siehe [docs/PROTOCOL.md](docs/PROTOCOL.md).
- **Live-Steuerung per MIDI:** Bank, Szene, Chase, Audio, Auto, Blackout. Dazu ein MIDI-Monitor für die USB-MIDI-Buchse hinten.
- **Sicherungen** als `.bin`-Dateien im Rohformat des Pults (64 KiB).

## Inhalt

| Ordner | |
|---|---|
| `firmware/` | ESP32-S3-Firmware (PlatformIO, Arduino): RS-485-Link, WLAN, HTTP-API, mDNS, MIDI-Out |
| `windows/` | Windows-11-App (WinUI 3, .NET 8, entpackt/self-contained) |
| `ios/` | iPadOS/iOS-App (SwiftUI, CoreMIDI, Bonjour). Das Projekt wird mit XcodeGen erzeugt |
| `tools/` | Python-Werkzeuge (`dc192_link.py` für Lesen/Schreiben per Kommandozeile) |
| `captures/` | erste Speicher-Sicherung des Pults (Referenz) |
| `docs/` | Protokoll, Speicherformat, Hardware |

## Builds

GitHub Actions baut bei jedem Push:

- `DC192-ios-unsigned-ipa`: unsignierte `.ipa`, z. B. mit **SideStore** und kostenloser Apple-ID installieren
- `DC192Control-win-x64`: Windows-App, entpacken und `DC192Control.exe` starten
- `dc192-bridge-firmware`: `firmware.bin` und `dc192-bridge-merged.bin` (an 0x0 flashen)

Bei einem Tag `v*` landen die drei Dateien zusätzlich in einem GitHub-Release.

### Lokal bauen (Windows)

```powershell
cd windows\Dc192Control
dotnet publish -c Release -r win-x64 -p:Platform=x64 -o ..\..\dist\DC192Control-win-x64
```

Bei sehr langen Ordnerpfaden scheitert der WinUI-XAML-Compiler ohne Meldung. Dann das Repo per `subst` auf ein Laufwerk legen oder in einen kurzen Pfad klonen.

## Bedienung in Kürze

**Pult lesen:**
1. Schalter auf DMX.
2. FIXTURE 2 + FIXTURE 3 + SCENE 1 halten und einschalten → „rEAd“.
3. In der App „Vom Pult lesen“.
4. SCENE 7 + SCENE 8 halten, bis „101“ erscheint.

**Pult schreiben:**
1. FIXTURE 2 + FIXTURE 3 + SCENE 2 halten und einschalten → „rEAd“ blinkt.
2. In der App „An Pult senden“. Das Pult zeigt „reCe“, dann „101“.

Details: [docs/HARDWARE.md](docs/HARDWARE.md), [docs/PROTOCOL.md](docs/PROTOCOL.md).
