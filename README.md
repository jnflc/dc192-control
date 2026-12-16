# DC-192 Control

Szenen-Editor und Fernsteuerung für das DMX-Pult **Botex DC-192**. Es gibt eine Windows-11-App, eine iPad-/iPhone-App und eine kleine ESP32-Bridge (ESP32-C3 oder ESP32-S3), die im Pult steckt.

```
 Windows-App ──Bluetooth/WLAN/(USB)──┐
                                     ├── ESP32-Bridge ──RS-485── vordere „USB PORT“-Buchse ── DC-192
 iPad-App ─────Bluetooth/WLAN────────┘        └──DIN-MIDI (optional)── MIDI IN ──────────────┘
```

- **Szenen lesen, bearbeiten und zurückschreiben:** alle 30 Bänke × 8 Szenen × 192 Kanäle, über die vordere Buchse des Pults. Die ist in Wahrheit RS-485 und kein USB, siehe [docs/PROTOCOL.md](docs/PROTOCOL.md).
- **Geräte:** Scheinwerfer, Nebelmaschinen und andere DMX-Geräte mit Namen, DMX-Startadresse, Kanalzahl und Kanalbelegung anlegen (Helligkeit, RGB, Weiß, Amber, UV, Strobe, Regler mit eigenem Namen, Schalter mit eigenem An-/Aus-Wert, Auswahl fester Werte). Kombinierte Geräte (z. B. Nebelmaschine mit Licht) entstehen durch Anhängen von Bausteinen; ein neues Gerät übernimmt die Belegung des vorherigen. Mehrteilige Geräte wie eine Multibar (ein DMX-Anschluss, mehrere Scheinwerfer, gemeinsamer Speed-Regler) werden als Gruppe angelegt: jedes Teil ein eigenes Gerät, die gemeinsamen Kanäle in einem Gerät „Steuerung“, in den Szenen alles in einer Karte. In den Szenen stellt man dann pro Gerät Farbe (Schnellwahl oder Farbrad, bei LED-Leisten pro Segment), Helligkeit und Strobe ein; die einzelnen DMX-Kanäle sind eingeklappt erreichbar. Die Geräteliste speichert nur die App; sie lässt sich als JSON zwischen Windows und iPad austauschen.
- **Mehrere Szenen auf einmal:** „Alle Szenen“ zeigt alle Bänke mit ihren Farben; dort lassen sich Szenen und ganze Bänke auswählen, leeren, kopieren und zu einem Chase hinzufügen. Änderungen lassen sich zurücknehmen.
- **Chase-Editor:** Steps durch Anklicken der Szenen zusammenstellen, ganze Bänke einfügen, umsortieren, löschen. Format siehe [docs/PROTOCOL.md](docs/PROTOCOL.md).
- **Live-Steuerung per MIDI:** Bank, Szene, Chase, Audio, Auto, Blackout. Dazu ein MIDI-Monitor für die USB-MIDI-Buchse hinten.
- **Bridge-Einstellungen aus den Apps:** Bluetooth und WLAN einzeln an/aus, Namen, Heimnetz, eigenes Netz, Hostname, Sendepause, Baudrate, MIDI-Pin. Siehe [docs/HARDWARE.md](docs/HARDWARE.md).
- **Firmware-Update der Bridge aus den Apps** (Seite „Bridge“, ab Firmware 3.3): Die Apps bringen die passende Firmware mit und spielen sie per WLAN, USB oder Bluetooth auf.
- **Sicherungen** als `.bin`-Dateien im Rohformat des Pults (64 KiB). „Neu anfangen“ leert die App und sichert vorher den Stand.

## Inhalt

| Ordner | |
|---|---|
| `firmware/` | Bridge-Firmware für ESP32-C3 und ESP32-S3 (ESP-IDF 6.0.3, ab Firmware 4.0.0; bauen mit `python build.py` in `firmware/`): RS-485-Link, Bluetooth LE (Befehle + BLE-MIDI), WLAN, HTTP-API, mDNS, MIDI-Out, Einstellungen im Flash |
| `windows/` | Windows-11-App (WinUI 3, .NET 8, entpackt/self-contained) |
| `ios/` | iPadOS/iOS-App (SwiftUI, CoreBluetooth, CoreMIDI, Bonjour), ab iPadOS 26. Das Projekt wird mit XcodeGen erzeugt und in GitHub Actions mit Xcode 27 gebaut |
| `tools/` | Python-Werkzeuge (`dc192_link.py` für Lesen/Schreiben per Kommandozeile) |
| `shared/` | gemeinsame Beschreibung der KI-Werkzeuge für beide Apps |
| `captures/` | erste Speicher-Sicherung des Pults (Referenz) |
| `docs/` | Protokoll, Speicherformat, Hardware, KI-Zugriff |

