namespace Dc192Control;

internal static class HelpContent
{
    public const string Text =
"""
# So funktioniert es

Die vordere „USB PORT“-Buchse des Botex DC-192 ist kein USB, sondern eine RS-485-Datenleitung (37 500 Baud), über die das Pult seinen kompletten Speicher (64 KB: alle 240 Szenen, 12 Chases, Einstellungen) ausgeben und wieder annehmen kann. Die Bridge (ESP32-C3 oder ESP32-S3) steckt in dieser Buchse und gibt die Daten an diese App weiter – per Bluetooth, WLAN oder (nur S3) USB-Kabel.

# Pult lesen (Pult → App)
1. Schalter MIDI/DMX auf DMX, Pult aus.
2. FIXTURE 2 + FIXTURE 3 + SCENE 1 gedrückt halten und einschalten → Display „rEAd“.
3. In der App „Vom Pult lesen“ klicken.
4. SCENE 7 + SCENE 8 einmal zusammen drücken und warten, bis „101“ erscheint (etwa 40 Sekunden).
„Vom Pult lesen“ und „An Pult senden“ stehen oben auf jeder Seite. Unter „Sicherung“ lädst du den letzten Pult-Stand aus der Bridge, ohne das Pult in den Lesemodus zu bringen.

# Pult schreiben (App → Pult)
1. Schalter auf DMX, Pult aus.
2. FIXTURE 2 + FIXTURE 3 + SCENE 2 gedrückt halten und einschalten → „rEAd“ blinkt.
3. In der App „An Pult senden“. Das Pult zeigt „reCe“ und am Ende „101“.
4. Pult aus- und wieder einschalten.
Achtung: Schreiben ersetzt den gesamten Pult-Speicher. Vorher lesen = Sicherung.

# Szenen bearbeiten
• Arbeitsablauf: „Vom Pult lesen“ → Szenen bearbeiten → „An Pult senden“.
• 30 Bänke × 8 Szenen. Jede Szene enthält 192 Kanalwerte (DMX 1–192; am Pult 12 FIXTURE-Tasten × 16 Kanäle).
• Unter jeder Szenennummer siehst du die Farben der Szene oder „leer“. Eine leere Szene wird angelegt, sobald du einen Regler bewegst. „Leeren“ macht eine Szene wieder leer.
• „Alle Szenen“ zeigt alle 30 Bänke untereinander. Ein Klick öffnet eine Szene. Mit „Auswählen“ (oder Strg+Klick, Umschalt+Klick für alles dazwischen) markierst du einzelne Szenen oder ganze Bänke und leerst oder kopierst sie zusammen oder fügst sie zu einem Chase hinzu. Schneller geht es mit gedrückter Maustaste über die Szenen ziehen, am Touchscreen mit zwei Fingern streichen. Beginnst du auf einer ausgewählten Szene, hebt das Ziehen die Auswahl auf. Nach dem Kopieren klickst du auf die Szene, ab der eingefügt werden soll. Rechtsklick (am Touchscreen: lange drücken) zeigt alle Befehle.
• Mehrere Szenen einfügen: nach dem Kopieren die Szene auswählen, ab der sie stehen sollen, dann „Einfügen“.
• Tasten in „Alle Szenen“: Strg+C kopieren, Strg+V einfügen, Entf leeren, Strg+A alle belegten auswählen, Esc Auswahl beenden.
• Die Pfeile oben (Strg+Z, Strg+Y) nehmen Änderungen an Szenen, Chases, Geräten und Pult-Einstellungen zurück und stellen sie wieder her, bis die App beendet wird.
• Ist „An Pult senden“ orange, hast du Änderungen, die noch nicht am Pult sind.
• Die App speichert den aktuellen Stand automatisch. Jeder gelesene Pult-Stand wird zusätzlich unter Dokumente\DC-192 Sicherungen abgelegt.
• „Sicherung“ → „Als Datei sichern“ und „Datei öffnen“ arbeiten mit .bin-Dateien (genau 65 536 Byte, Rohformat des Pults).
• „Sicherung“ → „Neu anfangen“ leert Szenen und Chases in der App, auf Wunsch auch Geräte und Pult-Einstellungen. Vorher legt die App unter Dokumente\DC-192 Sicherungen eine Sicherung an. Das Pult wird erst leer, wenn du danach „An Pult senden“ wählst.

# Geräte
• Das Pult kennt nur 192 Kanalwerte pro Szene. Welche Kanäle zu welchem Gerät gehören, legst du auf der Seite „Geräte“ fest: Name, Startadresse (wie am Gerät eingestellt), Anzahl Kanäle und was jeder Kanal bedeutet. Ein Typ wie „Dimmer + RGB + Strobe“ oder „Nebelmaschine“ füllt die Belegung vor. Ein neues Gerät übernimmt die Belegung des zuletzt gewählten Geräts.
• Kanalarten: Farben (Rot, Grün, Blau, Weiß, Amber, UV), Helligkeit, Strobe, „Regler“ (0–255), „Schalter (an/aus)“ mit je einem DMX-Wert für An und Aus (z. B. Nebel: An = 255, Aus = 0) und „Auswahl (feste Werte)“ mit benannten Werten aus dem Handbuch (z. B. Programm: Aus = 0, Sound = 100, Auto = 200).
• Jeder Kanal kann einen eigenen Namen bekommen (z. B. „Pan“, „Lüfter“). Benannte Regler, Schalter und Auswahlen stehen direkt auf der Gerätekarte.
• Kombinierte Geräte, z. B. eine Nebelmaschine mit Licht: „Baustein anhängen“ fügt hinten Kanäle an (RGB, Dimmer, Strobe, Nebel, Schalter, Regler, Auswahl, Pan + Tilt). Das ×-Symbol entfernt einen Kanal; die folgenden rücken nach.
• Mehrteilige Geräte, z. B. eine Multibar mit einem DMX-Anschluss, aber mehreren Scheinwerfern: „Mehrteiliges Gerät hinzufügen“ legt jedes Teil als eigenes Gerät an und die gemeinsamen Kanäle (Speed, Modus …) als Gerät „Steuerung“, alle in derselben Gruppe. In den Szenen stehen sie zusammen in einer Karte: oben die gemeinsamen Regler, darunter ein Farbknopf je Teil und „Farbe für alle Teile“. Über das Feld „Gruppe“ fasst du auch vorhandene Geräte zusammen.
• Überschneiden sich zwei Geräte, erscheint ein Warnzeichen. Die Übersicht „Belegung“ zeigt alle 192 Kanäle, eine Zeile pro FIXTURE-Taste am Pult.
• „Exportieren“ unter der Geräteliste speichert sie als .json-Datei; die iPad-App liest sie mit „Geräteliste importieren“ (und umgekehrt).
• Die Geräte werden nur in der App gespeichert, nicht im Pult. Die Lampentypen älterer Versionen werden beim ersten Start automatisch zu Geräten.

# Szenen: Farbe und Helligkeit
• Jedes Gerät hat eine Karte: „Farbe“ (Schnellwahl oder Farbrad), Regler für Helligkeit und Strobe, Schalter, Auswahlen und benannte Regler. Ein Weißkanal übernimmt den Weißanteil, ein Dimmer auf 0 wird auf voll gestellt.
• Menü „…“ der Karte: „Licht voll an“ stellt Farb-, Helligkeits- und unbenannte Kanäle auf 255 (Strobe, Schalter und Auswahl bleiben). „Alles aus“ setzt alles auf 0 und Schalter auf ihren Aus-Wert.
• Wiederholt sich eine Farbe in der Belegung (z. B. LED-Leiste „RGBWRGBW…“), beginnt ein neues Segment. Jedes Segment hat ein eigenes Farbfeld; „Farbe für alle N Segmente“ färbt das ganze Gerät.
• „Einzelne Kanäle“ klappt alle Kanäle des Geräts als Regler auf. Kanäle, die zu keinem Gerät gehören, stehen unten unter „Kanäle ohne Gerät“.
• „Farbe für alle Geräte“ färbt alle Geräte mit Farbkanälen in der aktuellen Szene gleich. Für mehrere Szenen auf einmal: „Alle Szenen“ → auswählen → „Farbe“.

# Chases
• Ein Chase ist eine Liste von Verweisen auf Szenen (bis 240 Steps). Ändert man eine Szene, ändern sich alle Steps, die auf sie zeigen.
• Seite „Chases“: links den Chase wählen, rechts die Bank wählen und auf eine Szene klicken. Neue Steps landen hinter dem markierten Step, sonst am Ende. „Ganze Bank hinzufügen“ fügt alle 8 Szenen der Bank ein, wie [Music/Bkc] + [Midi/Rec] am Pult.
• Mehrere Chases, Steps oder Geräte auf einmal: Strg+Klick, Umschalt+Klick oder „Auswählen“ (auch mit dem Finger). Entf leert oder löscht sie, Esc hebt die Auswahl auf, „Rückgängig“ nimmt es zurück.
• Reihenfolge per Ziehen oder „Nach oben/unten“. Doppelklick auf einen Step öffnet die Szene im Editor.
• Tempo und Überblendung (SPEED, FADE TIME) sind Regler am Pult und werden nicht gespeichert.

# Pult
• MIDI-Kanal, Wirkung von FADE TIME (alle Kanäle oder nur Pan/Tilt) und die Joystick-Zuordnung je FIXTURE-Taste. Sie gelten am Pult erst nach „An Pult senden“.
• Nach dem Lesen und Senden übernimmt die Live-Seite den MIDI-Kanal des Pults.

# Live
• Chases laufen nur mit „Auto“ von selbst weiter. Das Tempo bestimmt der SPEED-Regler am Pult; steht er auf langsam (bis 10 Minuten je Step), scheint der Chase zu stehen.
Im DMX-Betrieb hört das Pult auf seiner DIN-Buchse MIDI IN (Kanal einstellbar, Standard 1):
Noten 0–11 = Chase 1–12, 12–19 = Szene 1–8, 20–49 = Bank 1–30, 50 = Audio, 51 = Auto, 52 = Blackout.
Die hintere USB-Buchse („USB MIDI“) sendet nur im MIDI-Betrieb (Schalter auf MIDI) – dann meldet das Pult seine Tastendrücke an den Computer, nimmt aber keine Befehle an.
Als Ausgang eignet sich ein USB-MIDI-Interface an MIDI IN des Pults oder die Bridge selbst (DIN-Buchse an GPIO0 beim C3 bzw. GPIO17 beim S3, einstellbar; siehe Hardware-Anleitung). Über WLAN schaltet die Bridge (ab Firmware 3.4) in einen Live-Modus mit kurzer Verzögerung, solange diese Seite offen ist; Bluetooth pausiert dabei und kommt eine Minute nach dem Verlassen der Seite zurück.

# KI-Zugriff
• Ein KI-Programm deiner Wahl kann in dieser App Szenen erstellen, wenn es MCP unterstützt (Model Context Protocol, z. B. Claude). Beispiel: „Baue in einer freien Bank ein ruhiges Lauflicht in Blau und Türkis für alle Lampen.“
• Einrichten: Seite „KI-Zugriff“ → Zugriff einschalten → „Konfiguration kopieren“ und in die MCP-Einstellungen des KI-Programms einfügen, danach das Programm neu starten. Programme, die eine Adresse erwarten, verbinden sich über „Adresse und Schlüssel“.
• Die KI sieht deine Geräte mit Namen und Belegung. Je genauer sie auf der Seite „Geräte“ stehen, desto besser das Ergebnis.
• Sie ändert nur den Stand in dieser App. Jede Änderung steht auf der Seite und lässt sich zurücknehmen (bis die App beendet wird, höchstens die letzten 50). Zum Senden öffnet sie nur das Fenster „An Pult senden“; bestätigen musst du selbst.
• „Live-Steuerung erlauben“ ist getrennt schaltbar. Dann kann die KI Bänke, Szenen und Chases abspielen, die schon im Pult gespeichert sind.
• Der Zugang ist nur von diesem PC aus erreichbar. Was die KI liest (Geräte, Szenen, Einstellungen), geht an den Anbieter deines KI-Programms.

# Bridge
• Bluetooth: „Suchen“, Bridge wählen, „Verbinden“. Braucht Bluetooth am PC. Keine Kopplung nötig.
• WLAN: Ohne Heimnetz spannt die Bridge „DC192-Bridge“ auf (Passwort dc192bridge, http://192.168.4.1). Im Heimnetz ist sie als http://dc192.local erreichbar; dort gibt es auch eine Weboberfläche.
• USB (nur ESP32-S3): Kabel am UART-Anschluss (CH343, z. B. COM6).
• Bridge-Einstellungen (Seite „Bridge“): Bluetooth und WLAN einzeln an/aus, Namen, Heimnetz, eigenes Netz, Hostname, Sendepause, Baudrate, MIDI-Pin. Nach dem Speichern startet die Bridge neu und die App verbindet sich wieder. Beide Funkwege gleichzeitig aus geht nicht. „Netze suchen“ listet die WLANs in Reichweite der Bridge. „Diagnose …“ zeigt Status, Protokoll der Bridge und der App (z. B. warum das Heimnetz nicht verbindet) und kopiert alles in die Zwischenablage.
• Notfall: BOOT-Taste der Bridge in den ersten 10 Sekunden nach dem Einstecken 1 Sekunde halten → WLAN (eigenes Netz) und Bluetooth wieder an.

# Bridge-Firmware
• Die App bringt die passende Bridge-Firmware mit. Auf der Seite „Bridge“ unter „Firmware“ steht, welche Version in der Bridge läuft und welche in der App steckt. „Aktualisieren“ überträgt sie über die bestehende Verbindung: WLAN etwa 20 Sekunden, USB etwa eine halbe Minute, Bluetooth 2 bis 4 Minuten. Danach startet die Bridge neu und die App verbindet sich wieder. Die Einstellungen bleiben erhalten.
• Bricht die Übertragung ab oder ist die Datei kaputt, läuft die bisherige Firmware einfach weiter. Die Bridge prüft Prüfsumme und Chiptyp, bevor sie die neue Firmware startet.
• „Andere Datei …“ spielt eine „dc192-bridge-c3-app.bin“ bzw. „…-s3-app.bin“ aus einem GitHub-Release auf (nicht die „…-merged.bin“).
• Neue Bridge per USB einrichten (Seite „Bridge“): für neue Boards, für Firmware vor 3.3 und wenn eine Bridge nicht mehr startet. Geht mit ESP32-C3 und ESP32-S3 (16 MB Flash); ein leeres Board reicht, weitere Programme sind nicht nötig. Board aus dem Pult ziehen, per USB an den PC stecken, „Installieren“. Läuft auf dem C3 schon die Bridge-Firmware oder erscheint er nicht in der Liste: BOOT-Taste beim Einstecken gedrückt halten, dann loslassen.
• Dabei wird alles überschrieben, was vorher auf dem Board lief. Vorhandene Bridge-Einstellungen bleiben, außer du wählst „Einstellungen zurücksetzen“. Die App prüft vorher Chip und Speichergröße und vergleicht danach die Prüfsummen. Eine neue Bridge öffnet das WLAN „DC192-Bridge“ (Passwort dc192bridge) und ist per Bluetooth sichtbar; darüber trägst du dein Heimnetz ein.
""";
}
