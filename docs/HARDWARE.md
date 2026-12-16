# Bridge-Hardware

Die Bridge ist ein ESP32-Board, dessen **native USB-Buchse** direkt in die vordere „USB PORT“-Buchse des Pults gesteckt wird (USB-C-Stecker → USB-A, Kabel oder Adapter). Diese Buchse ist RS-485, kein USB. Die Firmware schaltet die USB-Funktion ab und nutzt die beiden Datenleitungen als UART1:

- Empfang auf D+.
- Beim Senden wird D+ direkt und D− invertiert getrieben (Pseudo-Differenz).
- Außerhalb des Sendens sind beide Pins hochohmig.

Strom bekommt die Bridge über dieselbe Buchse vom Pult. Getestet: Lesen und Schreiben des kompletten Pult-Speichers funktioniert ohne weitere Bauteile.

Zwei Varianten, gleiche Firmware-Quelle (`firmware/src/board.h`):

| | **ESP32-C3** (z. B. „SuperMini“) – empfohlen | **ESP32-S3** DevKit N16R8 |
|---|---|---|
| Build | `pio run -e c3` | `pio run -e s3` |
| D− / D+ | GPIO18 / GPIO19 | GPIO19 / GPIO20 |
| Verbindung zur App | **Bluetooth LE** und/oder **WLAN** | Bluetooth LE, WLAN und USB-Kabel am UART-Anschluss (CH343, 921 600 Baud) |
| MIDI-Ausgang (Standard) | GPIO0 (bis Firmware 3.3: GPIO7) | GPIO17 |
| BOOT-Taste | GPIO9 | GPIO0 |
| Abbild-Puffer | RAM | PSRAM |

Der C3 hat nur eine USB-Buchse. Steckt sie im Pult, gibt es keine Kabelverbindung zum PC – die Apps verbinden sich per Bluetooth oder WLAN.

## Funk und Einstellungen

Alle Einstellungen liegen im Flash der Bridge (NVS) und lassen sich aus beiden Apps ändern (Windows: Seite „Verbindung“ → „Bridge-Einstellungen“; iPad: Verbindung → Bridge-Einstellungen), außerdem über die Weboberfläche und die Befehle `CFG`/`SET`. Änderungen gelten nach einem Neustart der Bridge; die Apps starten sie nach dem Speichern selbst neu und verbinden sich wieder.

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `ble` | 1 | Bluetooth an/aus (App-Verbindung und BLE-MIDI) |
| `ble_name` | `DC192-Bridge` | Bluetooth-Name (1–29 Zeichen) |
| `wifi` | 1 | WLAN an/aus |
| `ssid` / `pass` | leer | Heimnetz. Das Passwort wird nie ausgelesen (`pass_set` zeigt nur, ob eins gespeichert ist) |
| `ap` | 1 | eigenes Netz öffnen, wenn das Heimnetz nicht erreichbar ist |
| `ap_ssid` / `ap_pass` | `DC192-Bridge` / `dc192bridge` | eigenes Netz; leeres Passwort = offenes Netz, sonst 8–63 Zeichen |
| `host` | `dc192` | Hostname, erreichbar als `dc192.local` |
| `tx_gap` | 0 (bis 3.6: 50) | Pause zwischen zwei Paketen beim Senden ans Pult (ms, 0–1000). Ein früher gespeicherter Wert bleibt |
| `baud` | 37500 | Baudrate zum Pult |
| `midi_pin` | 0 (C3) / 17 (S3) | GPIO des DIN-MIDI-Ausgangs |

Regeln:

- WLAN und Bluetooth können nicht beide aus sein; die Firmware lehnt das ab.
- Ist WLAN an, aber kein Heimnetz eingetragen, öffnet die Bridge immer ihr eigenes Netz. Ebenso, wenn das Heimnetz nicht erreichbar ist und Bluetooth aus ist – so bleibt sie immer erreichbar.
- **Notfall-Reset:** BOOT-Taste in den ersten 10 Sekunden nach dem Einstecken 1 Sekunde halten. Dann sind WLAN (mit eigenem Netz) und Bluetooth wieder an; die übrigen Einstellungen bleiben.
- `FACTORY` setzt alle Einstellungen auf Standard zurück.

## Hinweise und Verbesserungen

