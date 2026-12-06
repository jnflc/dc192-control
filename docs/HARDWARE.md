# Bridge-Hardware (ESP32-S3)

Verwendet wird ein ESP32-S3-DevKit **N16R8** (16 MB Flash, 8 MB PSRAM) mit zwei USB-C-Buchsen:

| ESP-Buchse | geht an | Zweck |
|---|---|---|
| **USB** (nativ, GPIO19/20) | vordere „USB PORT“-Buchse des Pults (USB-C-Stecker → USB-A-Adapter/Kabel) | RS-485-Datenleitung (D+ = A, D− = B) |
| **UART/COM** (CH343) | PC | Stromversorgung, Flashen, Verbindung zur Windows-App (921 600 Baud) |

Die Firmware schaltet die USB-Funktion der GPIO19/20 ab und verwendet die beiden Pins als UART1:

- Empfang auf D+.
- Beim Senden wird D+ direkt und D− invertiert getrieben (Pseudo-Differenz).
- Außerhalb des Sendens sind beide Pins hochohmig.

Getestet: Lesen und Schreiben des kompletten Pult-Speichers funktioniert so ohne weitere Bauteile.

## Hinweise und Verbesserungen

- **Pegel:** Das Pult zieht die Leitungen auf ca. 3,1–3,5 V. Für den ESP (3,3 V) ist das grenzwertig, hat aber im Test funktioniert. Für den Dauerbetrieb je einen **Serienwiderstand von 100–220 Ω** in D+ und D− einsetzen.
- **VBUS-Rückspeisung:** Ist der ESP über den PC versorgt und das Pult aus, speist der ESP über VBUS das Pult (Display zeigt „A“).
  - Abhilfe: VBUS-Ader im Kabel zum Pult auftrennen.
  - Alternative: den ESP *nur* über das Pult versorgen und dann WLAN statt USB zum PC nutzen.
- **Robuster:** Ein echter RS-485-Transceiver (z. B. MAX3485 / SP3485 an 3,3 V) zwischen ESP und Buchse:
  - RO → GPIO20 (RX), DI → GPIO20/TX, DE/RE → ein freier GPIO.
  - Dann in `link.cpp` die Richtungsumschaltung auf den DE-Pin legen.

## Optional: MIDI-Ausgang (DIN) für Live-Steuerung

GPIO17 = MIDI-TX (31 250 Baud). Beschaltung nach MIDI-Spezifikation für 3,3 V:

```
3V3 ── 33 Ω ── DIN-Pin 4
GPIO17 ── 10 Ω ── DIN-Pin 5
GND ── DIN-Pin 2 (Schirm)
```

Diese Buchse mit **MIDI IN** des Pults verbinden. In der App als Ausgang „Bridge (DIN-MIDI am ESP32)“ wählen.

## Firmware flashen

```powershell
cd firmware
python -m platformio run -t upload
```

Alternativ das fertige `dc192-bridge-merged.bin` aus den GitHub-Actions-Artefakten mit esptool an Adresse 0x0 schreiben:

```powershell
python -m esptool --chip esp32s3 --port COM6 write_flash 0x0 dc192-bridge-merged.bin
```

## Serielle Befehle (921 600 Baud, Zeilenende `\n`)

| Befehl | Wirkung |
|---|---|
| `INFO` | Status als JSON (`# INFO {...}`) |
| `RX` | Empfangszustand zurücksetzen |
| `GET` | Abbild ausgeben (`# IMG BEGIN`, 512 × `P aaaa <hex>`, `# IMG END`) |
| `PUT aaaa <256 hex>` | 128 Byte ins Abbild schreiben |
| `SEND [pause_ms]` | Abbild an das Pult senden (Standardpause 50 ms) |
| `ABORT` | Senden abbrechen |
| `WIFI ssid<TAB>passwort` / `WIFIOFF` | WLAN setzen/löschen |
| `MIDI <hex>` | Bytes am DIN-MIDI-Ausgang senden |
| `LVL` | Leitungspegel in mV |
| `FEED <text>` | Test: Text so einspeisen, als käme er vom Pult |

Ereignisse: `# EV rx n idx`, `# EV rxend n komplett`, `# EV tx pos gesamt`, `# EV txend pos ok`.

## HTTP-API (Port 80, `dc192.local`)

| Methode | Pfad | |
|---|---|---|
| GET | `/` | einfache Weboberfläche |
| GET | `/api/status` | Status-JSON |
| GET/PUT | `/api/image` | Abbild (65 536 Byte binär) |
| POST | `/api/receive` | Empfang zurücksetzen |
| POST | `/api/send?gap=50` | an das Pult senden |
| POST | `/api/abort` | abbrechen |
| POST | `/api/midi` | Body = Hex-Bytes |
| POST | `/api/wifi` | `ssid=…&pass=…` (Formular), danach Neustart |

mDNS: `dc192.local`, Dienst `_dc192._tcp`. Ohne WLAN-Konfiguration öffnet die Bridge den Access Point **DC192-Bridge** (Passwort `dc192bridge`, IP 192.168.4.1).
