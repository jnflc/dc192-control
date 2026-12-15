// DC-192 Bridge firmware v3 (ESP32-C3 or ESP32-S3)
//  - RS-485 link to the DC-192 front "USB PORT": receive memory dumps, send memory images (link.cpp)
//  - command line protocol over USB serial (S3 only, 921600 baud) and Bluetooth LE (ble.cpp)
//  - WLAN (station, access point fallback), mDNS <host>.local / _dc192._tcp, HTTP API
//  - MIDI out (DIN, 31250 baud), also fed by the BLE-MIDI service and by UDP with low latency (live.cpp)
//  - all settings in NVS, changeable with SET/CFG or /api/config (config.cpp)
//  - firmware update over the air: POST /api/update or OTA BEGIN/W/END on the command line

#include <Arduino.h>
#include <WiFi.h>
#include <WebServer.h>
#include <ESPmDNS.h>
#include "board.h"
#include "config.h"
#include "ble.h"
#include "link.h"
#include "live.h"
#include "blog.h"
#include <esp_system.h>
#include <esp_wifi.h>
#include <esp_task_wdt.h>
#include <lwip/etharp.h>
#include <lwip/netif.h>
#include <lwip/tcpip.h>
#ifdef LIVE_DIAG
#include <esp_partition.h>
#endif
#include <Update.h>

#define FW_VERSION "3.5.0"
// Marker the apps search for in a firmware file to show its version and board before updating.
static const char FW_TAG[] = "DC192-FW:" FW_VERSION ":" BOARD_KEY ";";

#if HAS_SERIAL_CONSOLE
static HardwareSerial& MIDI_UART = Serial2;
#else
static HardwareSerial& MIDI_UART = Serial;   // UART0, routed to the MIDI pin
#endif

// The library waits only 1 s for the next piece of an upload; with a weak signal that aborts firmware updates.
class HttpServer : public WebServer {
 public:
  using WebServer::WebServer;
  void patient() { _currentClient.setTimeout(20); }
};
static HttpServer g_http(80);
static bool g_wifiUp = false;
static uint32_t g_wlanUseMs = 0;          // last request of an app over WLAN (0 = none yet)
static bool g_apMode = false;
static size_t g_upload = 0;
static bool g_uploadOk = false;
static uint32_t g_restartAt = 0;
static size_t g_otaPos = 0;            // bytes written in the running update
static bool g_otaActive = false;
static String g_otaError;
static volatile int g_wifiReason = 0;     // last station disconnect reason (0 = none)
static volatile bool g_wifiGotIp = false;
static bool g_wlanResumed = false;        // WLAN was switched on again after a pause and is not connected yet

static const char* resetReasonText() {
  switch (esp_reset_reason()) {
    case ESP_RST_POWERON: return "Einschalten";
    case ESP_RST_SW: return "Neustart (Software)";
    case ESP_RST_PANIC: return "Absturz";
    case ESP_RST_INT_WDT: case ESP_RST_TASK_WDT: case ESP_RST_WDT: return "Watchdog";
    case ESP_RST_BROWNOUT: return "Unterspannung";
    case ESP_RST_DEEPSLEEP: return "Tiefschlaf";
    case ESP_RST_EXT: return "Reset-Taste";
    default: return "unbekannt";
  }
}

// Station disconnect reasons (esp_wifi_types.h) in plain words.
static String wifiReasonText(int r) {
  switch (r) {
    case 0: return "";
    case 201: return "Netz \"" + g_cfg.ssid + "\" nicht gefunden (Name falsch, zu weit weg oder nur 5 GHz - die Bridge kann nur 2,4 GHz)";
    case 202: case 2: return "Anmeldung abgelehnt - Passwort falsch?";
    case 15: case 204: return "Passwort falsch? (Schluesselaustausch fehlgeschlagen)";
    case 203: return "Router hat die Verbindung abgelehnt (Zuordnung fehlgeschlagen)";
    case 205: return "Verbindung fehlgeschlagen";
    case 200: return "Funkverbindung zum Router verloren (Signal zu schwach?)";
    case 8: return "Verbindung beendet";
    default: return "WLAN-Fehler (Grund " + String(r) + ")";
  }
}

static void onWifiEvent(arduino_event_id_t ev, arduino_event_info_t info) {
  switch (ev) {
    case ARDUINO_EVENT_WIFI_STA_CONNECTED: blog("WLAN: mit %s verbunden, warte auf IP", g_cfg.ssid.c_str()); break;
    case ARDUINO_EVENT_WIFI_STA_GOT_IP:
      g_wifiReason = 0; g_wifiGotIp = true;
      blog("WLAN: IP %s, Signal %d dBm, Sender %s Kanal %d", IPAddress(info.got_ip.ip_info.ip.addr).toString().c_str(), WiFi.RSSI(),
           WiFi.BSSIDstr().c_str(), (int)WiFi.channel());
      break;
    case ARDUINO_EVENT_WIFI_STA_DISCONNECTED: {
      int r = info.wifi_sta_disconnected.reason;
      g_wifiGotIp = false;
      if (r != g_wifiReason) blog("WLAN: getrennt - %s (Grund %d)", wifiReasonText(r).c_str(), r);
      g_wifiReason = r;
      break;
    }
    case ARDUINO_EVENT_WIFI_AP_START: blog("WLAN: eigenes Netz %s offen (%s)", g_cfg.apSsid.c_str(), WiFi.softAPIP().toString().c_str()); break;
    case ARDUINO_EVENT_WIFI_AP_STACONNECTED: blog("WLAN: Geraet hat sich mit dem eigenen Netz verbunden"); break;
    case ARDUINO_EVENT_WIFI_AP_STADISCONNECTED: blog("WLAN: Geraet hat das eigene Netz verlassen"); break;
    default: break;
  }
}