## Builds

GitHub Actions baut bei jedem Push:

- `DC192-ios-unsigned-ipa`: unsignierte `.ipa`, z. B. mit **SideStore** und kostenloser Apple-ID installieren
- `DC192Control-win-x64`: Windows-App, entpacken und `DC192Control.exe` starten
- `dc192-bridge-firmware`: `dc192-bridge-c3-merged.bin` und `dc192-bridge-s3-merged.bin` (an 0x0 flashen) sowie die reinen App-Images

Bei einem Tag `v*` landen die Dateien zusätzlich in einem GitHub-Release.

### Lokal bauen (Windows)

```powershell
cd windows\Dc192Control
dotnet publish -c Release -r win-x64 -p:Platform=x64 -o ..\..\dist\DC192Control-win-x64
```

Fest installieren (Ordner `%LOCALAPPDATA%\Programs\DC192Control` plus Startmenü-Eintrag „DC-192 Control“):

```powershell
powershell -ExecutionPolicy Bypass -File tools\install-local.ps1
```

Bei sehr langen Ordnerpfaden scheitert der WinUI-XAML-Compiler ohne Meldung. Dann das Repo per `subst` auf ein Laufwerk legen oder in einen kurzen Pfad klonen.

## Bedienung in Kürze

**Pult lesen:**
1. Schalter auf DMX.
2. FIXTURE 2 + FIXTURE 3 + SCENE 1 halten und einschalten → „rEAd“.
3. In der App „Vom Pult lesen“ (Windows: oben auf jeder Seite, iPad: oben rechts unter „Lesen/Senden“).
4. SCENE 7 + SCENE 8 einmal zusammen drücken und warten, bis „101“ erscheint (etwa 40 s).

**Pult schreiben:**
1. FIXTURE 2 + FIXTURE 3 + SCENE 2 halten und einschalten → „rEAd“ blinkt.
2. In der App „An Pult senden“. Die App zeigt an, wenn Änderungen noch nicht am Pult sind. Das Pult zeigt „reCe“, dann „101“.

**Szenen mit einer KI erstellen:** Beide Apps enthalten einen MCP-Server, über den ein KI-Programm deiner Wahl Szenen, Chases und Geräte bearbeiten kann. Er ist ab Werk aus. Anleitung: [docs/KI-ZUGRIFF.md](docs/KI-ZUGRIFF.md).

Details: [docs/HARDWARE.md](docs/HARDWARE.md), [docs/PROTOCOL.md](docs/PROTOCOL.md).

## Teststand (2026-12-07)

