# Botex DC-192: Schnittstellen und Speicherformat

Alles hier wurde am echten Gerät (Thomann-Art. 391103) ermittelt und überprüft. Stand: 2026-12-06.

## 1. Vordere Buchse „USB PORT“: RS-485, kein USB

Die USB-A-Buchse vorne ist mechanisch USB, elektrisch aber eine **RS-485-Leitung**:

| USB-Pin | Signal |
|---|---|
| 1 VBUS | +5 V vom Pult |
| 2 D− | RS-485 **B** |
| 3 D+ | RS-485 **A** |
| 4 GND | Masse |

- **37 500 Baud, 8N1** (so am Pult gemessen; die Hersteller-Software nutzt nominell 38 400 Baud 8N2, siehe Abschnitt 1a), Halbduplex, ASCII-Text
- Ruhepegel: das Pult zieht beide Leitungen auf ca. 3,1 V hoch, solange es selbst nicht sendet. Sendet es, liegt D+ bei ≥ 3,1 V und D− bei ca. 1,3 V.
- Ein USB-Stick oder USB-Gerät wird **nicht** erkannt („Fail“). Das Originalzubehör (Botex „USB MEM stick“ / ULink) ist ein RS-485-Speicher.

### 1.1 Datenstrom (in beiden Richtungen gleich)

```
für addr = 0x0000, 0x0080, … 0xFF80 (512 Pakete):
    "5A5A5A5A" + "%04X" % addr + 128 Datenbytes als Großbuchstaben-Hex (256 Zeichen) + "NNNNNNNNNN"
Abschluss:
    "5A5A5A5A" "A5A5A5A5" "END"
```

Ein kompletter Durchlauf umfasst 142 355 Zeichen, also rund 38 s reine Leitungszeit.

### 1.2 Pult → Empfänger (Speicher auslesen)

1. Schalter MIDI/DMX auf **DMX**, Pult aus.
2. **FIXTURE 2 + FIXTURE 3 + SCENE 1** gedrückt halten und einschalten. Das Display zeigt „rEAd“.
3. **SCENE 7 + SCENE 8** zusammen drücken. Halten ist nicht nötig, die Übertragung läuft danach von selbst weiter (am Pult beobachtet 2026-12-16). Am Ende zeigt das Display „101“.

### 1.3 Sender → Pult (Speicher schreiben)

1. Schalter auf **DMX**, Pult aus.
2. **FIXTURE 2 + FIXTURE 3 + SCENE 2** gedrückt halten und einschalten. „rEAd“ blinkt, das Pult hört zu.
3. Den Datenstrom senden. Während des Empfangs zeigt das Pult „reCe“, danach „101“.
4. Pult aus- und wieder einschalten.

Pausen zwischen den Paketen werden toleriert; getestet mit bis zu 200 ms. Die Bridge sendet bis Firmware 3.6 mit 50 ms Pause, ab 4.0 ohne (am Pult noch nicht geprüft).

## 1a. Original-Zubehör: ULink-Kabel und USave (Analyse 2026-12-07)

Quelle: ADJ-Installationspaket `dmxoperator192_setup_rev1.zip` (Programm `Operator192.exe`, 2006, C++/MFC). Ausgewertet wurden nur die Strings und das Disassembly, das Programm wurde nicht gestartet.

- **ULink** ist ein FTDI-USB-Seriell-Kabel mit RS-485-Ausgang. Im EEPROM steht die Gerätebeschreibung `ncw_usb_dmx`. Die Software öffnet es per D2XX (`FT_OpenEx` mit dieser Beschreibung).
- Einstellungen für die Pult-Übertragung: **38 400 Baud, 8 Datenbits, 2 Stoppbits, keine Parität, keine Flusskontrolle**, Timeouts 500/3000 ms. Am Pult gemessene 37 500 Baud liegen 2,4 % daneben, beides funktioniert.
- **USave interpretiert die Daten nicht.** Empfangen: in 256-Byte-Blöcken lesen und unverändert in die Datei schreiben. Senden: die Datei unverändert in 510-Byte-Blöcken schreiben, **ohne Pausen**. Eine USave-Datei ist also der rohe ASCII-Paketstrom (wie `captures/dump_raw_stream.txt`), kein 64-KiB-Abbild.
- **UStick** (`ncw_dmx20`) ist ein eigener FTDI-FT245-Speicherstick mit Dateien FL01…FL08. Er wird mit anderen Befehlen bei 1 MBaud angesprochen, die hier nicht weiter untersucht sind.
- `X_Rainbow.exe` im selben Paket gehört zu einer LED-Lampen-Steuerung und hat mit dem Pult nichts zu tun.
- Folgerung: Ein handelsüblicher FTDI-USB-RS-485-Adapter (38 400 8N2 oder 37 500 8N1) ersetzt das ULink-Kabel, wenn die PC-Software den Paketstrom selbst erzeugt bzw. aufzeichnet.

## 2. Speicherbild (64 KiB)

| Adresse | Inhalt |
|---|---|
| `0x0000–0x00FF` | `FF` |
| `0x0100` | **Einstellungen**, siehe 2.2 |
| `0x0200 + n·0x100` | **Chase n** (n = 0…11): `N`, N Step-Bytes, `~N` (Komplement von N), `99 66`. Rest des Blocks: Altdaten, bedeutungslos |
| `0x0E00 + s·0x100` | **Szene s** = Bank·8 + Szene (s = 0…239) |

