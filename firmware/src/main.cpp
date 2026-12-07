// DC-192 Bridge firmware v3 (ESP32-C3 or ESP32-S3)
//  - RS-485 link to the DC-192 front "USB PORT": receive memory dumps, send memory images (link.cpp)
//  - command line protocol over USB serial (S3 only, 921600 baud) and Bluetooth LE (ble.cpp)
//  - WLAN (station, access point fallback), mDNS <host>.local / _dc192._tcp, HTTP API
//  - MIDI out (DIN, 31250 baud), also fed by the BLE-MIDI service
//  - all settings in NVS, changeable with SET/CFG or /api/config (config.cpp)

#include <Arduino.h>
#include <WiFi.h>
#include <WebServer.h>
#include <ESPmDNS.h>
#include "board.h"
#include "config.h"
#include "ble.h"
#include "link.h"

static const char* FW_VERSION = "3.1.0";

#if HAS_SERIAL_CONSOLE
static HardwareSerial& MIDI_UART = Serial2;
#else
static HardwareSerial& MIDI_UART = Serial;   // UART0, routed to the MIDI pin
#endif

static WebServer g_http(80);
static bool g_wifiUp = false;
static bool g_apMode = false;
static size_t g_upload = 0;
static bool g_uploadOk = false;
static uint32_t g_restartAt = 0;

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

static void midiSend(const uint8_t* b, size_t n) { MIDI_UART.write(b, n); MIDI_UART.flush(); }

static void scheduleRestart(uint32_t ms = 600) { g_restartAt = millis() + ms; }

static String statusJson() {
  String s = "{";
  s += "\"fw\":\"" + String(FW_VERSION) + "\"";
  s += ",\"board\":\"" BOARD_NAME "\"";
  s += ",\"image_valid\":" + String(g_imgValid ? "true" : "false");
  s += ",\"rx_packets\":" + String(g_rxPackets);
  s += ",\"rx_complete\":" + String(g_rxComplete ? "true" : "false");
  s += ",\"rx_idle_ms\":" + String(g_rxLastMs ? millis() - g_rxLastMs : 0);
  s += ",\"tx_state\":" + String(g_txState);
  s += ",\"tx_pos\":" + String(g_txPos);
  s += ",\"tx_total\":" + String(IMG_PACKETS + 1);
  s += ",\"wifi\":\"" + String(!g_wifiUp ? "off" : g_apMode ? "ap" : (WiFi.status() == WL_CONNECTED ? "sta" : "connecting")) + "\"";
  s += ",\"ip\":\"" + String(!g_wifiUp ? "" : g_apMode ? WiFi.softAPIP().toString() : WiFi.localIP().toString()) + "\"";
  s += ",\"ssid\":\"" + (g_apMode ? g_cfg.apSsid : g_cfg.ssid) + "\"";
  s += ",\"host\":\"" + g_cfg.host + "\"";
  s += ",\"mac\":\"" + WiFi.macAddress() + "\"";
  s += ",\"ble\":\"" + String(!g_cfg.bleOn ? "off" : bleConnected() ? "connected" : "advertising") + "\"";
  s += ",\"ble_name\":\"" + g_cfg.bleName + "\"";
  s += "}";
  return s;
}

static void onLinkEvent(const char* ev, int a, int b) {
#if HAS_SERIAL_CONSOLE
  Serial.printf("# EV %s %d %d\n", ev, a, b);
#else
  (void)ev; (void)a; (void)b;
#endif
}

