#include "live.h"
#include <WiFi.h>
#include <lwip/sockets.h>
#include <esp_wifi.h>
#include "ble.h"
#include "blog.h"
#include "config.h"

static const uint32_t LIVE_HOLD_MS = 60000;
static const uint32_t BLE_LIVE_HOLD_MS = 15000;

// Memory is short while WLAN and Bluetooth both run, so the socket is polled from loop() in normal operation and gets
// its own task only in live mode, when Bluetooth has released its memory.
static int g_sock = -1;
static LiveMidiFn g_midiOut = nullptr;
static volatile uint32_t g_lastMs = 0;
static volatile bool g_wanted = false;
static volatile bool g_live = false;
static volatile bool g_task = false;      // the receive task owns the socket
static bool g_quiet = false;              // Bluetooth paused (live mode or update)

// Recently played MIDI datagrams.
struct Seen { uint32_t ip; uint16_t port; uint16_t seq; bool used; };
static Seen g_seen[32];
static uint8_t g_seenPos = 0;

static bool firstTime(uint32_t ip, uint16_t port, uint16_t seq) {
  for (const Seen& s : g_seen) if (s.used && s.ip == ip && s.port == port && s.seq == seq) return false;
  g_seen[g_seenPos] = {ip, port, seq, true};
  g_seenPos = (g_seenPos + 1) % (sizeof(g_seen) / sizeof(g_seen[0]));
  return true;
}

// Handles one datagram; false if none arrived.
static bool receiveOne(int flags) {
  uint8_t d[80];
  sockaddr_in from;
  socklen_t fl = sizeof(from);
  int n = recvfrom(g_sock, d, sizeof(d), flags, (sockaddr*)&from, &fl);
  if (n < 0) return false;
  uint32_t us = micros();
#ifdef LIVE_DIAG
  if (n == 7 && d[0] == 'D' && d[1] == 'L' && d[2] == 'X') {   // experiment: TX power (0.25 dBm)
    if (d[5]) esp_wifi_set_max_tx_power(d[5]);
    int8_t pw = 0; uint8_t pr = 0; wifi_ps_type_t ps; esp_wifi_get_max_tx_power(&pw); esp_wifi_get_protocol(WIFI_IF_STA, &pr); esp_wifi_get_ps(&ps);
    if (d[6]) { wlanPause(true); delay(d[6] * 1000); wlanPause(false); }   // WLAN off for some seconds, as in Bluetooth live mode
    blog("Diag: power %d protocol %d ps %d ch %d bssid %s", pw, pr, (int)ps, (int)WiFi.channel(), WiFi.BSSIDstr().c_str());
    return true;
  }
#endif
  if (n < 5 || n > 69 || d[0] != 'D' || d[1] != 'L' || (d[2] != 'K' && d[2] != 'M')) return true;
  if (d[2] == 'M' && n > 5 && firstTime(from.sin_addr.s_addr, from.sin_port, d[3] | (d[4] << 8))) g_midiOut(d + 5, n - 5);
  g_lastMs = millis();
  g_wanted = true;
  uint8_t a[10] = {'D', 'L', 'A', d[3], d[4], (uint8_t)(g_live ? 1 : 0), (uint8_t)us, (uint8_t)(us >> 8), (uint8_t)(us >> 16), (uint8_t)(us >> 24)};
  sendto(g_sock, a, sizeof(a), 0, (sockaddr*)&from, fl);
  return true;
}

static void liveTask(void*) {
  while (g_live) if (!receiveOne(0)) vTaskDelay(1);   // waits up to SO_RCVTIMEO for a datagram
  g_task = false;
  vTaskDelete(nullptr);
}

static void startTask() {
  // Measured on a C3 board: fewer late packets at 15 dBm than at full power (20 dBm).
  if (g_cfg.bleOn) WiFi.setTxPower(WIFI_POWER_15dBm);
  g_live = true;
  g_task = true;
  if (xTaskCreate(liveTask, "live", 3072, nullptr, 10, nullptr) != pdPASS) g_task = false;  // loop() keeps polling
}

