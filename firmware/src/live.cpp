#include "live.h"
#include <AsyncUDP.h>
#include <WiFi.h>
#include "ble.h"
#include "blog.h"
#include "config.h"

static const uint32_t LIVE_HOLD_MS = 60000;

static AsyncUDP g_udp;
static LiveMidiFn g_midiOut = nullptr;
static volatile uint32_t g_lastMs = 0;
static volatile bool g_wanted = false;
static volatile bool g_live = false;

// Recently played MIDI datagrams. Only touched by the AsyncUDP task.
struct Seen { uint32_t ip; uint16_t port; uint16_t seq; bool used; };
static Seen g_seen[32];
static uint8_t g_seenPos = 0;

static bool firstTime(uint32_t ip, uint16_t port, uint16_t seq) {
  for (const Seen& s : g_seen) if (s.used && s.ip == ip && s.port == port && s.seq == seq) return false;
  g_seen[g_seenPos] = {ip, port, seq, true};
  g_seenPos = (g_seenPos + 1) % (sizeof(g_seen) / sizeof(g_seen[0]));
  return true;
}

static void onPacket(AsyncUDPPacket& p) {
  const uint8_t* d = p.data();
  size_t n = p.length();
  if (n < 5 || n > 69 || d[0] != 'D' || d[1] != 'L' || (d[2] != 'K' && d[2] != 'M')) return;
  if (d[2] == 'M' && n > 5 && firstTime((uint32_t)p.remoteIP(), p.remotePort(), d[3] | (d[4] << 8))) g_midiOut(d + 5, n - 5);
  g_lastMs = millis();
  g_wanted = true;
  uint8_t a[6] = {'D', 'L', 'A', d[3], d[4], (uint8_t)(g_live ? 1 : 0)};
  p.write(a, sizeof(a));
}

void liveBegin(LiveMidiFn midi) {
  g_midiOut = midi;
  if (!g_cfg.bleOn) { WiFi.setSleep(false); g_live = true; }  // without Bluetooth there is no reason to sleep at all
  if (!g_udp.listen(LIVE_PORT)) { blog("Live: UDP-Port %u nicht verfuegbar", LIVE_PORT); return; }
  g_udp.onPacket(onPacket);
}

void livePoll(bool busy) {
  if (!g_cfg.bleOn || busy) return;
  if (g_wanted && millis() - g_lastMs > LIVE_HOLD_MS) g_wanted = false;
  if (g_wanted && !g_live && !bleConnected()) {
    bleEnd();                // first Bluetooth off, then sleep off: the other order aborts the chip
    WiFi.setSleep(false);
    g_live = true;
    blog("Live: an (Bluetooth pausiert)");
  } else if (!g_wanted && g_live) {
    WiFi.setSleep(true);
    g_live = false;
    bleStart();
    blog("Live: aus (Bluetooth wieder an)");
  }
}

bool liveActive() { return g_live; }