- **Pegel:** Das Pult zieht die Leitungen auf ca. 3,1–3,5 V. Für den ESP (3,3 V) ist das grenzwertig, hat aber im Test funktioniert. Für den Dauerbetrieb je einen **Serienwiderstand von 100–220 Ω** in D+ und D− einsetzen.
- **VBUS-Rückspeisung (S3):** Ist der ESP über den PC versorgt und das Pult aus, speist der ESP über VBUS das Pult (Display zeigt „A“).
  - Abhilfe: VBUS-Ader im Kabel zum Pult auftrennen.
  - Alternative: den ESP *nur* über das Pult versorgen und dann WLAN oder Bluetooth nutzen.
- **Robuster:** Ein echter RS-485-Transceiver (z. B. MAX3485 / SP3485 an 3,3 V) zwischen ESP und Buchse:
  - RO → RX-Pin, DI → TX-Pin, DE/RE → ein freier GPIO.
  - Dann in `link.cpp` die Richtungsumschaltung auf den DE-Pin legen.

## MIDI

**DIN-Ausgang (optional):** MIDI-TX mit 31 250 Baud am `midi_pin`. Beschaltung nach MIDI-Spezifikation für 3,3 V:

```
3V3 ── 33 Ω ── DIN-Pin 4
GPIO0 (C3) bzw. GPIO17 (S3) ── 10 Ω ── DIN-Pin 5
GND ── DIN-Pin 2 (Schirm)
```

Diese Buchse mit **MIDI IN** des Pults verbinden. In der Windows-App als Ausgang „Bridge (DIN-MIDI am ESP32)“ wählen; die iPad-App nutzt die Bridge, wenn kein anderes MIDI-Ziel gewählt ist.

Beim C3 liegt der MIDI-Ausgang auf UART0. GPIO21 (der übliche TX-Pin) ist absichtlich nicht der Standard, weil der ROM-Bootloader dort beim Start Text ausgibt, der als MIDI-Müll beim Pult ankäme.

**Live-Modus (ab 3.4, WLAN):** Solange Bluetooth läuft, muss der ESP32 den WLAN-Sparmodus eingeschaltet lassen; jedes Paket wartet dann bis zu etwa 100 ms und mehr. Die Apps schicken MIDI deshalb per UDP an Port 1920 und halten die Bridge mit Lebenszeichen im Live-Modus, solange die Seite „Live-Steuerung“ offen ist: Bluetooth pausiert, der Sparmodus ist aus, die Sendeleistung sinkt auf 15 dBm (gab im Test weniger Ausreißer). Gemessen auf einem C3 bei etwa −70 dBm: typisch 3–4 ms bis zur Bridge, rund 70 % der Pakete unter 5 ms, einzelne bis über 100 ms. 60 s nach dem letzten Paket kommt Bluetooth zurück. Ist eine App per Bluetooth verbunden, bleibt es beim normalen Betrieb. Ist Bluetooth in den Einstellungen aus, ist der Sparmodus immer aus.

Datagramm: `44 4C` Typ Folge-Nr. (2 Byte, LSB zuerst) [MIDI-Bytes, höchstens 64]; Typ `4B` = Lebenszeichen, `4D` = MIDI. Antwort: `44 4C 41` Folge-Nr. und 1 Byte Live-Modus (0/1), danach 4 Byte Ankunftszeit (`micros()`, LSB zuerst; für Messungen). Ohne Antwort wiederholt der Absender das Paket mit derselben Folge-Nr.; die Bridge spielt es nur einmal. `/api/status` meldet `live` und `"ble":"paused"`.

**BLE-MIDI:** Die Bridge meldet sich zusätzlich als Standard-Bluetooth-MIDI-Gerät. Was z. B. ein iPad oder eine DAW per BLE-MIDI schickt, geht am DIN-Ausgang raus.

## Firmware flashen

**Am einfachsten mit der Windows-App:** Seite „Bridge“ → „Neue Bridge per USB einrichten …“. Sie erkennt ESP32-C3 (ab 4 MB Flash) und ESP32-S3 (16 MB) über den Bootloader im Chip, schreibt alle Teile, vergleicht die MD5-Summen und lässt die Einstellungen (NVS) stehen, wenn man sie nicht zurücksetzt. Die folgenden Wege sind für andere Systeme oder die Kommandozeile.

```powershell
cd firmware
python -m platformio run -e c3 -t upload
```

Fertige Dateien gibt es in den GitHub-Actions-Artefakten bzw. im Release: `dc192-bridge-c3-merged.bin` und `dc192-bridge-s3-merged.bin`, jeweils an Adresse 0x0 schreiben:

