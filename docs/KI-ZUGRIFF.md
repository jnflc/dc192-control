# KI-Zugriff (MCP)

Ein KI-Programm deiner Wahl kann in der App Szenen, Chases und Geräte lesen und bearbeiten. Voraussetzung: Das Programm unterstützt das [Model Context Protocol](https://modelcontextprotocol.io) (MCP).

Beispiele für Aufträge:
- „Baue in einer freien Bank acht ruhige Szenen für eine Andacht, warme Farben, höchstens 60 % Helligkeit.“
- „Mach aus Bank 5 einen Chase, der vor- und zurückläuft.“
- „Lege meine neue Lampe an, hier ist die Kanalliste aus dem Handbuch: …“

## Windows

1. Seite „KI-Zugriff“ öffnen und „Zugriff für KI-Programme“ einschalten.
2. „Konfiguration kopieren“ und in die MCP-Einstellungen des KI-Programms einfügen. Steht dort schon ein Block `mcpServers`, nur den Eintrag `dc192` ergänzen. Für Claude Code stattdessen „Befehl für Claude Code kopieren“ und im Terminal ausführen.
3. Das KI-Programm neu starten.

Das KI-Programm startet dann `DC192Control.exe --mcp`. Dieser Aufruf hat kein Fenster und reicht die Anfragen an die laufende App weiter; läuft sie nicht, startet er sie. Wird die App in einen anderen Ordner verschoben, muss die Konfiguration neu kopiert werden.

Programme, die eine Adresse erwarten, nutzen `http://127.0.0.1:19210/mcp` und den Header `Authorization: Bearer SCHLÜSSEL`. Beides steht unter „Verbindung über Adresse und Schlüssel“. Der Zugang ist nur von diesem PC aus erreichbar. Dienste, die sich aus dem Internet verbinden (z. B. Konnektoren auf Webseiten), erreichen ihn nicht.

## iPad

1. Seite „Pult“ → „KI-Zugriff“ → Zugriff einschalten. Fragt iPadOS nach dem lokalen Netzwerk, erlauben.
2. Adresse und Schlüssel in ein KI-Programm auf einem Computer im selben WLAN eintragen. Es muss MCP über HTTP mit eigenem Header unterstützen.
3. Die App geöffnet lassen. Im Hintergrund hält iPadOS den Zugang an; solange die App offen ist, sperrt sich das iPad nicht.

Die Verbindung ist nicht verschlüsselt. Nutze sie nur im eigenen WLAN. KI-Apps auf dem iPad selbst können sich in der Regel nicht verbinden, weil ihre Konnektoren über das Internet laufen.

## Was die KI darf

| Werkzeug | Wirkung |
|---|---|
| `get_overview`, `get_scenes` | Geräte, belegte Szenen, Chases, Pult-Einstellungen und einzelne Szenen lesen |
| `set_scenes` | eine oder mehrere Szenen anlegen oder ändern, nach Gerät und Farbe oder als einzelne DMX-Kanäle |
| `set_chase` | Schritte eines Chase festlegen |
| `save_device`, `delete_device` | Geräte in der App anlegen, ändern, löschen |
| `set_console_settings` | MIDI-Kanal, Fade-Modus, Joystick-Zuordnung |
| `undo` | die letzte Änderung der KI zurücknehmen |
| `load_from_bridge` | den letzten Pult-Stand aus der Bridge laden |
| `send_to_console` | öffnet nur das Fenster „An Pult senden“; gesendet wird erst, wenn du dort bestätigst |
| `play_live` | Bank, Szene, Chase, Auto, Audio oder Blackout am Pult auslösen; nur wenn „Live-Steuerung erlauben“ eingeschaltet ist |

- Änderungen betreffen nur den Stand in der App. Sie stehen dort in einer Liste und lassen sich zurücknehmen, bis die App beendet wird (höchstens die letzten 50).
- Was die KI liest, geht an den Anbieter des KI-Programms. WLAN-Daten und der Schlüssel sind nicht darunter.

## Für Entwickler

- Beschreibungen und Schemas beider Apps: `shared/mcp-tools.json`. Umsetzung: `windows/Dc192Control/Core/Mcp*.cs`, `ios/DC192/Mcp*.swift`.
- Protokoll: MCP 2026-07-28 (ohne Sitzung) und 2025-03-26 bis 2025-11-25 (mit `initialize`) auf derselben Adresse. Antworten sind einfaches JSON, keine Streams.
- Test gegen eine laufende **Testinstanz** (er legt Szenen und Geräte an und nimmt sie wieder zurück): `python tools/test_mcp.py ADRESSE SCHLÜSSEL`. Beim manuellen Start des Builds läuft er auch gegen die iPad-App im Simulator.
