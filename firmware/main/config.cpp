#include "config.h"
#include "board.h"
#include <nvs.h>
#include <stdlib.h>

BridgeConfig g_cfg;

// Same namespace, keys and value types as Arduino's Preferences in the firmwares up to 3.6.0.
static struct {
  nvs_handle_t h = 0;
  Str getString(const char* k, const char* def) {
    size_t n = 0;
    if (nvs_get_str(h, k, nullptr, &n) != ESP_OK || !n) return def;
    Str s(n, 0);
    if (nvs_get_str(h, k, &s[0], &n) != ESP_OK) return def;
    s.resize(n - 1);   // without the final zero
    return s;
  }
  bool getBool(const char* k, bool def) { uint8_t v; return nvs_get_u8(h, k, &v) == ESP_OK ? v == 1 : def; }
  int getInt(const char* k, int def) { int32_t v; return nvs_get_i32(h, k, &v) == ESP_OK ? (int)v : def; }
  void putString(const char* k, const Str& v) { if (nvs_set_str(h, k, v.c_str()) == ESP_OK) nvs_commit(h); }
  void putBool(const char* k, bool v) { if (nvs_set_u8(h, k, v ? 1 : 0) == ESP_OK) nvs_commit(h); }
  void putInt(const char* k, int v) { if (nvs_set_i32(h, k, v) == ESP_OK) nvs_commit(h); }
  void clear() { if (nvs_erase_all(h) == ESP_OK) nvs_commit(h); }
} P;

static Str jsonEsc(const Str& s) {
  Str o;
  for (char c : s) {
    if (c == '"' || c == '\\') { o += '\\'; o += c; }
    else if ((uint8_t)c < 0x20) o += ' ';
    else o += c;
  }
  return o;
}

void cfgLoad() {
  if (!P.h) nvs_open("dc192", NVS_READWRITE, &P.h);
  g_cfg.host = P.getString("host", "dc192");
  g_cfg.bleName = P.getString("ble_name", "DC192-Bridge");
  g_cfg.wifiOn = P.getBool("wifi", true);
  g_cfg.bleOn = P.getBool("ble", true);
  g_cfg.ssid = P.getString("ssid", "");
  g_cfg.pass = P.getString("pass", "");
  g_cfg.apFallback = P.getBool("ap", true);
  g_cfg.apSsid = P.getString("ap_ssid", "DC192-Bridge");
  g_cfg.apPass = P.getString("ap_pass", "dc192bridge");
  g_cfg.txGap = P.getInt("tx_gap", 50);
  g_cfg.baud = P.getInt("baud", 37500);
  g_cfg.midiPin = P.getInt("midi_pin", DEFAULT_MIDI_PIN);
  if (!g_cfg.wifiOn && !g_cfg.bleOn) g_cfg.bleOn = true;  // never lock ourselves out
}

static bool parseBool(const Str& v, bool& out) {
  Str s = trim(lower(v));
  if (s == "1" || s == "on" || s == "true" || s == "an" || s == "ja") { out = true; return true; }
  if (s == "0" || s == "off" || s == "false" || s == "aus" || s == "nein") { out = false; return true; }
  return false;
}

static bool parseInt(const Str& v, int lo, int hi, int& out) {
  Str s = trim(v);
  if (!s.length()) return false;
  for (size_t i = 0; i < s.length(); i++) if (s[i] < '0' || s[i] > '9') return false;
  long x = strtol(s.c_str(), nullptr, 10);
  if (x < lo || x > hi) return false;
  out = (int)x;
  return true;
}

static bool validHost(const Str& s) {
  if (s.length() < 1 || s.length() > 31) return false;
  for (char c : s) if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '-')) return false;
  return s[0] != '-';
}

static bool validMidiPin(int p) {
  if (p == PIN_USB_DM || p == PIN_USB_DP) return false;
#if CONFIG_IDF_TARGET_ESP32C3
  return p >= 0 && p <= 21 && !(p >= 11 && p <= 17);  // 11..17: SPI flash
#else
  return p >= 1 && p <= 48 && !(p >= 26 && p <= 37);  // 26..37: flash/PSRAM
#endif
}

