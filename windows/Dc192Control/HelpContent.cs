namespace Dc192Control;

internal static class HelpContent
{
    public const string Text =
"""
SO FUNKTIONIERT ES

Die vordere „USB PORT“-Buchse des Botex DC-192 ist kein USB, sondern eine RS-485-Datenleitung (37 500 Baud), über die das Pult seinen kompletten Speicher (64 KB: alle 240 Szenen, 12 Chases, Einstellungen) ausgeben und wieder annehmen kann. Die ESP32-S3-Bridge steckt in dieser Buchse und gibt die Daten an diese App weiter – per USB-Kabel oder WLAN.

SZENEN BEARBEITEN
• Arbeitsablauf: „Vom Pult lesen“ → Szenen bearbeiten → „An Pult senden“.
• 30 Bänke × 8 Szenen. Jede Szene enthält 192 Kanalwerte (12 Geräte × 16 Kanäle, DMX 1–192).
• Ein Punkt hinter der Szenennummer („3·“) bedeutet: die Szene ist im Pult leer. Sobald du einen Regler bewegst, wird sie angelegt.
• Die App speichert den aktuellen Stand automatisch. Jedes gelesene Abbild wird zusätzlich unter Dokumente\DC-192 Sicherungen abgelegt.
• „Speichern“ / „Öffnen“ arbeiten mit .bin-Dateien (genau 65 536 Byte, Rohformat des Pults).

FARBEN
• Das Pult kennt nur Kanalwerte. Welche Kanäle einer Lampe Rot, Grün, Blau usw. sind, legst du pro Gerät in der App fest: oben in der Gerätekarte den Lampentyp wählen (z. B. „Dimmer + RGB + Strobe“) oder die Belegung als Buchstabenfolge eintragen.
  Buchstaben ab Kanal 1: R G B W (Weiß) A (Amber) U (UV) D (Dimmer) S (Strobe), „-“ = sonstiger Kanal. Beispiel „DRGBS“ = Kanal 1 Dimmer, 2–4 RGB, 5 Strobe.
• Danach erscheint „Farbe“: Schnellwahl oder Farbrad. Die App setzt die passenden Kanäle; ein Weißkanal übernimmt den Weißanteil, ein Dimmer auf 0 wird auf voll gestellt.
• Mehrere Zellen in einem Gerät (z. B. LED-Leiste „RGBWRGBWRGBWRGBW“): Wiederholt sich eine Farbe in der Belegung, beginnt ein neues Segment. Jedes Segment bekommt über seinen Reglern einen eigenen Farbwähler; „Alle N Segmente“ färbt das ganze Gerät.
• „Farbe für alle Geräte“ färbt alle Geräte mit Farbkanälen in der aktuellen Szene gleich.
• Die Lampentypen werden nur in der App gespeichert (nicht im Pult).

CHASES
• Ein Chase ist eine Liste von Verweisen auf Szenen (bis 240 Steps). Ändert man eine Szene, ändern sich alle Steps, die auf sie zeigen.
• Seite „Chases“: links den Chase wählen, rechts Bank und Szene einstellen und „Step hinzufügen“. Neue Steps landen hinter dem markierten Step, sonst am Ende. „Ganze Bank hinzufügen“ fügt alle 8 Szenen der Bank ein, wie [Music/Bkc] + [Midi/Rec] am Pult.
• Reihenfolge per Ziehen oder „Nach oben/unten“. Doppelklick auf einen Step öffnet die Szene im Editor.
• Tempo und Überblendung (SPEED, FADE TIME) sind Regler am Pult und werden nicht gespeichert.

PULT LESEN (Pult → App)
1. Schalter MIDI/DMX auf DMX, Pult aus.
2. FIXTURE 2 + FIXTURE 3 + SCENE 1 gedrückt halten und einschalten → Display „rEAd“.
3. In der App „Vom Pult lesen“ klicken.
4. SCENE 7 + SCENE 8 gedrückt halten, bis „101“ erscheint. Die Daten fließen nur, solange beide Tasten gehalten werden.

PULT SCHREIBEN (App → Pult)
1. Schalter auf DMX, Pult aus.
2. FIXTURE 2 + FIXTURE 3 + SCENE 2 gedrückt halten und einschalten → „rEAd“ blinkt.
3. In der App „An Pult senden“. Das Pult zeigt „reCe“ und am Ende „101“.
4. Pult aus- und wieder einschalten.
Achtung: Schreiben ersetzt den gesamten Pult-Speicher. Vorher lesen = Sicherung.

LIVE-STEUERUNG
Im DMX-Betrieb hört das Pult auf seiner DIN-Buchse MIDI IN (Kanal einstellbar, Standard 1):
Noten 0–11 = Chase 1–12, 12–19 = Szene 1–8, 20–49 = Bank 1–30, 50 = Audio, 51 = Auto, 52 = Blackout.
Die hintere USB-Buchse („USB MIDI“) sendet nur im MIDI-Betrieb (Schalter auf MIDI) – dann meldet das Pult seine Tastendrücke an den Computer, nimmt aber keine Befehle an.
Als Ausgang eignet sich ein USB-MIDI-Interface an MIDI IN des Pults oder die Bridge selbst (DIN-Buchse an GPIO17, siehe Hardware-Anleitung).

BRIDGE
• USB: Das USB-Kabel am UART-Anschluss des ESP32-S3 (CH343, z. B. COM6).
• WLAN: Ohne eingerichtetes Netz spannt die Bridge „DC192-Bridge“ auf (Passwort dc192bridge, http://192.168.4.1). Nach dem Einrichten ist sie als http://dc192.local erreichbar; dort gibt es auch eine einfache Weboberfläche zum Sichern.
""";
}