// Bluetooth off before sleep off, and the other way round: both at once abort the chip.
void radioQuiet(bool on) {
  if (on == g_quiet || !g_cfg.bleOn) return;
  g_quiet = on;
  if (on) { bleEnd(); WiFi.setSleep(false); }
  else { WiFi.setSleep(true); bleStart(); }
}

void liveBegin(LiveMidiFn midi) {
  g_midiOut = midi;
  g_sock = socket(AF_INET, SOCK_DGRAM, 0);
  sockaddr_in a = {};
  a.sin_family = AF_INET;
  a.sin_port = htons(LIVE_PORT);
  a.sin_addr.s_addr = INADDR_ANY;
  if (g_sock < 0 || bind(g_sock, (sockaddr*)&a, sizeof(a)) < 0) { blog("Live: UDP-Port %u nicht verfuegbar", LIVE_PORT); g_sock = -1; return; }
  timeval tv = {0, 200000};
  setsockopt(g_sock, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));
  if (!g_cfg.bleOn) { WiFi.setSleep(false); startTask(); }  // without Bluetooth there is no reason to sleep at all
}

void livePoll(bool busy) {
  if (g_sock < 0) return;
  if (!g_task) for (int i = 0; i < 8 && receiveOne(MSG_DONTWAIT); i++) {}
  if (!g_cfg.bleOn || busy) return;
  if (g_wanted && millis() - g_lastMs > LIVE_HOLD_MS) g_wanted = false;
  if (g_wanted && !g_live && !bleConnected()) {
    radioQuiet(true);
    startTask();
    blog("Live: an (Bluetooth pausiert)");
  } else if (!g_wanted && g_live) {
    g_live = false;
    while (g_task) delay(5);
    WiFi.setTxPower(WIFI_POWER_19_5dBm);
    radioQuiet(false);
    blog("Live: aus (Bluetooth wieder an)");
  }
}

bool liveActive() { return g_live; }

// ---------- live mode over Bluetooth ----------
static bool g_bleLive = false;
static bool g_wlanPaused = false;
static uint32_t g_bleLiveMs = 0;
static uint32_t g_rttN = 0, g_rttSum = 0, g_rttMax = 0;

bool wlanPaused() { return g_wlanPaused; }

int bleLiveKeep(uint16_t units, uint32_t rttMs) {
  if (!bleConnected()) return 0;
  units = constrain(units, (uint16_t)6, (uint16_t)24);
  if (!g_bleLive) {
    g_bleLive = true;
    g_rttN = g_rttSum = g_rttMax = 0;
    blog("Bluetooth-Live: an (Takt %u us)", (unsigned)bleInterval() * 1250);
    if (bleInterval() != units) bleRequestInterval(units);
  } else if (rttMs) {
    g_rttN++;
    g_rttSum += rttMs;
    if (rttMs > g_rttMax) g_rttMax = rttMs;
  }
  g_bleLiveMs = millis();
  return g_wlanPaused || !g_cfg.wifiOn ? 1 : 2;
}

void bleLiveEnd() {
  if (!g_bleLive) return;
  g_bleLive = false;
  blog("Bluetooth-Live: aus (%u Messungen, Antwort im Mittel %u ms, laengste %u ms, Takt %u us)", (unsigned)g_rttN,
       (unsigned)(g_rttN ? g_rttSum / g_rttN : 0), (unsigned)g_rttMax, (unsigned)bleInterval() * 1250);
  if (g_wlanPaused) { g_wlanPaused = false; wlanPause(false); }
}

void bleLivePoll(bool busy) {
  if (!g_bleLive) return;
  if (!bleConnected() || millis() - g_bleLiveMs > BLE_LIVE_HOLD_MS) { bleLiveEnd(); return; }
  if (!g_wlanPaused && g_cfg.wifiOn && !busy && !g_live && !wlanInUse()) { g_wlanPaused = true; wlanPause(true); }
}