Str cfgSet(const Str& keyIn, const Str& value) {
  const Str key = lower(trim(keyIn));
  bool b; int i;
  if (key == "host") {
    if (!validHost(value)) return "Hostname: 1-31 Zeichen, nur Buchstaben, Ziffern und Bindestrich";
    g_cfg.host = value; P.putString("host", value);
  } else if (key == "ble_name") {
    if (value.length() < 1 || value.length() > 29) return "Bluetooth-Name: 1-29 Zeichen";
    g_cfg.bleName = value; P.putString("ble_name", value);
  } else if (key == "wifi" || key == "ble") {
    if (!parseBool(value, b)) return "Wert muss 0 oder 1 sein";
    bool w = key == "wifi" ? b : g_cfg.wifiOn, l = key == "ble" ? b : g_cfg.bleOn;
    if (!w && !l) return "WLAN und Bluetooth koennen nicht beide aus sein";
    if (key == "wifi") { g_cfg.wifiOn = b; P.putBool("wifi", b); }
    else { g_cfg.bleOn = b; P.putBool("ble", b); }
  } else if (key == "ssid") {
    if (value.length() > 32) return "SSID: hoechstens 32 Zeichen";
    g_cfg.ssid = value; P.putString("ssid", value);
  } else if (key == "pass") {
    if (value.length() > 63) return "Passwort: hoechstens 63 Zeichen";
    g_cfg.pass = value; P.putString("pass", value);
  } else if (key == "ap") {
    if (!parseBool(value, b)) return "Wert muss 0 oder 1 sein";
    g_cfg.apFallback = b; P.putBool("ap", b);
  } else if (key == "ap_ssid") {
    if (value.length() < 1 || value.length() > 32) return "Access-Point-Name: 1-32 Zeichen";
    g_cfg.apSsid = value; P.putString("ap_ssid", value);
  } else if (key == "ap_pass") {
    if (value.length() && (value.length() < 8 || value.length() > 63)) return "Access-Point-Passwort: leer (offen) oder 8-63 Zeichen";
    g_cfg.apPass = value; P.putString("ap_pass", value);
  } else if (key == "tx_gap") {
    if (!parseInt(value, 0, 1000, i)) return "Sendepause: 0-1000 ms";
    g_cfg.txGap = i; P.putInt("tx_gap", i);
  } else if (key == "baud") {
    if (!parseInt(value, 1200, 250000, i)) return "Baudrate: 1200-250000";
    g_cfg.baud = i; P.putInt("baud", i);
  } else if (key == "midi_pin") {
    if (!parseInt(value, 0, 48, i) || !validMidiPin(i)) return "Dieser GPIO ist als MIDI-Ausgang nicht erlaubt";
    g_cfg.midiPin = i; P.putInt("midi_pin", i);
  } else {
    return "Unbekannte Einstellung: " + key;
  }
  return "";
}

Str cfgJson() {
  Str s = "{";
  s += "\"board\":\"" BOARD_NAME "\"";
  s += ",\"host\":\"" + jsonEsc(g_cfg.host) + "\"";
  s += ",\"ble_name\":\"" + jsonEsc(g_cfg.bleName) + "\"";
  s += ",\"wifi\":" + Str(g_cfg.wifiOn ? "1" : "0");
  s += ",\"ble\":" + Str(g_cfg.bleOn ? "1" : "0");
  s += ",\"ssid\":\"" + jsonEsc(g_cfg.ssid) + "\"";
  s += ",\"pass_set\":" + Str(g_cfg.pass.length() ? "true" : "false");
  s += ",\"ap\":" + Str(g_cfg.apFallback ? "1" : "0");
  s += ",\"ap_ssid\":\"" + jsonEsc(g_cfg.apSsid) + "\"";
  s += ",\"ap_pass_set\":" + Str(g_cfg.apPass.length() ? "true" : "false");
  s += ",\"tx_gap\":" + std::to_string(g_cfg.txGap);
  s += ",\"baud\":" + std::to_string(g_cfg.baud);
  s += ",\"midi_pin\":" + std::to_string(g_cfg.midiPin);
  s += ",\"midi_pin_default\":" + std::to_string(DEFAULT_MIDI_PIN);
  s += "}";
  return s;
}

void cfgFactoryReset() { P.clear(); }

void cfgRescue() {
  g_cfg.wifiOn = true; g_cfg.bleOn = true; g_cfg.apFallback = true;
  P.putBool("wifi", true); P.putBool("ble", true); P.putBool("ap", true);
}
