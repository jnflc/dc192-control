#include "commands.h"
#include <stdlib.h>
#include "blog.h"
#include "config.h"
#include "link.h"
#include "midi.h"
#include "net.h"
#include "ota.h"
#include "status.h"

Str maskValue(const Str& k, const Str& v) { return k.find("pass") != Str::npos ? (v.length() ? "***" : "(leer)") : v; }

static void dumpImage(Out& out) {
  static const char* hx = "0123456789ABCDEF";
  char line[8 + IMG_PACKET * 2 + 2];
  if (!g_imgValid) { out.println("# ERR kein Abbild"); return; }
  out.println("# IMG BEGIN");
  for (uint32_t a = 0; a < IMG_SIZE; a += IMG_PACKET) {
    int k = 0;
    line[k++] = 'P'; line[k++] = ' ';
    line[k++] = hx[(a >> 12) & 15]; line[k++] = hx[(a >> 8) & 15]; line[k++] = hx[(a >> 4) & 15]; line[k++] = hx[a & 15];
    line[k++] = ' ';
    for (uint32_t j = 0; j < IMG_PACKET; j++) { line[k++] = hx[g_img[a + j] >> 4]; line[k++] = hx[g_img[a + j] & 15]; }
    line[k++] = '\r'; line[k++] = '\n';
    out.write(line, k);
    if ((a & 0x7FF) == 0) linkPoll();
  }
  out.println("# IMG END");
}

// PUT aaaa <256 hex>
static bool putPacket(const Str& s, uint32_t& a) {
  a = strtoul(sub(s, 4, 8).c_str(), nullptr, 16);
  uint8_t b[IMG_PACKET];
  if ((a & 0x7F) || a >= IMG_SIZE || parseHex(sub(s, 9), b, IMG_PACKET) != IMG_PACKET || g_txState == 1) return false;
  static uint32_t next = 0;   // the apps send the packets in order
  if (a == 0) { linkResetReceive(); next = 0; }
  if (a > next || !imgWrite(a, b, IMG_PACKET)) return false;
  next = a + IMG_PACKET;
  return next != IMG_SIZE || imgCommit();
}

// OTA BEGIN <size> | OTA W <offset hex> <hex, up to 512 byte> | OTA END | OTA ABORT
static void otaCommand(const Str& a, Out& out) {
  if (startsWith(a, "BEGIN")) {
    if (otaBegin(atol(sub(a, 5).c_str()))) out.println("# OK ota begin");
    else out.println("# ERR ota: " + otaError());
  } else if (startsWith(a, "W ")) {
    const size_t sp = a.find(' ', 2);
    const uint32_t off = strtoul(sub(a, 2, sp).c_str(), nullptr, 16);
    static uint8_t buf[512];
    const size_t n = sp == Str::npos ? 0 : parseHex(sub(a, sp + 1), buf, sizeof(buf));
    if (!otaActive()) out.println("# ERR ota: " + (otaError().length() ? otaError() : Str("kein Update aktiv")));
    else if (off != otaPos() || n == 0) out.printf("# ERR ota: Position %lX erwartet\n", (unsigned long)otaPos());
    else if (!otaWrite(buf, n)) out.println("# ERR ota: " + otaError());
    else out.printf("# OK ota %lX\n", (unsigned long)off);
  } else if (a == "END") {
    if (otaEnd()) out.println("# OK ota end");
    else out.println("# ERR ota: " + otaError());
  } else if (a == "ABORT") { otaAbort(); out.println("# OK ota abort"); }
  else out.println("# ERR ota: unbekannt");
}

void handleLine(const Str& line, Out& out) {
  const Str s = trim(line);
  if (!s.length()) return;
  if (s == "INFO" || s == "I") out.println("# INFO " + statusJson());
  else if (s == "CFG") out.println("# CFG " + cfgJson());
  else if (startsWith(s, "SET ")) {  // SET key value (value may be empty or contain spaces)
    const Str a = sub(s, 4);
    const size_t sp = a.find(' ');
    const Str k = sub(a, 0, sp), v = sp == Str::npos ? Str() : sub(a, sp + 1);
    const Str e = cfgSet(k, v);
    if (e.length()) { out.println("# ERR set " + k + ": " + e); blog("Einstellung %s abgelehnt: %s", k.c_str(), e.c_str()); }
    else { out.println("# OK set " + k); blog("Einstellung %s = %s", k.c_str(), maskValue(k, v).c_str()); }
  } else if (s == "LOG") { blogDump(out, "# L "); out.println("# LOG END"); }
  else if (s == "WIFISCAN") {
    Str err;
    const Str j = netScanJson(err);
    if (err.length()) out.println("# ERR scan: " + err);
    else out.println("# SCAN " + j);
  } else if (s == "GET") dumpImage(out);
  else if (startsWith(s, "PUT ")) {
    uint32_t a;
    if (putPacket(s, a)) out.printf("# OK %04X\n", (unsigned)a);
    else out.println("# ERR put");
  } else if (startsWith(s, "SEND")) {
    const uint32_t gap = s.length() > 5 ? atol(sub(s, 5).c_str()) : g_cfg.txGap;
    out.println(linkStartSend(gap) ? "# OK send" : "# ERR busy");
  } else if (s == "ABORT") { linkAbortSend(); out.println("# OK abort"); }
  else if (s == "RX") { linkResetReceive(); out.println("# OK rx"); }
  else if (startsWith(s, "WIFI ")) {  // WIFI ssid<TAB>password (older apps)
    const Str a = sub(s, 5);
    const size_t t = a.find('\t');
    cfgSet("ssid", sub(a, 0, t));
    cfgSet("pass", t == Str::npos ? Str() : sub(a, t + 1));
    out.println("# OK wifi");
    if (g_cfg.wifiOn) netStart();
  } else if (s == "WIFIOFF") { cfgSet("ssid", ""); cfgSet("pass", ""); out.println("# OK wifioff"); if (g_cfg.wifiOn) netStart(); }
  else if (startsWith(s, "MIDI ")) {
    uint8_t b[256];
    const size_t n = parseHex(sub(s, 5), b, sizeof(b));
    midiSend(b, n);
    out.printf("# OK midi %u\n", (unsigned)n);
  } else if (s == "LVL") {
    uint32_t dm, dp;
    linkLevels(&dm, &dp);
    out.printf("# LVL dm=%lu dp=%lu\n", (unsigned long)dm, (unsigned long)dp);
  } else if (startsWith(s, "FEED ")) {  // test: inject text as if received from the console
    linkFeed(s.c_str() + 5, s.length() - 5);
    out.println("# OK feed");
  } else if (startsWith(s, "OTA ")) otaCommand(sub(s, 4), out);
  else if (s == "R" || s == "RESTART") { out.println("# OK restart"); blog("Neustart angefordert"); scheduleRestart(); }
  else if (s == "FACTORY") { cfgFactoryReset(); out.println("# OK factory"); scheduleRestart(); }
  else out.println("# ERR unknown (INFO CFG SET LOG WIFISCAN GET PUT SEND ABORT RX MIDI LVL OTA RESTART FACTORY)");
}
