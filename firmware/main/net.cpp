#include "net.h"
#include <esp_event.h>
#include <esp_mac.h>
#include <esp_netif.h>
#include <esp_rom_crc.h>
#include <esp_wifi.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <lwip/etharp.h>
#include <lwip/netif.h>
#include <lwip/tcpip.h>
#include <mdns.h>
#include <nvs.h>
#include <string.h>
#include <vector>
#include "blog.h"
#include "board.h"
#include "config.h"
#include "link.h"
#include "live.h"
#include "status.h"
#if CONFIG_DC192_EMULATOR
#include <esp_eth.h>
#endif

static bool g_up = false, g_ap = false;
static bool g_ready = false;                 // driver started
[[maybe_unused]] static bool g_sleep = true;     // modem sleep wanted
static volatile bool g_gotIp = false;
static volatile int g_reason = 0;            // last disconnect reason (0 = none)
static uint32_t g_usedMs = 0;                // last request of an app over WLAN (0 = none yet)
static bool g_opening = false;               // first 20 s after netStart()
static uint32_t g_openMs = 0, g_tryMs = 0;   // netStart(), last attempt to connect
static esp_netif_t* g_staIf = nullptr;
static esp_netif_t* g_apIf = nullptr;

bool netUp() { return g_up; }
bool netConnected() { return g_gotIp; }
bool netAp() { return g_ap; }
void netUsed() { g_usedMs = millis() | 1; }
bool netReached() { return g_usedMs != 0; }

static Str ipText(const esp_ip4_addr_t& a) { return fmt(IPSTR, IP2STR(&a)); }
static Str ipOf(esp_netif_t* n) {
  esp_netif_ip_info_t i = {};
  if (n) esp_netif_get_ip_info(n, &i);
  return ipText(i.ip);
}
Str netIp() { return ipOf(g_staIf); }
Str netApIp() { return ipOf(g_apIf); }

Str netMac() {
  uint8_t m[6] = {};
  esp_read_mac(m, ESP_MAC_WIFI_STA);
  return fmt("%02X:%02X:%02X:%02X:%02X:%02X", m[0], m[1], m[2], m[3], m[4], m[5]);
}

// Disconnect reasons (esp_wifi_types_generic.h) in plain words.
static Str reasonText(int r) {
  switch (r) {
    case 0: return "";
    case WIFI_REASON_NO_AP_FOUND: return "Netz \"" + g_cfg.ssid + "\" nicht gefunden (Name falsch, zu weit weg oder nur 5 GHz - die Bridge kann nur 2,4 GHz)";
    case WIFI_REASON_AUTH_FAIL: case WIFI_REASON_AUTH_EXPIRE: return "Anmeldung abgelehnt - Passwort falsch?";
    case WIFI_REASON_4WAY_HANDSHAKE_TIMEOUT: case WIFI_REASON_HANDSHAKE_TIMEOUT: return "Passwort falsch? (Schluesselaustausch fehlgeschlagen)";
    case WIFI_REASON_ASSOC_FAIL: return "Router hat die Verbindung abgelehnt (Zuordnung fehlgeschlagen)";
    case WIFI_REASON_CONNECTION_FAIL: return "Verbindung fehlgeschlagen";
    case WIFI_REASON_BEACON_TIMEOUT: return "Funkverbindung zum Router verloren (Signal zu schwach?)";
    case WIFI_REASON_ASSOC_LEAVE: return "Verbindung beendet";
    case WIFI_REASON_NO_AP_FOUND_W_COMPATIBLE_SECURITY: case WIFI_REASON_NO_AP_FOUND_IN_AUTHMODE_THRESHOLD:
      return "Netz \"" + g_cfg.ssid + "\" gefunden, aber seine Verschluesselung passt nicht zu den Einstellungen (Passwort gesetzt?)";
    default: return "WLAN-Fehler (Grund " + std::to_string(r) + ")";
  }
}
Str netErrorText() { return reasonText(g_reason); }