// ---------- helpers ----------
static int hexv(char c) {
  if (c >= '0' && c <= '9') return c - '0';
  if (c >= 'A' && c <= 'F') return c - 'A' + 10;
  if (c >= 'a' && c <= 'f') return c - 'a' + 10;
  return -1;
}

static size_t parseHex(const String& s, uint8_t* out, size_t max) {
  size_t n = 0;
  int hi = -1;
  for (size_t i = 0; i < s.length() && n < max; i++) {
    int v = hexv(s[i]);
    if (v < 0) continue;
    if (hi < 0) hi = v; else { out[n++] = (hi << 4) | v; hi = -1; }
  }
  return n;
}

// Returns at once; the UART FIFO (128 bytes) sends in the background.
static void midiSend(const uint8_t* b, size_t n) { MIDI_UART.write(b, n); }

static void scheduleRestart(uint32_t ms = 600) { g_restartAt = millis() + ms; }

static String jsonEsc(const String& v) {
  String o;
  for (char c : v) {
    if (c == '"' || c == '\\') { o += '\\'; o += c; }
    else if ((uint8_t)c >= 0x20) o += c;
  }
  return o;
}

static String statusJson() {
  String s = "{";
  s += "\"fw\":\"" + String(FW_VERSION) + "\"";
  s += ",\"board\":\"" BOARD_NAME "\"";
  s += ",\"board_key\":\"" BOARD_KEY "\"";
  s += ",\"ota\":true";
  s += ",\"image_valid\":" + String(g_imgValid ? "true" : "false");
  s += ",\"rx_packets\":" + String(g_rxPackets);
  s += ",\"rx_complete\":" + String(g_rxComplete ? "true" : "false");
  s += ",\"rx_idle_ms\":" + String(g_rxLastMs ? millis() - g_rxLastMs : 0);
  s += ",\"tx_state\":" + String(g_txState);
  s += ",\"tx_pos\":" + String(g_txPos);
  s += ",\"tx_total\":" + String(IMG_PACKETS + 1);
  bool sta = g_wifiUp && !wlanPaused() && WiFi.status() == WL_CONNECTED;
  s += ",\"wifi\":\"" + String(wlanPaused() ? "paused" : !g_wifiUp ? "off" : sta ? "sta" : g_apMode ? "ap" : "connecting") + "\"";
  s += ",\"ip\":\"" + String(!g_wifiUp ? "" : sta ? WiFi.localIP().toString() : g_apMode ? WiFi.softAPIP().toString() : "") + "\"";
  s += ",\"ssid\":\"" + jsonEsc(sta || !g_apMode ? g_cfg.ssid : g_cfg.apSsid) + "\"";
  s += ",\"ap_ip\":\"" + String(g_wifiUp && g_apMode ? WiFi.softAPIP().toString() : "") + "\"";
  s += ",\"wifi_error\":\"" + jsonEsc(sta || !g_cfg.ssid.length() ? String("") : wifiReasonText(g_wifiReason)) + "\"";
  s += ",\"rssi\":" + String(sta ? WiFi.RSSI() : 0);
  s += ",\"uptime_s\":" + String(millis() / 1000);
  s += ",\"heap\":" + String(ESP.getFreeHeap());
  s += ",\"reset\":\"" + String(resetReasonText()) + "\"";
  s += ",\"host\":\"" + jsonEsc(g_cfg.host) + "\"";
  s += ",\"mac\":\"" + WiFi.macAddress() + "\"";
  s += ",\"ble\":\"" + String(!g_cfg.bleOn ? "off" : liveActive() ? "paused" : bleConnected() ? "connected" : "advertising") + "\"";
  s += ",\"live\":" + String(g_wifiUp && liveActive() ? "true" : "false");
  s += ",\"ble_name\":\"" + jsonEsc(g_cfg.bleName) + "\"";
  s += "}";
  return s;
}

static void onLinkEvent(const char* ev, int a, int b) {
  if (!strcmp(ev, "rx") && a <= 32) blog("Pult: Empfang laeuft");
  else if (!strcmp(ev, "rxend")) blog("Pult: Empfang beendet, %d Pakete%s", a, b ? ", vollstaendig" : ", UNVOLLSTAENDIG");
  else if (!strcmp(ev, "txend")) blog("Pult: Senden %s (%d Pakete)", b ? "fertig" : "abgebrochen", a);
#if HAS_SERIAL_CONSOLE
  Serial.printf("# EV %s %d %d\n", ev, a, b);
#else
  (void)ev; (void)a; (void)b;
#endif
}

// ---------- WLAN ----------
static void wlanRetry() {
  esp_wifi_disconnect();
  esp_err_t e = esp_wifi_connect();
  blog("WLAN: neuer Versuch%s%s", e == ESP_OK ? "" : " - ", e == ESP_OK ? "" : esp_err_to_name(e));
}