### 2.1 Szenenblock (256 Byte)

| Offset | Inhalt |
|---|---|
| `+0x00` | `99 66`: Marke „Szene belegt“ |
| `+0x02 … +0xC1` | 192 Kanalwerte 0…255, geräteweise: Gerät f (0…11), Kanal c (0…15) liegt bei `+2 + f·16 + c` (entspricht DMX-Kanal f·16 + c + 1) |
| `+0xC2` | `99 66`: Endmarke |
| `+0xC4 … +0xFF` | `00` |

Nie belegte Szenen enthalten Werksmüll ohne Marken (z. B. `FF FF FF F9 FF FF FF F5 00 …` oder `00 37 37 …`). Die Apps behandeln einen Block ohne beide Marken als leer. Beim Bearbeiten legen sie ihn mit Marken und Nullen neu an.

Der Speicher verhält sich wie ein 24C512-EEPROM (64 KiB, 128-Byte-Seiten = Paketgröße).

### 2.2 Einstellungsblock (`0x0100`)

Bestätigt am Pult durch Vergleich mehrerer Abbilder (2026-12-15/16).

| Offset | Inhalt |
|---|---|
| `0x0100` | `AA 55 AA 55`: Kopfmarke |
| `0x0104` | MIDI-Kanal, ab 0 gezählt (`00` = Kanal 1, `0F` = Kanal 16) |
| `0x0105` | Fade-Modus: `00` = ALL (Fader wirkt auf alle Kanäle), `FF` = ONLY (nur Pan/Tilt) |
| `0x0106 + f·8` | Joystick-Zuordnung für Gerät f (0…11), 8 Byte, siehe unten |
| `0x0166 … 0x01C5` | immer `00`, auch nachdem alle bekannten Einstellungen geändert wurden: ungenutzt, unverändert lassen |
| `0x01C6` | `99 66`: Endmarke |
| `0x01C8 … 0x01FF` | Füllwerte, bisher immer gleich |

Jedes Byte der Joystick-Zuordnung enthält die Kanalnummer im Gerät (1…16), `00` = nicht zugeordnet. Je Feld gibt es nur einen Kanal, eine neue Zuordnung ersetzt die alte:

| Byte | Funktion | Anzeige am Pult |
|---|---|---|
| 0 / 1 | Pan fein / grob | PL / PH |
| 2 / 3 | Pan fein / grob, umgekehrt | PL / PH mit REVERSE |
| 4 / 5 | Tilt fein / grob | TL / TH |
| 6 / 7 | Tilt fein / grob, umgekehrt | TL / TH mit REVERSE |

Beispiel: Gerät 2 mit Pan grob/fein auf Kanal 1/2 und Tilt grob/fein auf 3/4 = `02 01 00 00 04 03 00 00`. Alle acht Felder und Kanäle über 8 sind am Pult geprüft.

### 2.3 Chases

- Chase-Format (bestätigt 2026-12-06 durch Differenz-Experiment am Pult):
  - Block: `N` (Anzahl Steps, 0 = leer), dann N Bytes, dann `~N` (0xFF − N), dann `99 66`. Danach können alte Bytes eines früher längeren Chase stehen.
  - Step-Byte = `Szene << 5 | Bank` (Szene 0…7, Bank 0…29). Beispiel: Bank 1 Szene 3 = `40`, Bank 2 Szene 5 = `81`.
  - Die Steps verweisen auf Szenen, sie enthalten keine Kanalwerte. Eine ganze Bank aufnehmen ([Music/Bkc]+[Midi/Rec]) legt 8 Steps an, auch für leere Szenen.
  - Beispiel Chase 2: `03 40 81 40 FC 99 66` = B1S3, B2S5, B1S3.
- Fade, Speed und das getippte Tempo (TAP) werden nicht gespeichert.

## 3. Hintere Buchse USB-B: USB-MIDI (CH345)

- Erscheint als „USB MIDI“ (Eingang) und „MIDIOUT2 (USB MIDI)“ (Ausgang), klassenkonform, braucht keinen Treiber.
- **Schalter auf MIDI:** Das Pult arbeitet als Controller und meldet Tastendrücke als Note On auf Kanal 1 (Velocity 0x40 beim Drücken, 0x00 beim Loslassen). Dazu kommen CC0/CC3 und Program Change.
- **Schalter auf DMX:** Über USB gesendete Noten haben **keine Wirkung**. Steuern geht nur über die DIN-Buchse MIDI IN.

## 4. MIDI-Steuerung (DIN MIDI IN, Schalter auf DMX)

| Note | Funktion |
|---|---|
| 0–11 | Chase 1–12 |
| 12–19 | Szene 1–8 |
| 20–49 | Bank 1–30 |
| 50 | Audio |
| 51 | Auto |
| 52 | Blackout |

Ein über MIDI gestarteter Chase läuft nur mit Auto (Note 51) von selbst weiter, die Reihenfolge ist egal. Das Tempo bestimmt der Speed-Regler (0,1 s bis 10 min je Schritt): Steht er auf langsam, scheint der Chase zu stehen. Auto und Blackout schalten um, nach dem Einschalten sind Auto aus und Blackout an (geprüft 2026-12-16).

Der MIDI-Kanal ist am Pult einstellbar (1–16).