static void startMdns() {
  mdns_free();
  const esp_err_t e = mdns_init();
  if (e != ESP_OK || mdns_hostname_set(g_cfg.host.c_str()) != ESP_OK) { blog("mDNS: Start fehlgeschlagen"); return; }
  mdns_txt_item_t txt[] = {{"fw", FW_VERSION}};
  mdns_service_add(nullptr, "_dc192", "_tcp", 80, txt, 1);
  mdns_service_add(nullptr, "_http", "_tcp", 80, nullptr, 0);
}

static void coreInit() {
  esp_netif_init();
  esp_event_loop_create_default();
}

#if CONFIG_DC192_EMULATOR
// ---------- QEMU: the emulator's Ethernet card instead of WLAN ----------
static void onGotIp(void*, esp_event_base_t, int32_t, void*) { g_gotIp = true; mainWake(); }

static void retry() {}
static void checkRemembered() {}
static void openOwn() {}
int netRssi() { return -50; }
void netSleep(bool) {}
void netTxPower(int8_t) {}
static int apDevices() { return 0; }
Str netScanJson(Str& err) { err = "Suche fehlgeschlagen"; return ""; }

void netStart() {
  g_ap = false;
  g_up = false;
  if (!g_cfg.wifiOn) { blog("WLAN: aus (Einstellung)"); return; }
  if (!g_ready) {
    g_ready = true;
    coreInit();
    esp_event_handler_register(IP_EVENT, IP_EVENT_ETH_GOT_IP, onGotIp, nullptr);
    esp_netif_config_t nc = ESP_NETIF_DEFAULT_ETH();
    g_staIf = esp_netif_new(&nc);
    eth_mac_config_t mc = ETH_MAC_DEFAULT_CONFIG();
    eth_phy_config_t pc = ETH_PHY_DEFAULT_CONFIG();
    pc.autonego_timeout_ms = 100;
    esp_eth_config_t ec = ETH_DEFAULT_CONFIG(esp_eth_mac_new_openeth(&mc), esp_eth_phy_new_generic(&pc));
    esp_eth_handle_t h = nullptr;
    esp_eth_driver_install(&ec, &h);
    esp_netif_attach(g_staIf, esp_eth_new_netif_glue(h));
    esp_eth_start(h);
  }
  g_up = true;
  startMdns();
}

#else
// ---------- WLAN ----------
// Reasons after which another attempt makes sense at once; netWatch() takes care of the others.
static bool reconnectable(int r) {
  switch (r) {
    case WIFI_REASON_UNSPECIFIED: case WIFI_REASON_AUTH_EXPIRE: case WIFI_REASON_AUTH_LEAVE: case WIFI_REASON_DISASSOC_DUE_TO_INACTIVITY:
    case WIFI_REASON_ASSOC_TOOMANY: case WIFI_REASON_CLASS2_FRAME_FROM_NONAUTH_STA: case WIFI_REASON_CLASS3_FRAME_FROM_NONASSOC_STA: case WIFI_REASON_ASSOC_NOT_AUTHED:
    case WIFI_REASON_MIC_FAILURE: case WIFI_REASON_4WAY_HANDSHAKE_TIMEOUT: case WIFI_REASON_GROUP_KEY_UPDATE_TIMEOUT:
    case WIFI_REASON_IE_IN_4WAY_DIFFERS: case WIFI_REASON_INVALID_PMKID: case WIFI_REASON_802_1X_AUTH_FAILED:
    case WIFI_REASON_BEACON_TIMEOUT: case WIFI_REASON_NO_AP_FOUND: case WIFI_REASON_ASSOC_FAIL: case WIFI_REASON_HANDSHAKE_TIMEOUT:
    case WIFI_REASON_CONNECTION_FAIL: case WIFI_REASON_AP_TSF_RESET: case WIFI_REASON_ROAMING:
    case WIFI_REASON_NO_AP_FOUND_W_COMPATIBLE_SECURITY: case WIFI_REASON_NO_AP_FOUND_IN_AUTHMODE_THRESHOLD:
      return true;
    default: return false;
  }
}