// ---------- WLAN ----------
static void wifiStart() {
  WiFi.persistent(false);
  g_apMode = false;
  g_wifiUp = false;
  if (!g_cfg.wifiOn) { WiFi.mode(WIFI_OFF); return; }
  WiFi.setHostname(g_cfg.host.c_str());
  if (g_cfg.ssid.length()) {
    WiFi.mode(WIFI_STA);
    WiFi.begin(g_cfg.ssid.c_str(), g_cfg.pass.c_str());
    uint32_t t0 = millis();
    while (WiFi.status() != WL_CONNECTED && millis() - t0 < 15000) { delay(100); linkPoll(); }
  }
  // Without Bluetooth the access point is the only way in, so it is forced on.
  bool ap = WiFi.status() != WL_CONNECTED && (g_cfg.apFallback || !g_cfg.bleOn || !g_cfg.ssid.length());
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
  if (MDNS.begin(g_cfg.host.c_str())) {
    MDNS.addService("dc192", "tcp", 80);
    MDNS.addService("http", "tcp", 80);
    MDNS.addServiceTxt("dc192", "tcp", "fw", FW_VERSION);
  }
#if HAS_SERIAL_CONSOLE
  Serial.printf("# WIFI %s %s ip=%s\n", g_apMode ? "ap" : "sta", g_apMode ? g_cfg.apSsid.c_str() : g_cfg.ssid.c_str(),
                (g_apMode ? WiFi.softAPIP() : WiFi.localIP()).toString().c_str());
#endif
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
<h3>Einstellungen</h3><form id="cf"></form>
<button onclick="save()">Speichern und neu starten</button>
<script>
const F=[['host','Hostname (.local)'],['ble_name','Bluetooth-Name'],['wifi','WLAN an','b'],['ble','Bluetooth an','b'],
['ssid','WLAN-Netz (SSID)'],['pass','WLAN-Passwort','p'],['ap','Eigener Access Point als Rückfall','b'],['ap_ssid','Access-Point-Name'],
['ap_pass','Access-Point-Passwort','p'],['tx_gap','Sendepause (ms)'],['baud','Pult-Baudrate'],['midi_pin','MIDI-Ausgang (GPIO)']];
async function st(){try{let r=await fetch('/api/status');document.getElementById('st').textContent=JSON.stringify(await r.json(),null,1)}catch(e){}}
async function post(u,b){let r=await fetch(u,{method:'POST',body:b});alert(await r.text());st()}
async function up(){let f=document.getElementById('f').files[0];if(!f)return;let r=await fetch('/api/image',{method:'PUT',body:f});alert(await r.text());st()}
async function cfg(){let c=await (await fetch('/api/config')).json();let h='';for(const[k,l,t]of F){
 if(t=='b')h+=`<label><span>${l}</span><input type=checkbox id=${k} ${c[k]?'checked':''}></label>`;
 else if(t=='p')h+=`<label><span>${l}</span><input type=password id=${k} placeholder="${c[k+'_set']?'(gesetzt, leer = unverändert)':'(leer)'}"></label>`;
 else h+=`<label><span>${l}</span><input id=${k} value="${c[k]}"></label>`}document.getElementById('cf').innerHTML=h}
async function save(){let p=new URLSearchParams();for(const[k,l,t]of F){let e=document.getElementById(k);
 if(t=='b')p.append(k,e.checked?1:0);else if(t=='p'){if(e.value)p.append(k,e.value)}else p.append(k,e.value)}
 let r=await (await fetch('/api/config',{method:'POST',body:p})).json();
 if(!r.ok){alert(r.errors.join('\n'));return}await fetch('/api/restart',{method:'POST'});alert('Gespeichert, Bridge startet neu')}
st();cfg();setInterval(st,2000)
</script></body></html>)HTML";

static void cors() {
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
      if (e.length()) errs += jsonStr(e) + ",";
    }
    if (errs.length()) errs.remove(errs.length() - 1);
    g_http.send(200, "application/json", String("{\"ok\":") + (errs.length() ? "false" : "true") + ",\"errors\":[" + errs + "]}");
  });
  g_http.on("/api/restart", HTTP_POST, [] { cors(); g_http.send(200, "text/plain", "OK"); scheduleRestart(); });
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
    if (e.length()) out.println("# ERR set " + k + ": " + e);
    else out.println("# OK set " + k);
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
    if (g_cfg.wifiOn) wifiStart();
  } else if (s == "WIFIOFF") { cfgSet("ssid", ""); cfgSet("pass", ""); out.println("# OK wifioff"); if (g_cfg.wifiOn) wifiStart(); }
  else if (s.startsWith("MIDI ")) {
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
  } else if (s == "R" || s == "RESTART") { out.println("# OK restart"); scheduleRestart(); }
  else if (s == "FACTORY") { cfgFactoryReset(); out.println("# OK factory"); scheduleRestart(); }
  else out.println("# ERR unknown (INFO CFG SET GET PUT SEND ABORT RX MIDI LVL RESTART FACTORY)");
}

// BOOT button pressed for 1 s within 10 s after start: WLAN, Bluetooth and access point back on.
static void rescueCheck() {
  static uint32_t downSince = 0;
  static bool done = false;
  if (done || millis() > 10000) return;
  if (digitalRead(PIN_BOOT_BTN) == LOW) {
    if (!downSince) downSince = millis();
    else if (millis() - downSince > 1000) { cfgRescue(); done = true; scheduleRestart(200); }
  } else downSince = 0;
}

void setup() {
#if HAS_SERIAL_CONSOLE
  Serial.setRxBufferSize(16384);
  Serial.setTxBufferSize(4096);
  Serial.begin(921600);
#endif
  cfgLoad();
  MIDI_UART.begin(31250, SERIAL_8N1, -1, g_cfg.midiPin);
  pinMode(PIN_BOOT_BTN, INPUT_PULLUP);
  linkSetEventHandler(onLinkEvent);
  linkBegin(g_cfg.baud);
#if HAS_SERIAL_CONSOLE
  Serial.printf("# DC192 bridge %s (%s)\n", FW_VERSION, BOARD_NAME);
#endif
  if (g_cfg.bleOn) bleBegin(g_cfg.bleName, midiSend);
  wifiStart();
  if (g_wifiUp) httpSetup();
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
  if (g_cfg.bleOn) {
    String l;
    while (bleReadLine(l)) { handleLine(l, g_bleOut); g_bleOut.flush(); }
  }
  linkPoll();
  if (g_wifiUp) g_http.handleClient();
  rescueCheck();
  if (g_restartAt && (int32_t)(millis() - g_restartAt) >= 0) ESP.restart();
  delay(1);
}
