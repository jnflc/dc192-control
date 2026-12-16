// Receiver for the console's data stream, independent of the hardware (tested on the PC, see test/).
//
// Stream format (both directions):
//   for addr 0x0000..0xFF80 step 0x80:  "5A5A5A5A" + "%04X" addr + 128 bytes as uppercase hex + "NNNNNNNNNN"
//   trailer: "5A5A5A5A" "A5A5A5A5" "END"
#include <string.h>
#include "link.h"
#include "util.h"

static uint8_t g_have[IMG_PACKETS / 8];   // which packets were received since the last reset
volatile uint16_t g_rxPackets = 0;
volatile bool g_rxComplete = false;
static bool g_rxDone = false;             // the last transfer was complete, the next packet starts a new one
static LinkEventFn g_evt = nullptr;

void linkSetEventHandler(LinkEventFn fn) { g_evt = fn; }
void linkEmit(const char* ev, int a, int b) { if (g_evt) g_evt(ev, a, b); }

void linkResetReceive() {
  ImgLock l;
  imgNew();
  g_rxDone = false;
  memset(g_have, 0, sizeof(g_have));
  g_rxPackets = 0;
  g_rxComplete = false;
}

// ---------- receive parser ----------
static char g_pk[300];
static int g_pkN = 0;
static const char HDR[] = "5A5A5A5A";

static void handlePacket() {
  int a0 = hexv(g_pk[8]), a1 = hexv(g_pk[9]), a2 = hexv(g_pk[10]), a3 = hexv(g_pk[11]);
  if ((a0 | a1 | a2 | a3) < 0) return;
  uint32_t addr = (a0 << 12) | (a1 << 8) | (a2 << 4) | a3;
  if (addr & 0x7F) return;
  uint8_t buf[IMG_PACKET];
  for (int i = 0; i < (int)IMG_PACKET; i++) {
    int h = hexv(g_pk[12 + i * 2]), l = hexv(g_pk[13 + i * 2]);
    if ((h | l) < 0) return;
    buf[i] = (h << 4) | l;
  }
  if (g_rxDone) { g_rxDone = false; memset(g_have, 0, sizeof(g_have)); g_rxPackets = 0; g_rxComplete = false; }
  if (!imgWrite(addr, buf, IMG_PACKET)) {
    // Other data than in an unfinished transfer before: start over. Erasing costs some packets, so the user must repeat it.
    linkResetReceive();
    if (!imgWrite(addr, buf, IMG_PACKET)) return;
  }
  int idx = addr / IMG_PACKET;
  if (!(g_have[idx >> 3] & (1 << (idx & 7)))) { g_have[idx >> 3] |= 1 << (idx & 7); g_rxPackets = g_rxPackets + 1; }
  if ((g_rxPackets & 31) == 0 || idx == (int)IMG_PACKETS - 1) linkEmit("rx", g_rxPackets, idx);
}

static void feed(char c) {
  if (g_pkN < (int)sizeof(g_pk)) g_pk[g_pkN++] = c;
  // keep the buffer aligned on the header
  if (g_pkN <= 8) {
    if (c != HDR[g_pkN - 1]) {
      // restart: the current char may begin a new header
      g_pkN = 0;
      if (c == HDR[0]) g_pk[g_pkN++] = c;
    }
    return;
  }
  if (g_pkN == 16 && memcmp(g_pk + 8, "A5A5A5A5", 8) == 0) {
    if (!g_rxDone) { g_rxDone = g_rxPackets == IMG_PACKETS && imgCommit(); g_rxComplete = g_rxDone; }
    linkEmit("rxend", g_rxPackets, g_rxComplete);
    g_pkN = 0;
    return;
  }
  if (g_pkN == 12 + IMG_PACKET * 2) { handlePacket(); g_pkN = 0; }
}

void linkFeed(const char* s, size_t n) { ImgLock l; for (size_t i = 0; i < n; i++) feed(s[i]); }