```powershell
python -m esptool --chip esp32c3 write_flash 0x0 dc192-bridge-c3-merged.bin
```

**ESP32-C3 erneut flashen:** Die Firmware gibt die USB-Pins für das Pult frei, deshalb erscheint der C3 im Betrieb nicht mehr als COM-Port. Zum Flashen BOOT gedrückt halten, das Board an den PC stecken, BOOT loslassen. Dann ist der Bootloader-Port da.

Das „merged“-Abbild überschreibt auch den Einstellungsbereich (NVS, 0x9000–0xDFFF). Wer die Einstellungen behalten will, schreibt die Teile einzeln:

```powershell
python -m esptool --chip esp32c3 write_flash 0x0 bootloader.bin 0x8000 partitions.bin 0xe000 boot_app0.bin 0x10000 firmware.bin
```

### Update über die App (ab Firmware 3.3)

Ab 3.3 hat der C3 zwei App-Bereiche (`min_spiffs.csv`, je 1,9 MB; vorher `huge_app.csv` ohne Update-Platz), der S3 hatte sie schon (`default_16MB.csv`). Die Apps enthalten die passende `…-app.bin` und spielen sie auf der Seite „Bridge“ per WLAN (`POST /api/update`), USB oder Bluetooth (`OTA`-Befehle) auf. Die Bridge prüft das Abbild (Prüfsumme, Chiptyp) erst am Ende und startet nur dann neu; bei Abbruch läuft die alte Firmware weiter. Beim Update per WLAN pausiert ab 3.4 Bluetooth, weil der Arbeitsspeicher sonst zu knapp ist (mit 3.3 brach der Upload auf einem C3 ab). Firmware-Dateien tragen die Kennung `DC192-FW:<version>:<c3|s3>;`, daran erkennen die Apps Version und Board.

Einmalig nötig: der Umstieg von Firmware vor 3.3 per USB (C3 wegen der neuen Partitionstabelle mit allen Teilen, S3 reicht `firmware.bin` an 0x10000).

## Befehle (Zeilenende `\n`)

Über Bluetooth (Dienst unten) und beim S3 zusätzlich über den UART-Anschluss mit 921 600 Baud.

| Befehl | Wirkung |
|---|---|
| `INFO` | Status als JSON (`# INFO {...}`) |
| `CFG` | alle Einstellungen als JSON (`# CFG {...}`) |
| `SET schlüssel wert` | Einstellung speichern (`# OK set …` oder `# ERR set …: Grund`) |
| `RESTART` / `R` | Neustart nach ca. 0,6 s |
| `FACTORY` | alle Einstellungen auf Standard, Neustart |
| `RX` | Empfangszustand zurücksetzen |
| `GET` | Abbild ausgeben (`# IMG BEGIN`, 512 × `P aaaa <hex>`, `# IMG END`) |
| `PUT aaaa <256 hex>` | 128 Byte ins Abbild schreiben |
| `BIN` | fragt nach binären Blöcken (`# OK bin 2048` = größter Block), ab 4.0; ältere Firmware antwortet `# ERR unknown …` |
| `GETB` | Abbild binär ausgeben: `# IMGB 65536`, Zeilenende, 65 536 Byte, `# IMG END`, ab 4.0 |
| `PUTB <adresse hex> <n>` | danach folgen n Byte fürs Abbild; Antwort `# OK aaaa` wie bei `PUT`, ab 4.0 |
| `SEND [pause_ms]` | Abbild an das Pult senden (ohne Angabe: `tx_gap`) |
| `ABORT` | Senden abbrechen |
| `WIFI ssid<TAB>passwort` / `WIFIOFF` | Heimnetz setzen/löschen (alt, wie `SET ssid`/`SET pass`) |
| `MIDI <hex>` | Bytes am DIN-MIDI-Ausgang senden |
| `LVL` | Leitungspegel in mV (nur S3) |
| `FEED <text>` | Test: Text so einspeisen, als käme er vom Pult |
| `LOG` | Ereignisprotokoll der Bridge (`# L …`-Zeilen, dann `# LOG END`) |
| `WIFISCAN` | WLAN-Netze in Reichweite (`# SCAN [{"ssid","rssi","ch","open"},…]` oder `# ERR scan: …`) |
| `OTA BEGIN <größe>` | Firmware-Update starten (`# OK ota begin` / `# ERR ota: …`), ab 3.3 |
| `OTA W <offset hex> <hex>` | bis 512 Byte schreiben, Offset muss lückenlos folgen (`# OK ota <offset>`) |
| `OTAB <offset hex> <n>` | wie `OTA W`, danach folgen n Byte; ab 4.0 |
| `OTA END` | Abbild prüfen, als Startabbild setzen und neu starten (`# OK ota end`) |
| `OTA ABORT` | Update abbrechen |