static void wifiStart() {
  WiFi.persistent(false);
  g_apMode = false;
  g_wifiUp = false;
  if (!g_cfg.wifiOn) { WiFi.mode(WIFI_OFF); blog("WLAN: aus (Einstellung)"); return; }
  WiFi.setHostname(g_cfg.host.c_str());
  if (g_cfg.ssid.length()) {
    WiFi.mode(WIFI_STA);
    blog("WLAN: verbinde mit %s", g_cfg.ssid.c_str());
    WiFi.setScanMethod(WIFI_ALL_CHANNEL_SCAN);          // several access points with the same name: take the strongest,
    WiFi.setSortMethod(WIFI_CONNECT_AP_BY_SIGNAL);      // not the first one found
    WiFi.begin(g_cfg.ssid.c_str(), g_cfg.pass.c_str());
    uint32_t t0 = millis();
    uint32_t tTry = t0;
    while (WiFi.status() != WL_CONNECTED && millis() - t0 < 20000) {
      delay(100);
      linkPoll();
      if (millis() - tTry > 8000) { tTry = millis(); wlanRetry(); }   // the search alone takes up to 5 s; the library repeats a refused login only once
    }
  }
  // Without Bluetooth the access point is the only way in, so it is forced on.
  bool ap = WiFi.status() != WL_CONNECTED && (g_cfg.apFallback || !g_cfg.bleOn || !g_cfg.ssid.length());
  if (g_cfg.ssid.length() && WiFi.status() != WL_CONNECTED)
    blog("WLAN: Heimnetz nach 20 s nicht erreicht - %s", g_wifiReason ? wifiReasonText(g_wifiReason).c_str() : "keine Antwort");
  if (ap) {
    WiFi.mode(g_cfg.ssid.length() ? WIFI_AP_STA : WIFI_AP);
    if (g_cfg.apPass.length()) WiFi.softAP(g_cfg.apSsid.c_str(), g_cfg.apPass.c_str());
    else WiFi.softAP(g_cfg.apSsid.c_str());
    g_apMode = true;
  } else if (WiFi.status() == WL_CONNECTED) {
    WiFi.setAutoReconnect(true);
  } else {
    WiFi.setAutoReconnect(true);  // keep trying the home network in the background
  }
  g_wifiUp = true;
  MDNS.end();
  if (!MDNS.begin(g_cfg.host.c_str())) blog("mDNS: Start fehlgeschlagen");
  else {
    MDNS.addService("dc192", "tcp", 80);
    MDNS.addService("http", "tcp", 80);
    MDNS.addServiceTxt("dc192", "tcp", "fw", FW_VERSION);
  }
#if HAS_SERIAL_CONSOLE
  Serial.printf("# WIFI %s %s ip=%s\n", g_apMode ? "ap" : "sta", g_apMode ? g_cfg.apSsid.c_str() : g_cfg.ssid.c_str(),
                (g_apMode ? WiFi.softAPIP() : WiFi.localIP()).toString().c_str());
#endif
}

// Stops the radio but keeps driver memory and settings: with Bluetooth running, RAM is too short to set WLAN up again.
void wlanPause(bool on) {
  if (!g_wifiUp) return;
  if (on) { blog("WLAN: pausiert (Bluetooth-Live)"); WiFi.setAutoReconnect(false);
    esp_wifi_disconnect();   // sign off first: otherwise the router may keep the old login and later drop the new one
    delay(60);
    esp_wifi_stop();
    return;
  }
  g_wifiGotIp = false;
  g_wlanResumed = true;
  esp_err_t e = esp_wifi_start();
  WiFi.setAutoReconnect(true);
  if (e == ESP_OK && g_cfg.ssid.length()) e = esp_wifi_connect();
  blog("WLAN: wieder an%s", e == ESP_OK ? "" : " - FEHLER, Neustart");
  if (e != ESP_OK) scheduleRestart(500);
}

// Asks the router for its hardware address (ARP). The router can forget the bridge without telling it; the bridge then
// believes it is connected but nobody reaches it (seen for 8 minutes after a quick reconnect).
static volatile bool g_arpOk = false;
static void arpAsk(void*) {
  netif* n = netif_default;
  if (!n || ip4_addr_isany_val(*netif_ip4_gw(n))) return;
  etharp_cleanup_netif(n);
  etharp_request(n, netif_ip4_gw(n));
}
static void arpCheck(void*) {
  netif* n = netif_default;
  eth_addr* mac; const ip4_addr_t* ip;
  g_arpOk = n && etharp_find_addr(n, netif_ip4_gw(n), &mac, &ip) >= 0;
}

static void routerWatch(bool busy) {
  static uint32_t stepMs = 0, upMs = 0;
  static uint8_t step = 0, missed = 0;
  static bool known = false;             // a router that never answers such requests is not watched
  if (!g_wifiGotIp || g_apMode || busy || liveActive() || wlanPaused()) { step = missed = 0; upMs = stepMs = millis(); return; }
  const uint32_t wait = step ? 1000 : (missed || millis() - upMs < 60000) ? 4000 : 20000;
  if (millis() - stepMs < wait) return;
  stepMs = millis();
  if (step == 0) { g_arpOk = false; tcpip_callback(arpAsk, nullptr); step = 1; }
  else if (step == 1) { tcpip_callback(arpCheck, nullptr); step = 2; }
  else {
    step = 0;
    if (g_arpOk) { known = true; missed = 0; }
    else if (known && ++missed >= 3) {
      missed = 0;
      if (wlanInUse()) return;           // an app reaches the bridge, so the connection works
      blog("WLAN: Router antwortet nicht mehr, melde neu an");
      g_wifiGotIp = false;
      wlanRetry();
    }
  }
}