int netRssi() {
  int r = 0;
  return esp_wifi_sta_get_rssi(&r) == ESP_OK ? r : 0;
}

// The access point of the last connection is tried first, without searching all channels: that takes 1 s instead of 5 s,
// and the bridge starts whenever the console is switched on. Only remembered with a good signal, so that it does not
// stay with a distant access point while a better one is near.
struct Remembered { uint32_t ssid; uint8_t bssid[6]; uint8_t channel; uint8_t unused; };
static const int REMEMBER_DBM = -75;
static const uint32_t REMEMBERED_MS = 2500;
static volatile bool g_pinned = false;       // only the remembered access point is allowed now
static volatile bool g_linked = false;       // connected to an access point, perhaps still without an IP address
static volatile bool g_pinLost = false;      // it is gone: search for the others
static volatile bool g_newIp = false;        // checkRemembered() has to look at g_ap1
static volatile bool g_searching = false;    // netScanJson() needs the radio
static wifi_ap_record_t g_ap1;               // connected access point

static uint32_t ssidCrc() { return esp_rom_crc32_le(0, (const uint8_t*)g_cfg.ssid.data(), g_cfg.ssid.size()); }

static bool loadRemembered(Remembered& r) {
  nvs_handle_t h;
  size_t n = sizeof(r);
  if (nvs_open("net", NVS_READONLY, &h) != ESP_OK) return false;
  const bool ok = nvs_get_blob(h, "last", &r, &n) == ESP_OK && n == sizeof(r) && r.ssid == ssidCrc() && r.channel >= 1 && r.channel <= 13;
  nvs_close(h);
  return ok;
}

// After each connection: remembers the access point or forgets it. Writes to flash only if something changes.
static void checkRemembered() {
  if (!g_newIp) return;
  g_newIp = false;
  Remembered old = {}, now = {};
  const bool had = loadRemembered(old), good = g_ap1.rssi >= REMEMBER_DBM;
  now.ssid = ssidCrc();
  memcpy(now.bssid, g_ap1.bssid, 6);
  now.channel = g_ap1.primary;
  if (good ? had && !memcmp(&old, &now, sizeof(now)) : !had) return;
  nvs_handle_t h;
  if (nvs_open("net", NVS_READWRITE, &h) != ESP_OK) return;
  if (good) nvs_set_blob(h, "last", &now, sizeof(now));
  else nvs_erase_key(h, "last");
  nvs_commit(h);
  nvs_close(h);
}

static void onWifi(void*, esp_event_base_t, int32_t id, void* data) {
  static bool first = true;
  switch (id) {
    case WIFI_EVENT_STA_START: esp_wifi_set_ps(g_sleep ? WIFI_PS_MIN_MODEM : WIFI_PS_NONE); break;
    case WIFI_EVENT_STA_CONNECTED: g_linked = true; blog("WLAN: mit %s verbunden, warte auf IP", g_cfg.ssid.c_str()); break;
    case WIFI_EVENT_STA_DISCONNECTED: {
      const int r = ((wifi_event_sta_disconnected_t*)data)->reason;
      const bool was = g_linked;
      g_gotIp = false;
      g_linked = false;
      if (r == WIFI_REASON_STA_LEAVING) break;       // the bridge itself ended the attempt before; the app must see why that one failed
      if (g_pinned && r != WIFI_REASON_ASSOC_LEAVE) {
        if (was) blog("WLAN: getrennt - %s (Grund %d)", reasonText(r).c_str(), r);
        g_pinLost = true;
        mainWake();
        break;
      }
      if (r != g_reason) blog("WLAN: getrennt - %s (Grund %d)", reasonText(r).c_str(), r);
      g_reason = r;
      if (r == WIFI_REASON_ASSOC_LEAVE) break;       // on purpose
      if ((first || reconnectable(r)) && !g_searching) esp_wifi_connect();
      first = false;
      break;
    }
    case WIFI_EVENT_AP_START: blog("WLAN: eigenes Netz %s offen (%s)", g_cfg.apSsid.c_str(), netApIp().c_str()); break;
    case WIFI_EVENT_AP_STACONNECTED: blog("WLAN: Geraet hat sich mit dem eigenen Netz verbunden"); break;
    case WIFI_EVENT_AP_STADISCONNECTED: blog("WLAN: Geraet hat das eigene Netz verlassen"); break;
    default: break;
  }
}