Die binären Befehle brauchen halb so viele Daten wie die Hex-Befehle. Die Apps benutzen sie nur über Bluetooth: Am UART-Anschluss können Ereigniszeilen dazwischenkommen. Fehlt der Rest eines Blocks 5 s lang, verwirft ihn die Bridge (`# ERR bin: unvollstaendig`).

Ereignisse: `# EV rx n idx`, `# EV rxend n komplett`, `# EV tx pos gesamt`, `# EV txend pos ok`.

## Bluetooth LE

| | UUID | |
|---|---|---|
| Dienst „DC192 Bridge“ | `0d1c0001-8b8e-4f6a-9c2b-3f1d2c192000` | Befehlskanal (Firmware 3.0 hatte ihn in der Werbung) |
| RX | `0d1c0002-8b8e-4f6a-9c2b-3f1d2c192000` | Write / Write without response: Befehlstext, Zeilen mit `\n` |
| TX | `0d1c0003-8b8e-4f6a-9c2b-3f1d2c192000` | Notify: Antwortzeilen, in MTU-große Stücke geteilt |
| BLE-MIDI | `03b80e5a-ede8-4b33-a751-6ce34ec4c700` / `7772e5db-3868-4112-a1a9-f2669d106bf3` | Standard-BLE-MIDI |

Werbung (31-Byte-Grenze): Werbepaket = BLE-MIDI-Dienst + Herstellerdaten `FF FF 44 43` („DC“, daran erkennen die Apps die Bridge); Scan-Antwort = voller Name (bis 29 Zeichen). Firmware 3.0 hatte stattdessen den Befehlsdienst und nur 11 Zeichen Name.

Die Bridge bietet eine MTU bis 517 Byte an. Keine Kopplung nötig. Beide Apps verbinden sich automatisch neu, wenn die Verbindung abreißt (außer nach „Trennen“).

## HTTP-API (Port 80, `dc192.local`)

| Methode | Pfad | |
|---|---|---|
| GET | `/` | Weboberfläche mit Status und allen Einstellungen |
| GET | `/api/status` | Status-JSON |
| GET | `/api/config` | alle Einstellungen (JSON, Passwörter nur als `pass_set`/`ap_pass_set`) |
| POST | `/api/config` | Formularfelder `schlüssel=wert`; Antwort `{"ok":true\|false,"errors":[…]}` |
| POST | `/api/restart` | Neustart |
| GET/PUT | `/api/image` | Abbild (65 536 Byte binär) |
| POST | `/api/receive` | Empfang zurücksetzen |
| POST | `/api/send[?gap=ms]` | an das Pult senden |
| POST | `/api/abort` | abbrechen |
| POST | `/api/midi` | Body = Hex-Bytes |
| POST | `/api/wifi` | `ssid=…&pass=…` (alt), danach Neustart |
| GET | `/api/log` | Ereignisprotokoll (Text) |
| GET | `/api/scan` | WLAN-Netze in Reichweite (JSON; 409 mit Meldung, während ans Pult gesendet wird) |
| POST | `/api/update` | Body = Firmware (`…-app.bin`), ab 3.3; danach Neustart. `/api/status` meldet `"ota":true` und `"board_key"` |

## Pult-Abbild (ab Firmware 3.6)

Das zuletzt vollständig empfangene oder hochgeladene Abbild liegt im Flash (Bereich `spiffs`, zwei Plätze zu 64 KB) und bleibt ohne Strom erhalten. Ein neues Abbild ersetzt es erst, wenn es vollständig ist. `/api/image` antwortet mit 404 und `/api/send` mit 409, solange es noch keines gibt.

## Diagnose (ab Firmware 3.2)