// Keeps trying the home network. The library gives up after some kinds of failure, e.g. when the single attempt
// after a pause fails. If WLAN is not back 60 s after a pause, the bridge restarts once.
static void wlanWatch(bool busy) {
  static uint32_t downMs = 0, tryMs = 0;
  if (!g_wifiUp || !g_cfg.ssid.length() || wlanPaused()) { downMs = 0; return; }
  if (g_wifiGotIp) { downMs = 0; g_wlanResumed = false; return; }
  const uint32_t now = millis() | 1;
  if (!downMs) { downMs = tryMs = now; return; }
  if (g_wlanResumed && now - downMs > 60000 && !busy && !bleConnected()) {
    g_wlanResumed = false;
    blog("WLAN: nach der Pause nicht zurueck, Neustart");
    scheduleRestart(500);
  } else if (now - tryMs > (g_apMode ? 60000u : 10000u)) {
    tryMs = now;
    if (!busy && !(g_apMode && WiFi.softAPgetStationNum())) wlanRetry();   // a retry disturbs devices in the own network
  }
}

bool wlanInUse() { return g_wlanUseMs && millis() - g_wlanUseMs < 15000; }

// Networks in range as JSON (strongest first, one entry per name); "" if WLAN is off or busy.
static String wifiScanJson(String& err) {
  if (!g_wifiUp) { err = "WLAN der Bridge ist aus"; return ""; }
  if (g_txState == 1) { err = "Bridge sendet gerade an das Pult"; return ""; }
  bleLiveEnd();
  blog("WLAN: suche Netze");
  int n = WiFi.scanNetworks(false, false);
  if (n < 0) { err = "Suche fehlgeschlagen"; return ""; }
  String s = "[";
  int out = 0;
  for (int i = 0; i < n && out < 25; i++) {
    String id = WiFi.SSID(i);
    if (!id.length()) continue;
    bool dup = false;
    for (int j = 0; j < i; j++) if (WiFi.SSID(j) == id && WiFi.RSSI(j) >= WiFi.RSSI(i)) { dup = true; break; }
    if (dup) continue;
    if (out++) s += ",";
    s += "{\"ssid\":\"" + jsonEsc(id) + "\",\"rssi\":" + String(WiFi.RSSI(i)) + ",\"ch\":" + String(WiFi.channel(i)) +
         ",\"open\":" + String(WiFi.encryptionType(i) == WIFI_AUTH_OPEN ? "true" : "false") + "}";
  }
  WiFi.scanDelete();
  blog("WLAN: %d Netze gefunden", out);
  return s + "]";
}

static String maskValue(const String& k, const String& v) { return k.indexOf("pass") >= 0 ? (v.length() ? "***" : "(leer)") : v; }

// ---------- firmware update (OTA) ----------
static bool otaBegin(size_t size) {
  if (g_otaActive) Update.abort();
  g_otaActive = false; g_otaPos = 0; g_otaError = "";
  if (g_txState == 1) { g_otaError = "Bridge sendet gerade an das Pult"; return false; }
  if (!Update.begin(size ? size : UPDATE_SIZE_UNKNOWN)) {
    g_otaError = String("Update nicht moeglich: ") + Update.errorString();
    blog("Update: %s", g_otaError.c_str());
    return false;
  }
  g_otaActive = true;
  blog("Update: gestartet (%u Byte)", (unsigned)size);
  return true;
}

static bool otaWrite(const uint8_t* b, size_t n) {
  if (!g_otaActive) return false;
  feedLoopWDT();   // a slow upload keeps loop() busy for longer than the watchdog allows
  if (Update.write((uint8_t*)b, n) != n) {
    g_otaError = String("Schreiben fehlgeschlagen: ") + Update.errorString();
    blog("Update: %s", g_otaError.c_str());
    Update.abort();
    g_otaActive = false;
    return false;
  }
  g_otaPos += n;
  return true;
}

// Checks the image (size, checksum, chip type) and makes it the boot image; restarts on success.
static bool otaEnd() {
  if (!g_otaActive) { if (!g_otaError.length()) g_otaError = "kein Update aktiv"; return false; }
  g_otaActive = false;
  if (!Update.end(true)) {
    g_otaError = String("Firmware abgelehnt: ") + Update.errorString();
    blog("Update: %s", g_otaError.c_str());
    return false;
  }
  blog("Update: %u Byte geschrieben, starte neu", (unsigned)g_otaPos);
  scheduleRestart(800);
  return true;
}