static void onIp(void*, esp_event_base_t, int32_t id, void* data) {
  if (id == IP_EVENT_STA_LOST_IP) { g_gotIp = false; return; }
  if (id != IP_EVENT_STA_GOT_IP) return;
  wifi_ap_record_t& ap = g_ap1;
  esp_wifi_sta_get_ap_info(&ap);
  g_reason = 0;
  g_gotIp = true;
  g_newIp = true;
  mainWake();
  blog("WLAN: IP %s, Signal %d dBm, Sender %02X:%02X:%02X:%02X:%02X:%02X Kanal %d", ipText(((ip_event_got_ip_t*)data)->ip_info.ip).c_str(),
       ap.rssi, ap.bssid[0], ap.bssid[1], ap.bssid[2], ap.bssid[3], ap.bssid[4], ap.bssid[5], ap.primary);
}

static bool driverInit() {
  if (g_ready) return true;
  coreInit();
  g_staIf = esp_netif_create_default_wifi_sta();
  g_apIf = esp_netif_create_default_wifi_ap();
  wifi_init_config_t cfg = WIFI_INIT_CONFIG_DEFAULT();
  cfg.nvs_enable = 0;                        // own settings are in config.cpp; the driver must not bring back others
  const esp_err_t e = esp_wifi_init(&cfg);
  if (e != ESP_OK) { blog("WLAN: Start fehlgeschlagen (%s)", esp_err_to_name(e)); return false; }
  esp_wifi_set_storage(WIFI_STORAGE_RAM);
  esp_event_handler_register(WIFI_EVENT, ESP_EVENT_ANY_ID, onWifi, nullptr);
  esp_event_handler_register(IP_EVENT, ESP_EVENT_ANY_ID, onIp, nullptr);
  g_ready = true;
  return true;
}

static void copyText(uint8_t* to, size_t size, const Str& s) {   // zero-terminated only if there is room, as the driver wants it
  memset(to, 0, size);
  memcpy(to, s.data(), s.size() < size ? s.size() : size);
}

static void setMode(wifi_mode_t m) {
  esp_wifi_set_mode(m);
  esp_wifi_start();
  // Channels 1-13 like up to 3.6.0; the driver's own default has been 1-11 since ESP-IDF 5.
  wifi_country_t c = {};
  memcpy(c.cc, "01", 3);
  c.schan = 1;
  c.nchan = 13;
  c.policy = WIFI_COUNTRY_POLICY_AUTO;
  esp_wifi_set_country(&c);
}