- Der Status (`INFO`, `/api/status`) enthält zusätzlich `wifi_error` (Grund, warum das Heimnetz nicht verbindet, z. B. „Passwort falsch“ oder „Netz nicht gefunden“), `rssi`, `ap_ip`, `uptime_s`, `heap` und `reset` (Grund des letzten Neustarts).
- Die Bridge führt ein Protokoll der letzten 80 Ereignisse im RAM: WLAN-Verbindung und -Fehler, Bluetooth verbinden/trennen, Einstellungen (Passwörter maskiert), Neustart, Pult-Übertragungen. Abrufbar über `LOG`, `/api/log`, die Weboberfläche („Protokoll“) und in beiden Apps über „Diagnose“. Dort steht auch das App-Protokoll; „Kopieren“ bzw. „Teilen“ gibt alles als Text weiter. Ab 3.5 stehen nach einem Absturz oder Neustart die letzten 16 Zeilen davor mit `(vorher)` am Anfang (nicht nach Stromausfall). Hängt die Firmware länger als 45 s, startet sie sich selbst neu. Antwortet der Router nicht mehr, meldet sich die Bridge neu an; bei mehreren WLAN-Sendern mit gleichem Namen nimmt sie den stärksten.
- Beide Apps zeigen den WLAN-Fehler in der Statuszeile und haben neben dem SSID-Feld eine Netzsuche.

mDNS: `<host>.local`, Dienst `_dc192._tcp`. Eigenes Netz: **DC192-Bridge**, Passwort `dc192bridge`, IP 192.168.4.1.

## Firmware 4.0.0: ESP-IDF statt Arduino

- Gebaut wird mit ESP-IDF v6.0.3: in dessen Terminal `python build.py` im Ordner `firmware/`. Ergebnis in `firmware/out/`. PlatformIO wird nicht mehr gebraucht; ältere Angaben dazu gelten bis 3.6.0.
- HTTP-API, Befehle, Bluetooth-Dienste, Einstellungen, Pult-Abbild und Flash-Aufteilung sind wie bei 3.6.0. Der Bootloader ist weiter der von 3.6.0 (`firmware/boot/`), weil Updates per Funk ihn nicht austauschen.
- **Aufbau:** Drei eigene Tasks. `main` führt alles aus, was die Apps wollen, und schläft, bis es etwas zu tun gibt. `link` empfängt und sendet am Pult-Anschluss, unabhängig davon, womit `main` gerade beschäftigt ist. `live` nimmt MIDI per UDP an. Nicht gebrauchte Teile von ESP-IDF sind in `sdkconfig.defaults` abgeschaltet (TLS, Zertifikate, Bluetooth-Suche, weitere WLAN-Anmeldeverfahren); WPA2 und WPA3 im Heimnetz bleiben.
- **WLAN nach dem Start:** Die Bridge merkt sich den letzten WLAN-Sender, wenn er gut zu empfangen war (ab −75 dBm), und verbindet sich direkt mit ihm. Das dauert unter 1 s statt 5 s. Antwortet er 2,5 s lang nicht, sucht sie wie bisher nach allen.
- **Senden ans Pult** ohne Pause und mit 2 Stoppbits wie die Originalsoftware: rechnerisch 42 s statt 64 s. Am Pult noch nicht geprüft; bricht das Schreiben ab, in der App die Sendepause wieder auf 50 ms stellen.
- **Rückfall:** Nach einem Update bestätigt sich die neue Firmware erst, wenn sie 15 s läuft und eine App sie erreicht hat, oder vor einem gewollten Neustart. Startet die Bridge vorher neu (Absturz, Strom weg), läuft wieder die vorige Firmware.
- Zurück auf 3.6.0: in der App `dc192-bridge-<board>-app.bin` aus Release v1.15.0 aufspielen.
- Tests ohne Hardware: `firmware/test/run_host_tests.py` und `firmware/test/emulator.py` (QEMU; ohne WLAN, Bluetooth und Pult-Timing).
- Test an einer echten Bridge über WLAN: `firmware/test/bridge.py <IP>` (nicht am Pult, der Test sendet). Läuft mit 3.6.0 und 4.0.0. Damit ein C3 am PC per USB erreichbar bleibt, gibt es `python build.py --usb c3`; die normale Firmware belegt den USB-Anschluss für RS-485.
- Auf einem C3 geprüft (2026-12-16): WLAN, HTTP-API, Live-Modus, Updates in beide Richtungen, Rückfall, eigenes Netz ohne Heimnetz. Noch nicht geprüft: Bluetooth-Verbindung und BLE-MIDI, Lesen und Senden am Pult, echtes S3-Board.
