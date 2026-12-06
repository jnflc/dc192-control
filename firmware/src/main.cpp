// DC-192 Bridge firmware v2 (ESP32-S3 N16R8)
//  - RS-485 link to the DC-192 front "USB PORT": receive memory dumps, send memory images (link.cpp)
//  - UART console (CH343 port, 921600 baud) for the Windows app
//  - WLAN (station from NVS, access point fallback), mDNS dc192.local / _dc192._tcp, HTTP API for the apps
//  - MIDI out (DIN, 31250 baud) on GPIO17 for controlling the console in DMX mode

#include <Arduino.h>
#include <WiFi.h>
#include <WebServer.h>
#include <ESPmDNS.h>
#include <Preferences.h>
#include "link.h"

static const char* FW_VERSION = "2.0.0";
static const int PIN_MIDI_TX = 17;
static const char* AP_SSID = "DC192-Bridge";
static const char* AP_PASS = "dc192bridge";

static Preferences g_prefs;
static WebServer g_http(80);
static bool g_apMode = false;
static uint32_t g_txGap = 50;
static size_t g_upload = 0;
static bool g_uploadOk = false;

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

static void midiSend(const uint8_t* b, size_t n) { Serial2.write(b, n); Serial2.flush(); }

static String statusJson() {
  uint32_t dm = 0, dp = 0;
  String s = "{";
  s += "\"fw\":\"" + String(FW_VERSION) + "\"";
  s += ",\"image_valid\":" + String(g_imgValid ? "true" : "false");
  s += ",\"rx_packets\":" + String(g_rxPackets);
  s += ",\"rx_complete\":" + String(g_rxComplete ? "true" : "false");
  s += ",\"rx_idle_ms\":" + String(g_rxLastMs ? millis() - g_rxLastMs : 0);
  s += ",\"tx_state\":" + String(g_txState);
  s += ",\"tx_pos\":" + String(g_txPos);
  s += ",\"tx_total\":" + String(IMG_PACKETS + 1);
  s += ",\"wifi\":\"" + String(g_apMode ? "ap" : (WiFi.status() == WL_CONNECTED ? "sta" : "off")) + "\"";
  s += ",\"ip\":\"" + (g_apMode ? WiFi.softAPIP().toString() : WiFi.localIP().toString()) + "\"";
  s += ",\"ssid\":\"" + g_prefs.getString("ssid", "") + "\"";
  s += ",\"mac\":\"" + WiFi.macAddress() + "\"";
  s += "}";
  (void)dm; (void)dp;
  return s;
}

static void onLinkEvent(const char* ev, int a, int b) {
  Serial.printf("# EV %s %d %d\n", ev, a, b);
}

// ---------- WLAN ----------
static void wifiStart() {
  String ssid = g_prefs.getString("ssid", "");
  String pass = g_prefs.getString("pass", "");
  WiFi.persistent(false);
  WiFi.setHostname("dc192");
  g_apMode = false;
  if (ssid.length()) {
    WiFi.mode(WIFI_STA);
    WiFi.begin(ssid.c_str(), pass.c_str());
    uint32_t t0 = millis();
    while (WiFi.status() != WL_CONNECTED && millis() - t0 < 15000) { delay(100); linkPoll(); }
  }
  if (WiFi.status() != WL_CONNECTED) {
    WiFi.mode(ssid.length() ? WIFI_AP_STA : WIFI_AP);
    WiFi.softAP(AP_SSID, AP_PASS);
    g_apMode = true;
    Serial.printf("# WIFI ap %s ip=%s\n", AP_SSID, WiFi.softAPIP().toString().c_str());
  } else {
    WiFi.setAutoReconnect(true);
    Serial.printf("# WIFI sta %s ip=%s\n", ssid.c_str(), WiFi.localIP().toString().c_str());
  }
  MDNS.end();
  if (MDNS.begin("dc192")) {
    MDNS.addService("dc192", "tcp", 80);
    MDNS.addService("http", "tcp", 80);
    MDNS.addServiceTxt("dc192", "tcp", "fw", FW_VERSION);
  }
}