static void connectHome(const Remembered* only = nullptr) {
  g_pinned = false;
  g_pinLost = false;
  g_gotIp = false;
  esp_wifi_disconnect();                     // if it was connected or is just trying
  wifi_config_t c = {};
  copyText(c.sta.ssid, sizeof(c.sta.ssid), g_cfg.ssid);
  copyText(c.sta.password, sizeof(c.sta.password), g_cfg.pass);
  c.sta.scan_method = WIFI_ALL_CHANNEL_SCAN;           // several access points with the same name: take the strongest,
  c.sta.sort_method = WIFI_CONNECT_AP_BY_SIGNAL;       // not the first one found
  if (only) {
    c.sta.scan_method = WIFI_FAST_SCAN;
    c.sta.channel = only->channel;
    c.sta.bssid_set = true;
    memcpy(c.sta.bssid, only->bssid, 6);
  }
  c.sta.threshold.rssi = -127;
  c.sta.threshold.authmode = g_cfg.pass.length() ? WIFI_AUTH_WPA2_PSK : WIFI_AUTH_OPEN;
  c.sta.pmf_cfg.capable = true;
  c.sta.sae_pwe_h2e = WPA3_SAE_PWE_BOTH;
  const esp_err_t e = esp_wifi_set_config(WIFI_IF_STA, &c);
  if (e != ESP_OK) blog("WLAN: Einstellungen abgelehnt (%s)", esp_err_to_name(e));
  g_pinned = only != nullptr;
  g_tryMs = millis();
  esp_wifi_connect();
}

static void retry() {
  blog("WLAN: neuer Versuch");
  connectHome();
}

static void openOwn() {
  setMode(g_cfg.ssid.length() ? WIFI_MODE_APSTA : WIFI_MODE_AP);
  wifi_config_t c = {};
  copyText(c.ap.ssid, sizeof(c.ap.ssid), g_cfg.apSsid);
  copyText(c.ap.password, sizeof(c.ap.password), g_cfg.apPass);
  c.ap.ssid_len = g_cfg.apSsid.size();
  c.ap.channel = 1;
  c.ap.max_connection = 4;
  c.ap.beacon_interval = 100;
  c.ap.authmode = g_cfg.apPass.length() ? WIFI_AUTH_WPA2_PSK : WIFI_AUTH_OPEN;
  c.ap.pairwise_cipher = g_cfg.apPass.length() ? WIFI_CIPHER_TYPE_CCMP : WIFI_CIPHER_TYPE_NONE;
  const esp_err_t e = esp_wifi_set_config(WIFI_IF_AP, &c);
  if (e != ESP_OK) blog("WLAN: eigenes Netz nicht moeglich (%s)", esp_err_to_name(e));
}

void netStart() {
  g_ap = false;
  g_up = false;
  if (!g_cfg.wifiOn) { blog("WLAN: aus (Einstellung)"); return; }
  if (!driverInit()) return;
  esp_netif_set_hostname(g_staIf, g_cfg.host.c_str());
  esp_netif_set_hostname(g_apIf, g_cfg.host.c_str());
  g_gotIp = false;
  g_up = true;
  startMdns();
  if (!g_cfg.ssid.length()) { g_ap = true; openOwn(); return; }
  setMode(WIFI_MODE_STA);
  blog("WLAN: verbinde mit %s", g_cfg.ssid.c_str());
  g_opening = true;
  g_openMs = millis();
  Remembered r;
  connectHome(loadRemembered(r) ? &r : nullptr);
}

void netSleep(bool on) {
  g_sleep = on;
  if (g_ready) esp_wifi_set_ps(on ? WIFI_PS_MIN_MODEM : WIFI_PS_NONE);
}

void netTxPower(int8_t quarterDbm) { if (g_ready) esp_wifi_set_max_tx_power(quarterDbm); }

static int apDevices() {
  static wifi_sta_list_t l;
  return esp_wifi_ap_get_sta_list(&l) == ESP_OK ? l.num : 0;
}

// ---------- search for networks ----------
static bool scanAll(std::vector<wifi_ap_record_t>& found) {
  wifi_mode_t m = WIFI_MODE_NULL;
  esp_wifi_get_mode(&m);
  if (m == WIFI_MODE_AP) esp_wifi_set_mode(WIFI_MODE_APSTA);   // the access point alone cannot search
  wifi_scan_config_t c = {};
  c.scan_type = WIFI_SCAN_TYPE_ACTIVE;
  // Half of what 3.6.0 asked for: with Bluetooth on, the driver now takes twice as long, and the apps wait 15 s at most.
  c.scan_time.active.min = 50;
  c.scan_time.active.max = 150;
  if (esp_wifi_scan_start(&c, true) != ESP_OK) return false;
  uint16_t n = 0;
  esp_wifi_scan_get_ap_num(&n);
  if (n > 40) n = 40;                        // sorted by signal
  found.resize(n);
  if (n && esp_wifi_scan_get_ap_records(&n, found.data()) != ESP_OK) n = 0;
  esp_wifi_clear_ap_list();
  found.resize(n);
  return true;
}