// ---------- HTTP ----------
static const char INDEX_HTML[] PROGMEM = R"HTML(<!doctype html><html lang="de"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1"><title>DC-192 Bridge</title>
<style>body{font-family:system-ui,sans-serif;max-width:680px;margin:2em auto;padding:0 1em;color:#222}
button{padding:.6em 1em;margin:.2em;border-radius:6px;border:1px solid #888;background:#f4f4f4}
pre{background:#f0f0f0;padding:1em;border-radius:6px;white-space:pre-wrap}
label{display:block;margin:.4em 0}label span{display:inline-block;width:14em}input{padding:.3em}</style></head><body>
<h1>DC-192 Bridge</h1>
<p>Die Apps (Windows / iPad) sind der eigentliche Editor. Diese Seite zeigt den Zustand, erlaubt Sicherungen und alle Einstellungen.</p>
<pre id="st">...</pre>
<button onclick="location='/api/image'">Speicherabbild herunterladen</button>
<input type="file" id="f"><button onclick="up()">Abbild hochladen</button>
<button onclick="post('/api/send')">An Pult senden</button>
<button onclick="post('/api/receive')">Empfang zurücksetzen</button>
<h3>Firmware aktualisieren</h3><input type="file" id="fw" accept=".bin"><button onclick="upd()">Firmware hochladen</button>
<h3>Einstellungen</h3><form id="cf"></form>
<button onclick="save()">Speichern und neu starten</button>
<h3>Protokoll</h3><button onclick="lg()">Aktualisieren</button><pre id="lg"></pre>
<script>
async function lg(){document.getElementById('lg').textContent=await (await fetch('/api/log')).text()}
const F=[['host','Hostname (.local)'],['ble_name','Bluetooth-Name'],['wifi','WLAN an','b'],['ble','Bluetooth an','b'],
['ssid','WLAN-Netz (SSID)'],['pass','WLAN-Passwort','p'],['ap','Eigener Access Point als Rückfall','b'],['ap_ssid','Access-Point-Name'],
['ap_pass','Access-Point-Passwort','p'],['tx_gap','Sendepause (ms)'],['baud','Pult-Baudrate'],['midi_pin','MIDI-Ausgang (GPIO)']];
async function st(){try{let r=await fetch('/api/status');document.getElementById('st').textContent=JSON.stringify(await r.json(),null,1)}catch(e){}}
async function post(u,b){let r=await fetch(u,{method:'POST',body:b});alert(await r.text());st()}
async function up(){let f=document.getElementById('f').files[0];if(!f)return;let r=await fetch('/api/image',{method:'PUT',body:f});alert(await r.text());st()}
async function upd(){let f=document.getElementById('fw').files[0];if(!f)return;let r=await fetch('/api/update',{method:'POST',body:f});alert(await r.text())}
async function cfg(){let c=await (await fetch('/api/config')).json();let h='';for(const[k,l,t]of F){
 if(t=='b')h+=`<label><span>${l}</span><input type=checkbox id=${k} ${c[k]?'checked':''}></label>`;
 else if(t=='p')h+=`<label><span>${l}</span><input type=password id=${k} placeholder="${c[k+'_set']?'(gesetzt, leer = unverändert)':'(leer)'}"></label>`;
 else h+=`<label><span>${l}</span><input id=${k} value="${c[k]}"></label>`}document.getElementById('cf').innerHTML=h}
async function save(){let p=new URLSearchParams();for(const[k,l,t]of F){let e=document.getElementById(k);
 if(t=='b')p.append(k,e.checked?1:0);else if(t=='p'){if(e.value)p.append(k,e.value)}else p.append(k,e.value)}
 let r=await (await fetch('/api/config',{method:'POST',body:p})).json();
 if(!r.ok){alert(r.errors.join('\n'));return}await fetch('/api/restart',{method:'POST'});alert('Gespeichert, Bridge startet neu')}
st();cfg();lg();setInterval(st,2000)
</script></body></html>)HTML";

static void cors() {
  g_wlanUseMs = millis() | 1;
  g_http.sendHeader("Access-Control-Allow-Origin", "*");
  g_http.sendHeader("Access-Control-Allow-Methods", "GET,POST,PUT,OPTIONS");
  g_http.sendHeader("Access-Control-Allow-Headers", "Content-Type");
}

static String jsonStr(const String& s) {
  String o = "\"";
  for (char c : s) { if (c == '"' || c == '\\') o += '\\'; o += c; }
  return o + "\"";
}

static void httpSetup() {
  g_http.on("/", HTTP_GET, [] { g_http.send_P(200, "text/html; charset=utf-8", INDEX_HTML); });
  g_http.on("/api/status", HTTP_GET, [] { cors(); g_http.send(200, "application/json", statusJson()); });
  g_http.on("/api/image", HTTP_GET, [] {
    cors();
    g_http.sendHeader("Content-Disposition", "attachment; filename=dc192.bin");
    g_http.send_P(200, "application/octet-stream", (const char*)g_img, IMG_SIZE);
  });
  g_http.on("/api/image", HTTP_PUT, [] {
    cors();
    if (g_uploadOk) { g_imgValid = true; g_http.send(200, "text/plain", "OK"); }
    else g_http.send(400, "text/plain", "Abbild muss genau 65536 Byte haben");
  }, [] {
    HTTPRaw& raw = g_http.raw();
    if (raw.status == RAW_START) { g_upload = 0; g_uploadOk = false; }
    else if (raw.status == RAW_WRITE) {
      size_t n = raw.currentSize;
      if (g_upload + n <= IMG_SIZE && g_txState != 1) memcpy(g_img + g_upload, raw.buf, n);
      g_upload += n;
    } else if (raw.status == RAW_END) g_uploadOk = (g_upload == IMG_SIZE && g_txState != 1);
  });
  g_http.on("/api/update", HTTP_POST, [] {
    cors();
    if (otaEnd()) g_http.send(200, "text/plain; charset=utf-8", "OK, Bridge startet neu");
    else { g_http.send(400, "text/plain; charset=utf-8", g_otaError); if (!liveActive()) radioQuiet(false); }
  }, [] {
    HTTPRaw& raw = g_http.raw();
    if (raw.status == RAW_START) { g_http.patient(); radioQuiet(true); otaBegin(0); }  // first free RAM: with Bluetooth on it is too short
    else if (raw.status == RAW_WRITE) otaWrite(raw.buf, raw.currentSize);
    else if (raw.status == RAW_ABORTED) {
      if (g_otaActive) { Update.abort(); g_otaActive = false; g_otaError = "Upload abgebrochen"; blog("Update: abgebrochen"); }
      if (!liveActive()) radioQuiet(false);
    }
  });
  g_http.on("/api/receive", HTTP_POST, [] { cors(); linkResetReceive(); g_http.send(200, "text/plain", "OK"); });
  g_http.on("/api/send", HTTP_POST, [] {
    cors();
    uint32_t gap = g_http.hasArg("gap") ? g_http.arg("gap").toInt() : g_cfg.txGap;
    if (linkStartSend(gap)) g_http.send(200, "text/plain", "OK");
    else g_http.send(409, "text/plain", "Senden läuft bereits");
  });
  g_http.on("/api/abort", HTTP_POST, [] { cors(); linkAbortSend(); g_http.send(200, "text/plain", "OK"); });
  g_http.on("/api/midi", HTTP_POST, [] {
    cors();
    uint8_t b[256];
    size_t n = parseHex(g_http.hasArg("hex") ? g_http.arg("hex") : g_http.arg("plain"), b, sizeof(b));
    midiSend(b, n);
    g_http.send(200, "text/plain", String(n));
  });
  g_http.on("/api/log", HTTP_GET, [] { cors(); g_http.send(200, "text/plain; charset=utf-8", blogText()); });
#ifdef LIVE_DIAG
  g_http.on("/api/coredump", HTTP_GET, [] {
    const esp_partition_t* p = esp_partition_find_first(ESP_PARTITION_TYPE_DATA, ESP_PARTITION_SUBTYPE_DATA_COREDUMP, nullptr);
    if (!p) { g_http.send(404, "text/plain", "-"); return; }
    g_http.setContentLength(p->size);
    g_http.send(200, "application/octet-stream", "");
    uint8_t b[512];
    for (size_t i = 0; i < p->size; i += sizeof(b)) { esp_partition_read(p, i, b, sizeof(b)); g_http.client().write(b, sizeof(b)); }
  });
#endif
  g_http.on("/api/scan", HTTP_GET, [] {
    cors();
    String err, j = wifiScanJson(err);
    if (err.length()) g_http.send(409, "text/plain; charset=utf-8", err);
    else g_http.send(200, "application/json", j);
  });
  g_http.on("/api/config", HTTP_GET, [] { cors(); g_http.send(200, "application/json", cfgJson()); });
  g_http.on("/api/config", HTTP_POST, [] {
    cors();
    String errs;
    // wifi/ble are checked together so that switching one off and the other on in one request works
    if (g_http.hasArg("wifi") && g_http.hasArg("ble")) {
      String a = g_http.arg("wifi"), b = g_http.arg("ble");
      if ((a == "0") && (b == "0")) errs += jsonStr("WLAN und Bluetooth koennen nicht beide aus sein") + ",";
      else if (a == "1") { cfgSet("wifi", a); cfgSet("ble", b); }
      else { cfgSet("ble", b); cfgSet("wifi", a); }
    }
    for (int i = 0; i < g_http.args(); i++) {
      String k = g_http.argName(i);
      if (k == "plain" || k == "wifi" && g_http.hasArg("ble") || k == "ble" && g_http.hasArg("wifi")) continue;
      String e = cfgSet(k, g_http.arg(i));
      if (e.length()) { errs += jsonStr(e) + ","; blog("Einstellung %s abgelehnt: %s", k.c_str(), e.c_str()); }
      else blog("Einstellung %s = %s (WLAN)", k.c_str(), maskValue(k, g_http.arg(i)).c_str());
    }
    if (errs.length()) errs.remove(errs.length() - 1);
    g_http.send(200, "application/json", String("{\"ok\":") + (errs.length() ? "false" : "true") + ",\"errors\":[" + errs + "]}");
  });
  g_http.on("/api/restart", HTTP_POST, [] { cors(); g_http.send(200, "text/plain", "OK"); blog("Neustart angefordert (WLAN)"); scheduleRestart(); });
  g_http.on("/api/wifi", HTTP_POST, [] {  // kept for older app versions
    cors();
    cfgSet("ssid", g_http.arg("ssid"));
    cfgSet("pass", g_http.arg("pass"));
    g_http.send(200, "text/plain", "Gespeichert, Bridge startet neu");
    scheduleRestart();
  });
  g_http.onNotFound([] {
    if (g_http.method() == HTTP_OPTIONS) { cors(); g_http.send(204); return; }
    g_http.send(404, "text/plain", "not found");
  });
  g_http.begin();
}

// ---------- command line (USB serial and Bluetooth) ----------
static void dumpImage(Print& out) {
  static const char* hx = "0123456789ABCDEF";
  char line[8 + IMG_PACKET * 2 + 1];
  out.println("# IMG BEGIN");
  for (uint32_t a = 0; a < IMG_SIZE; a += IMG_PACKET) {
    int k = 0;
    line[k++] = 'P'; line[k++] = ' ';
    line[k++] = hx[(a >> 12) & 15]; line[k++] = hx[(a >> 8) & 15]; line[k++] = hx[(a >> 4) & 15]; line[k++] = hx[a & 15];
    line[k++] = ' ';
    for (uint32_t j = 0; j < IMG_PACKET; j++) { line[k++] = hx[g_img[a + j] >> 4]; line[k++] = hx[g_img[a + j] & 15]; }
    line[k] = 0;
    out.println(line);
    if ((a & 0x7FF) == 0) linkPoll();
  }
  out.println("# IMG END");
}

static void handleLine(String s, Print& out) {
  s.trim();
  if (!s.length()) return;
  if (s == "INFO" || s == "I") out.println("# INFO " + statusJson());
  else if (s == "CFG") out.println("# CFG " + cfgJson());
  else if (s.startsWith("SET ")) {  // SET key value (value may be empty or contain spaces)
    String a = s.substring(4);
    int sp = a.indexOf(' ');
    String k = sp < 0 ? a : a.substring(0, sp);
    String v = sp < 0 ? "" : a.substring(sp + 1);
    String e = cfgSet(k, v);
    if (e.length()) { out.println("# ERR set " + k + ": " + e); blog("Einstellung %s abgelehnt: %s", k.c_str(), e.c_str()); }
    else { out.println("# OK set " + k); blog("Einstellung %s = %s", k.c_str(), maskValue(k, v).c_str()); }
  } else if (s == "LOG") { blogDump(out, "# L "); out.println("# LOG END"); }
  else if (s == "WIFISCAN") {
    String err, j = wifiScanJson(err);
    if (err.length()) out.println("# ERR scan: " + err);
    else out.println("# SCAN " + j);
  } else if (s == "GET") dumpImage(out);
  else if (s.startsWith("PUT ")) {  // PUT aaaa <256 hex>
    uint32_t a = strtoul(s.substring(4, 8).c_str(), nullptr, 16);
    uint8_t b[IMG_PACKET];
    if ((a & 0x7F) || a >= IMG_SIZE || parseHex(s.substring(9), b, IMG_PACKET) != IMG_PACKET || g_txState == 1) {
      out.println("# ERR put");
      return;
    }
    memcpy(g_img + a, b, IMG_PACKET);
    if (a == IMG_SIZE - IMG_PACKET) g_imgValid = true;
    out.printf("# OK %04X\n", (unsigned)a);
  } else if (s.startsWith("SEND")) {
    uint32_t gap = s.length() > 5 ? s.substring(5).toInt() : g_cfg.txGap;
    out.println(linkStartSend(gap) ? "# OK send" : "# ERR busy");
  } else if (s == "ABORT") { linkAbortSend(); out.println("# OK abort"); }
  else if (s == "RX") { linkResetReceive(); out.println("# OK rx"); }
  else if (s.startsWith("WIFI ")) {  // WIFI ssid<TAB>password (older apps)
    String a = s.substring(5);
    int t = a.indexOf('\t');
    cfgSet("ssid", t < 0 ? a : a.substring(0, t));
    cfgSet("pass", t < 0 ? "" : a.substring(t + 1));
    out.println("# OK wifi");
    bleLiveEnd();
    if (g_cfg.wifiOn) wifiStart();
  } else if (s == "WIFIOFF") { cfgSet("ssid", ""); cfgSet("pass", ""); out.println("# OK wifioff"); bleLiveEnd(); if (g_cfg.wifiOn) wifiStart(); }
  else if (s.startsWith("LIVE ")) {  // LIVE <interval> <rtt>: keep live mode over Bluetooth, LIVE 0: end (see live.h)
    int units = 0, rtt = 0;
    sscanf(s.c_str() + 5, "%d %d", &units, &rtt);
    if (units <= 0) bleLiveEnd();
    int st = units > 0 && &out == &g_bleOut ? bleLiveKeep(units, rtt > 0 ? rtt : 0) : 0;
    out.printf("# OK live %d %u\n", st, (unsigned)bleInterval() * 1250);
  } else if (s.startsWith("MIDI ")) {
    uint8_t b[256];
    size_t n = parseHex(s.substring(5), b, sizeof(b));
    midiSend(b, n);
    out.printf("# OK midi %u\n", (unsigned)n);
  } else if (s == "LVL") {
    uint32_t dm, dp;
    linkLevels(&dm, &dp);
    out.printf("# LVL dm=%lu dp=%lu\n", (unsigned long)dm, (unsigned long)dp);
  } else if (s.startsWith("FEED ")) {  // test: inject text as if received from the console
    linkFeed(s.c_str() + 5, s.length() - 5);
    out.println("# OK feed");
  } else if (s.startsWith("OTA ")) {  // OTA BEGIN <size> | OTA W <offset hex> <hex, up to 512 byte> | OTA END | OTA ABORT
    String a = s.substring(4);
    if (a.startsWith("BEGIN")) {
      if (otaBegin(a.substring(5).toInt())) out.println("# OK ota begin");
      else out.println("# ERR ota: " + g_otaError);
    } else if (a.startsWith("W ")) {
      int sp = a.indexOf(' ', 2);
      uint32_t off = strtoul(a.substring(2, sp).c_str(), nullptr, 16);
      static uint8_t buf[512];
      size_t n = sp < 0 ? 0 : parseHex(a.substring(sp + 1), buf, sizeof(buf));
      if (!g_otaActive) out.println("# ERR ota: " + (g_otaError.length() ? g_otaError : String("kein Update aktiv")));
      else if (off != g_otaPos || n == 0) out.printf("# ERR ota: Position %lX erwartet\n", (unsigned long)g_otaPos);
      else if (!otaWrite(buf, n)) out.println("# ERR ota: " + g_otaError);
      else out.printf("# OK ota %lX\n", (unsigned long)off);
    } else if (a == "END") {
      if (otaEnd()) out.println("# OK ota end");
      else out.println("# ERR ota: " + g_otaError);
    } else if (a == "ABORT") {
      if (g_otaActive) { Update.abort(); g_otaActive = false; blog("Update: abgebrochen"); }
      out.println("# OK ota abort");
    } else out.println("# ERR ota: unbekannt");
  } else if (s == "R" || s == "RESTART") { out.println("# OK restart"); blog("Neustart angefordert"); scheduleRestart(); }
  else if (s == "FACTORY") { cfgFactoryReset(); out.println("# OK factory"); scheduleRestart(); }
  else out.println("# ERR unknown (INFO CFG SET LOG WIFISCAN GET PUT SEND ABORT RX MIDI LVL OTA RESTART FACTORY)");
}

// BOOT button pressed for 1 s within 10 s after start: WLAN, Bluetooth and access point back on.
static void rescueCheck() {
  static uint32_t downSince = 0;
  static bool done = false;
  if (done || millis() > 10000) return;
  if (digitalRead(PIN_BOOT_BTN) == LOW) {
    if (!downSince) downSince = millis();
    else if (millis() - downSince > 1000) { cfgRescue(); blog("BOOT-Taste: WLAN und Bluetooth wieder an"); done = true; scheduleRestart(200); }
  } else downSince = 0;
}

void setup() {
#if HAS_SERIAL_CONSOLE
  Serial.setRxBufferSize(16384);
  Serial.setTxBufferSize(4096);
  Serial.begin(921600);
#endif
  blogBegin();
  cfgLoad();
  blog("Start: Firmware %s (%s), Grund: %s", FW_TAG + 9, BOARD_NAME, resetReasonText());
  blog("Einstellungen: WLAN %s, Bluetooth %s, Heimnetz %s", g_cfg.wifiOn ? "an" : "aus", g_cfg.bleOn ? "an" : "aus",
       g_cfg.ssid.length() ? g_cfg.ssid.c_str() : "(keins)");
  WiFi.onEvent(onWifiEvent);
  MIDI_UART.begin(31250, SERIAL_8N1, -1, g_cfg.midiPin);
  pinMode(PIN_BOOT_BTN, INPUT_PULLUP);
  linkSetEventHandler(onLinkEvent);
  linkBegin(g_cfg.baud);
#if HAS_SERIAL_CONSOLE
  Serial.printf("# DC192 bridge %s (%s)\n", FW_VERSION, BOARD_NAME);
#endif
  if (g_cfg.bleOn) bleBegin(g_cfg.bleName, midiSend);
  wifiStart();
  if (g_wifiUp) { httpSetup(); liveBegin(midiSend); }
#ifdef LIVE_DIAG
  esp_task_wdt_init(90, true);   // the pause experiment blocks loop() for up to 60 s
#else
  esp_task_wdt_init(45, true);   // longer than the 20 s an upload may stall
#endif
  enableLoopWDT();               // restarts the bridge if loop() hangs
#if HAS_SERIAL_CONSOLE
  Serial.println("# READY");
#endif
}

void loop() {
#if HAS_SERIAL_CONSOLE
  static String line;
  while (Serial.available()) {
    char ch = Serial.read();
    if (ch == '\n') { handleLine(line, Serial); line = ""; }
    else if (ch != '\r') line += ch;
  }
#endif
  static bool bleWas = false;
  if (bleConnected() != bleWas) { bleWas = !bleWas; blog("Bluetooth: %s", bleWas ? "App verbunden" : "App getrennt"); }
  if (g_cfg.bleOn) {
    String l;
    while (bleReadLine(l)) { handleLine(l, g_bleOut); g_bleOut.flush(); }
  }
  linkPoll();
  const bool busy = g_txState == 1 || g_otaActive || g_restartAt;
  if (g_wifiUp && !wlanPaused()) { g_http.handleClient(); livePoll(busy); }
  bleLivePoll(busy);
  wlanWatch(busy);
  routerWatch(busy);
  rescueCheck();
  if (g_restartAt && (int32_t)(millis() - g_restartAt) >= 0) ESP.restart();
  delay(1);
}