// ---------- HTTP ----------
static const char INDEX_HTML[] PROGMEM = R"HTML(<!doctype html><html lang="de"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1"><title>DC-192 Bridge</title>
<style>body{font-family:system-ui,sans-serif;max-width:640px;margin:2em auto;padding:0 1em;color:#222}
button{padding:.6em 1em;margin:.2em;border-radius:6px;border:1px solid #888;background:#f4f4f4}
pre{background:#f0f0f0;padding:1em;border-radius:6px;white-space:pre-wrap}</style></head><body>
<h1>DC-192 Bridge</h1>
<p>Die Apps (Windows / iPad) sind der eigentliche Editor. Diese Seite zeigt nur den Zustand und erlaubt Sicherungen.</p>
<pre id="st">...</pre>
<button onclick="location='/api/image'">Speicherabbild herunterladen</button>
<input type="file" id="f"><button onclick="up()">Abbild hochladen</button>
<button onclick="post('/api/send')">An Pult senden</button>
<button onclick="post('/api/receive')">Empfang zurücksetzen</button>
<h3>WLAN</h3><input id="ss" placeholder="SSID"> <input id="pw" type="password" placeholder="Passwort">
<button onclick="wifi()">Speichern</button>
<script>
async function st(){try{let r=await fetch('/api/status');document.getElementById('st').textContent=JSON.stringify(await r.json(),null,1)}catch(e){}}
async function post(u,b){let r=await fetch(u,{method:'POST',body:b});alert(await r.text());st()}
async function up(){let f=document.getElementById('f').files[0];if(!f)return;let r=await fetch('/api/image',{method:'PUT',body:f});alert(await r.text());st()}
function wifi(){post('/api/wifi',new URLSearchParams({ssid:ss.value,pass:pw.value}))}
st();setInterval(st,2000)
</script></body></html>)HTML";

static void cors() {
  g_http.sendHeader("Access-Control-Allow-Origin", "*");
  g_http.sendHeader("Access-Control-Allow-Methods", "GET,POST,PUT,OPTIONS");
  g_http.sendHeader("Access-Control-Allow-Headers", "Content-Type");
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
    uint32_t gap = g_http.hasArg("gap") ? g_http.arg("gap").toInt() : g_txGap;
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
  g_http.on("/api/wifi", HTTP_POST, [] {
    cors();
    g_prefs.putString("ssid", g_http.arg("ssid"));
    g_prefs.putString("pass", g_http.arg("pass"));
    g_http.send(200, "text/plain", "Gespeichert, Bridge startet neu");
    delay(300);
    ESP.restart();
  });
  g_http.onNotFound([] {
    if (g_http.method() == HTTP_OPTIONS) { cors(); g_http.send(204); return; }
    g_http.send(404, "text/plain", "not found");
  });
  g_http.begin();
}

// ---------- serial console ----------
static void dumpImage() {
  static const char* hx = "0123456789ABCDEF";
  char line[8 + IMG_PACKET * 2 + 1];
  Serial.println("# IMG BEGIN");
  for (uint32_t a = 0; a < IMG_SIZE; a += IMG_PACKET) {
    int k = 0;
    line[k++] = 'P'; line[k++] = ' ';
    line[k++] = hx[(a >> 12) & 15]; line[k++] = hx[(a >> 8) & 15]; line[k++] = hx[(a >> 4) & 15]; line[k++] = hx[a & 15];
    line[k++] = ' ';
    for (uint32_t j = 0; j < IMG_PACKET; j++) { line[k++] = hx[g_img[a + j] >> 4]; line[k++] = hx[g_img[a + j] & 15]; }
    line[k] = 0;
    Serial.println(line);
  }
  Serial.println("# IMG END");
}

static void handleLine(String s) {
  s.trim();
  if (!s.length()) return;
  if (s == "INFO" || s == "I") Serial.println("# INFO " + statusJson());
  else if (s == "GET") dumpImage();
  else if (s.startsWith("PUT ")) {  // PUT aaaa <256 hex>
    uint32_t a = strtoul(s.substring(4, 8).c_str(), nullptr, 16);
    uint8_t b[IMG_PACKET];
    if ((a & 0x7F) || a >= IMG_SIZE || parseHex(s.substring(9), b, IMG_PACKET) != IMG_PACKET || g_txState == 1) {
      Serial.println("# ERR put");
      return;
    }
    memcpy(g_img + a, b, IMG_PACKET);
    if (a == IMG_SIZE - IMG_PACKET) g_imgValid = true;
    Serial.printf("# OK %04X\n", (unsigned)a);
  } else if (s.startsWith("SEND")) {
    uint32_t gap = s.length() > 5 ? s.substring(5).toInt() : g_txGap;
    Serial.println(linkStartSend(gap) ? "# OK send" : "# ERR busy");
  } else if (s == "ABORT") { linkAbortSend(); Serial.println("# OK abort"); }
  else if (s == "RX") { linkResetReceive(); Serial.println("# OK rx"); }
  else if (s.startsWith("WIFI ")) {  // WIFI ssid<TAB>password
    String a = s.substring(5);
    int t = a.indexOf('\t');
    g_prefs.putString("ssid", t < 0 ? a : a.substring(0, t));
    g_prefs.putString("pass", t < 0 ? "" : a.substring(t + 1));
    Serial.println("# OK wifi");
    wifiStart();
  } else if (s == "WIFIOFF") { g_prefs.remove("ssid"); g_prefs.remove("pass"); Serial.println("# OK wifioff"); wifiStart(); }
  else if (s.startsWith("MIDI ")) {
    uint8_t b[256];
    size_t n = parseHex(s.substring(5), b, sizeof(b));
    midiSend(b, n);
    Serial.printf("# OK midi %u\n", (unsigned)n);
  } else if (s == "LVL") {
    uint32_t dm, dp;
    linkLevels(&dm, &dp);
    Serial.printf("# LVL dm=%lu dp=%lu\n", (unsigned long)dm, (unsigned long)dp);
  } else if (s.startsWith("FEED ")) {  // test: inject text as if received from the console
    linkFeed(s.c_str() + 5, s.length() - 5);
    Serial.println("# OK feed");
  } else if (s == "R") ESP.restart();
  else Serial.println("# ERR unknown (INFO GET PUT SEND ABORT RX WIFI WIFIOFF MIDI LVL R)");
}

void setup() {
  Serial.setRxBufferSize(16384);
  Serial.setTxBufferSize(4096);
  Serial.begin(921600);
  Serial2.begin(31250, SERIAL_8N1, -1, PIN_MIDI_TX);
  g_prefs.begin("dc192", false);
  linkSetEventHandler(onLinkEvent);
  linkBegin();
  Serial.printf("# DC192 bridge %s\n", FW_VERSION);
  wifiStart();
  httpSetup();
  Serial.println("# READY");
}

void loop() {
  static String line;
  while (Serial.available()) {
    char ch = Serial.read();
    if (ch == '\n') { handleLine(line); line = ""; }
    else if (ch != '\r') line += ch;
  }
  linkPoll();
  g_http.handleClient();
  delay(1);
}