Str netScanJson(Str& err) {
  if (!g_up) { err = "WLAN der Bridge ist aus"; return ""; }
  if (g_txState == 1) { err = "Bridge sendet gerade an das Pult"; return ""; }
  blog("WLAN: suche Netze");
  std::vector<wifi_ap_record_t> l;
  const bool interrupt = g_cfg.ssid.length() && !g_gotIp;   // attempts to connect would make the search fail
  g_searching = true;
  if (interrupt) esp_wifi_disconnect();
  const bool ok = scanAll(l);
  g_searching = false;
  if (interrupt) connectHome();
  if (!ok) { err = "Suche fehlgeschlagen"; return ""; }
  Str s = "[";
  int out = 0;
  for (size_t i = 0; i < l.size() && out < 25; i++) {
    const char* id = (const char*)l[i].ssid;
    bool dup = !id[0];
    for (size_t j = 0; j < i && !dup; j++) dup = !strcmp((const char*)l[j].ssid, id);
    if (dup) continue;
    if (out++) s += ",";
    s += "{\"ssid\":\"" + jsonEsc(id) + fmt("\",\"rssi\":%d,\"ch\":%d,\"open\":%s}", l[i].rssi, l[i].primary, l[i].authmode == WIFI_AUTH_OPEN ? "true" : "false");
  }
  blog("WLAN: %d Netze gefunden", out);
  return s + "]";
}
#endif

// ---------- watch over the connection ----------
static bool inUse() { return g_usedMs && millis() - g_usedMs < 15000; }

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
  if (!g_gotIp || g_ap || busy || liveActive()) { step = missed = 0; upMs = stepMs = millis(); return; }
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
      if (inUse()) return;               // an app reaches the bridge, so the connection works
      blog("WLAN: Router antwortet nicht mehr, melde neu an");
      g_gotIp = false;
      retry();
    }
  }
}

// Gets the bridge into the home network, opens its own one if that fails, and keeps trying.
static void homeWatch(bool busy) {
  static uint32_t downMs = 0;
  if (!g_up || !g_cfg.ssid.length()) return;
  checkRemembered();
  if (g_gotIp) { g_opening = false; downMs = 0; return; }
  const uint32_t now = millis() | 1;
#if !CONFIG_DC192_EMULATOR
  if (g_pinLost || (g_pinned && now - g_tryMs > REMEMBERED_MS && !g_linked)) {
    blog("WLAN: letzter Sender nicht erreichbar, suche alle");
    connectHome();
    return;
  }
#endif
  if (g_opening) {
    if (now - g_openMs > 20000) {
      g_opening = false;
      blog("WLAN: Heimnetz nach 20 s nicht erreicht - %s", g_reason ? reasonText(g_reason).c_str() : "keine Antwort");
      // Without Bluetooth the access point is the only way in, so it is forced on.
      if (g_cfg.apFallback || !g_cfg.bleOn) { g_ap = true; openOwn(); }
    } else if (now - g_tryMs > 8000) retry();   // the search alone takes up to 5 s; a refused login is not always repeated by the driver
    return;
  }
  if (!downMs) { downMs = g_tryMs = now; return; }
  if (now - g_tryMs > (g_ap ? 60000u : 10000u)) {
    g_tryMs = now;
    if (!busy && !(g_ap && apDevices())) retry();   // a retry disturbs devices in the own network
  }
}

void netWatch(bool busy) { homeWatch(busy); routerWatch(busy); }