| Punkt | Stand |
|---|---|
| Pult-Speicher lesen und schreiben über die vordere Buchse | **am Pult bestätigt** (mit der Vorgänger-Firmware, „reCe“ → „101“) |
| Firmware v2: Datenstrom vom Pult in ein Abbild umsetzen | bitgenau geprüft, mit dem aufgezeichneten echten Pult-Datenstrom (`FEED`) |
| Firmware v2: Abbild per USB hochladen und zurücklesen | geprüft, Daten identisch |
| WLAN/HTTP der Bridge | Access-Point-Start geprüft, HTTP-Zugriff im Heimnetz noch nicht getestet |
| Windows-App | Szenen-Editor mit echten Pult-Daten, USB-Verbindung, alle Seiten geprüft |
| iOS-App | auf dem iPad über Bluetooth am Pult bestätigt (2026-12-16): Live, Lesen, Szene und Chase bearbeiten, Senden, Fehlermeldung bei Stromausfall |
| MIDI-Ausgang (App → Pult) | am Pult bestätigt (2026-12-16) |
| Wirkung am Licht | mit einer RGBW-Lampe (4 LEDs) geprüft (2026-12-16): Farben, Helligkeit, Fade ALL/ONLY, Joystick, Chases |
| Pult-Einstellungen, „Vom Pult lesen“ auf jeder Seite (v1.16) | Windows gegen eine nachgebaute Bridge mit echtem Pult-Abbild geprüft: Einstellungen richtig gelesen, beim Senden ändern sich nur die geänderten Bytes, Live-Seite übernimmt den MIDI-Kanal. iPad nur gebaut |
| KI-Zugriff (v1.17) | `tools/test_mcp.py` besteht gegen die Windows-App und gegen die iPad-App im Simulator; Windows zusätzlich mit dem offiziellen Python-SDK (stdio und HTTP) und einer KI (Claude Haiku), die fünf Szenen und einen Chase fehlerfrei angelegt hat. Noch nicht getestet: fertige KI-Programme wie Claude Desktop, ein echtes iPad, die Live-Steuerung am Pult |
| Aufgeräumte Oberfläche (v1.18) | Bildschirmfotos aller Seiten aus dem Simulator (iPad, iPhone) und von Windows (`tools/ios_screens.py`, `tools/windows_screens.ps1`, beim manuellen Start des Builds). Nicht auf einem echten iPad getestet |
| Chase-Format | entschlüsselt per Differenz-Experiment am Pult; Editor Windows geprüft (Bytes identisch zum Pult-Format), iOS nur gebaut, bearbeiteter Chase ans Pult gesendet und dort abgespielt (2026-12-15) |
| Fade/Speed | werden nicht gespeichert (reine Live-Fader) |
| Einstellungsblock 0x0100 | entschlüsselt am Pult (MIDI-Kanal, Fade-Modus, Joystick-Zuordnung), siehe docs/PROTOCOL.md |
| Pult lesen/schreiben mit Firmware v2 | **am Pult bestätigt** (Rückmeldung 2026-12-06) |
| Firmware v3 (ESP32-C3) | baut für C3 und S3; auf den C3 geflasht, startet (USB-Pins werden freigegeben). Bluetooth/WLAN am C3 noch nicht getestet – der Entwicklungs-PC hat weder Bluetooth noch WLAN |
| Windows: Bluetooth-Verbindung | gebaut; Suche meldet fehlendes Bluetooth sauber; Verbindung mit echter Bridge noch nicht getestet |
| Automatisch neu verbinden | Windows gegen nachgebaute Bridge geprüft (Verlust nach ca. 8 s erkannt, Neuversuch alle 4 s, nach „Trennen“ kein Neuversuch); iOS nur gebaut |
| Bluetooth-Name | Firmware 3.1 wirbt den vollen Namen (3.0 kürzte auf 11 Zeichen); iPad-Suche hat die Bridge mit 3.0 gefunden (Rückmeldung 2026-12-07) |
| Windows: Bridge-Einstellungen | gegen eine nachgebaute Bridge (HTTP) geprüft: laden, ändern, speichern, Neustart, automatisch wiederverbinden |
| iOS: Bluetooth | am Pult bestätigt (2026-12-16) |
| Farbwahl inkl. Segmente | Windows geprüft (Anzeige, Farbrad, Segmentleisten); iOS nur gebaut |
| Diagnose, WLAN-Fehlergrund, Netzsuche (Firmware 3.2) | Firmware baut; Windows gegen nachgebaute Bridge geprüft (Status, Protokoll, Netzsuche, verständliche Fehlermeldungen); iOS nur gebaut; am echten C3 noch nicht getestet (muss neu geflasht werden) |
| iPad: Tastatur ausblenden, kleine Fenster | nur gebaut (Tippen außerhalb eines Textfelds blendet die Tastatur aus; die Ansichten brechen in schmalen Fenstern um) |
| iPad: Geräte (v1.7) | nur gebaut, mit Xcode 27.2 / iOS-27-SDK. Geräte mit Name, DMX-Startadresse (1–192), 1–32 Kanälen und Kanalbelegung; Szenen-Seite mit Farbwählern und Reglern pro Gerät, einzelne Kanäle eingeklappt, freie Kanäle separat. Alte Lampentypen pro FIXTURE-Block werden beim ersten Start in Geräte übernommen. Mindestversion jetzt iPadOS 26 |
| Windows: Geräte (v1.8) | geprüft: Übernahme der alten Lampentypen, Gerät anlegen/umbenennen/Typ/Adresse, Überschneidungswarnung, Belegungsübersicht, Gerätekarten (Farbe, Helligkeit, Strobe, Einzelkanäle synchron), schmales Fenster. Export/Import der Geräteliste (gleiches JSON wie iPad) nur gebaut, nicht über die Dateiauswahl getestet |
| Stabiles WLAN (Firmware 3.5) | auf dem C3 geprüft (2026-12-15): rund 30-mal getrennt und neu verbunden, immer von selbst zurück, meist nach 4 bis 6 s; Update per WLAN bei schwachem Signal ohne Abbruch. Der Live-Modus über Bluetooth aus v1.14.0 ist wieder entfernt, er war nicht spürbar schneller |
| Pult-Abbild im Flash der Bridge (v1.15, Firmware 3.6) | auf dem C3 geprüft (2026-12-15/16): 87 statt 14 KB RAM frei, Laden über WLAN mit Bluetooth an jedes Mal vollständig (vorher Abbruch), Empfang vom echten Pult bytegenau, übersteht Stromausfall (auch mitten im Lesen) und abgebrochenen Upload, Firmware-Update in 13 s; Lesen und Senden über Bluetooth mit dem iPad. Nicht geprüft: S3 |
| Erstinstallation per USB (Windows, v1.13) | 19 Fälle gegen einen simulierten ESP-Bootloader bestanden (C3, S3, falscher Chip, zu kleiner Flash, Übertragungsfehler, Abbruch). Auf einem echten C3 über den Dialog installiert (29 s, Einstellungen blieben erhalten, Neustart ohne Ausstecken). Nicht geprüft: fabrikneues Board, S3 an echter Hardware |
| Live-Modus (v1.12, Firmware 3.4) | Auf einem C3 gemessen (500 Testpakete, −80 dBm): im Median 2,6 ms bis zur Bridge, 75 % unter 5 ms, höchstens 65 ms. Update per WLAN auf echter Hardware geprüft (zweimal). Windows gegen eine simulierte Bridge mit Paketverlust geprüft. Nicht geprüft: Reaktionszeit des Pults, S3, iPad nur gebaut |
| Gerätegruppen / Multibar (v1.11) | Windows geprüft (Testinstanz): Assistent „Mehrteiliges Gerät“ legt Steuerung + 4 × RGB auf freien Adressen an, Gruppenkarte in den Szenen mit gemeinsamem Speed-Regler, Farbknopf je Teil und „Farbe für alle Teile“. iPad nur gebaut. Dateiformat: neues optionales Feld `group` (ältere Versionen ignorieren es) |
| Bridge-Seite und Firmware-Update (v1.10) | Firmware 3.3 baut für C3 und S3 (C3 jetzt mit zwei App-Bereichen). Windows: Update über WLAN gegen eine simulierte Bridge geprüft (Übertragung, Neustart abwarten, neu verbinden, Version erkannt); Seite „Bridge“ und neue Reihenfolge geprüft. Die C3-Bridge ist per USB auf 3.3.0 geflasht (Einstellungen erhalten). Update per WLAN auf echter Hardware erst ab Firmware 3.4 zuverlässig. Nicht geprüft: Update per USB und Bluetooth, iPad nur gebaut |
| Geräte erweitert (v1.9) | Windows geprüft (Testinstanz mit eigenem Datenordner `DC192_DATA_DIR`): Schalter (Nebel, An-Wert 200) und Auswahl auf der Karte, neues Gerät übernimmt Belegung und Namen („Nebelmaschine 2“), Baustein anhängen, Kanalart auf Auswahl umstellen, JSON mit `extras`, freie Kanäle in Spalten. iPad nur gebaut. Dateiformat jetzt Version 2 (`extras` pro Kanal); ältere App-Versionen verlieren beim Import die Kanäle X/L |

Falls das Schreiben einmal abbricht, mit größerer Pause senden: `python tools/dc192_link.py COM6 write datei.bin` verwendet 50 ms, der serielle Befehl `SEND 200` 200 ms.
