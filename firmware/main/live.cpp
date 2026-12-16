#include "live.h"
#include <esp_timer.h>
#include <freertos/FreeRTOS.h>
#include <freertos/task.h>
#include <lwip/sockets.h>
#include "ble.h"
#include "blog.h"
#include "config.h"
#include "net.h"
#include "util.h"

static const uint32_t LIVE_HOLD_MS = 60000;

// The live task alone receives the datagrams and plays them; the main loop only switches the radio over.
static int g_sock = -1;
static LiveMidiFn g_midiOut = nullptr;
static volatile uint32_t g_lastMs = 0;
static volatile bool g_wanted = false;
static volatile bool g_live = false;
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

static void liveTask(void*) {
  for (;;) {
    uint8_t d[80];
    sockaddr_in from;
    socklen_t fl = sizeof(from);
    const int n = recvfrom(g_sock, d, sizeof(d), 0, (sockaddr*)&from, &fl);
    if (n < 0) { delayMs(10); continue; }
    const uint32_t us = (uint32_t)esp_timer_get_time();
    if (n < 5 || n > 69 || d[0] != 'D' || d[1] != 'L' || (d[2] != 'K' && d[2] != 'M')) continue;
    if (d[2] == 'M' && n > 5 && firstTime(from.sin_addr.s_addr, from.sin_port, d[3] | (d[4] << 8))) g_midiOut(d + 5, n - 5);
    g_lastMs = millis();
    if (!g_wanted) { g_wanted = true; mainWake(); }
    uint8_t a[10] = {'D', 'L', 'A', d[3], d[4], (uint8_t)(g_live ? 1 : 0), (uint8_t)us, (uint8_t)(us >> 8), (uint8_t)(us >> 16), (uint8_t)(us >> 24)};
    sendto(g_sock, a, sizeof(a), 0, (sockaddr*)&from, fl);
  }
}

// Bluetooth off before sleep off, and the other way round: both at once abort the chip.
void radioQuiet(bool on) {
  if (on == g_quiet || !g_cfg.bleOn) return;
  g_quiet = on;
  if (on) { bleEnd(); netSleep(false); }
  else { netSleep(true); bleStart(); }
}

void liveBegin(LiveMidiFn midi) {
  g_midiOut = midi;
  g_sock = socket(AF_INET, SOCK_DGRAM, 0);
  sockaddr_in a = {};
  a.sin_family = AF_INET;
  a.sin_port = htons(LIVE_PORT);
  a.sin_addr.s_addr = INADDR_ANY;
  if (g_sock < 0 || bind(g_sock, (sockaddr*)&a, sizeof(a)) < 0) { blog("Live: UDP-Port %u nicht verfuegbar", LIVE_PORT); g_sock = -1; return; }
  if (!g_cfg.bleOn) { netSleep(false); g_live = true; }   // without Bluetooth there is no reason to sleep at all
  xTaskCreate(liveTask, "live", 3072, nullptr, 10, nullptr);
}

void livePoll(bool busy) {
  if (g_sock < 0 || !g_cfg.bleOn || busy) return;
  // Signed: the live task may set g_lastMs after millis() was read here, which must not count as a huge pause.
  if (g_wanted && (int32_t)(millis() - g_lastMs) > (int32_t)LIVE_HOLD_MS) g_wanted = false;
  if (g_wanted && !g_live && !bleConnected()) {
    radioQuiet(true);
    netTxPower(60);   // measured on a C3 board: fewer late packets at 15 dBm than at full power (20 dBm)
    g_live = true;
    blog("Live: an (Bluetooth pausiert)");
  } else if (!g_wanted && g_live) {
    g_live = false;
    netTxPower(78);
    radioQuiet(false);
    blog("Live: aus (Bluetooth wieder an)");
  }
}

bool liveActive() { return g_live; }
