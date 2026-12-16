// Tests of the parts that do not need the chip. Run by run_host_tests.py; the chip's flash and settings store are
// imitated in memory (folder host/).
#include <esp_partition.h>
#include <esp_timer.h>
#include <stdio.h>
#include <string.h>
#include <fstream>
#include <iterator>
#include <map>
#include <vector>
#include "../main/args.h"
#include "../main/blog.h"
#include "../main/commands.h"
#include "../main/config.h"
#include "../main/image.h"
#include "../main/link.h"
#include "../main/midi.h"
#include "../main/net.h"
#include "../main/ota.h"
#include "../main/status.h"

static int g_failed = 0;
#define CHECK(x) do { const bool ok_ = (x); printf("  %s  %s\n", ok_ ? "ok  " : "FAIL", #x); if (!ok_) g_failed++; } while (0)
#define SAME(a, b) do { const Str a_ = (a), b_ = (b); const bool ok_ = a_ == b_; printf("  %s  %s\n", ok_ ? "ok  " : "FAIL", #a); \
  if (!ok_) { g_failed++; printf("        is:     %s\n        expect: %s\n", a_.c_str(), b_.c_str()); } } while (0)

// ---------- imitated chip ----------
static std::map<Str, Str> g_nvs;
static std::vector<Str> g_spaces = {""};
static int g_commits = 0;
const char* esp_err_to_name(esp_err_t) { return "error"; }
esp_err_t nvs_open(const char* s, nvs_open_mode_t, nvs_handle_t* h) { g_spaces.push_back(s); *h = (nvs_handle_t)g_spaces.size() - 1; return ESP_OK; }
void nvs_close(nvs_handle_t) {}
static Str key(nvs_handle_t h, char type, const char* k) { return g_spaces[h] + "/" + type + "/" + k; }
static bool find(const Str& k, Str& v) { auto i = g_nvs.find(k); if (i == g_nvs.end()) return false; v = i->second; return true; }
esp_err_t nvs_get_str(nvs_handle_t h, const char* k, char* out, size_t* n) {
  Str v;
  if (!find(key(h, 's', k), v)) return ESP_ERR_NVS_NOT_FOUND;
  if (out) { if (*n < v.size() + 1) return ESP_FAIL; memcpy(out, v.c_str(), v.size() + 1); }
  *n = v.size() + 1;
  return ESP_OK;
}
esp_err_t nvs_set_str(nvs_handle_t h, const char* k, const char* v) { g_nvs[key(h, 's', k)] = v; return ESP_OK; }
esp_err_t nvs_get_u8(nvs_handle_t h, const char* k, uint8_t* v) { Str s; if (!find(key(h, 'b', k), s)) return ESP_ERR_NVS_NOT_FOUND; *v = (uint8_t)std::stoi(s); return ESP_OK; }
esp_err_t nvs_set_u8(nvs_handle_t h, const char* k, uint8_t v) { g_nvs[key(h, 'b', k)] = std::to_string(v); return ESP_OK; }
esp_err_t nvs_get_i32(nvs_handle_t h, const char* k, int32_t* v) { Str s; if (!find(key(h, 'i', k), s)) return ESP_ERR_NVS_NOT_FOUND; *v = std::stoi(s); return ESP_OK; }
esp_err_t nvs_set_i32(nvs_handle_t h, const char* k, int32_t v) { g_nvs[key(h, 'i', k)] = std::to_string(v); return ESP_OK; }
esp_err_t nvs_erase_all(nvs_handle_t h) {
  for (auto i = g_nvs.begin(); i != g_nvs.end();) i = i->first.compare(0, g_spaces[h].size() + 1, g_spaces[h] + "/") == 0 ? g_nvs.erase(i) : std::next(i);
  return ESP_OK;
}
esp_err_t nvs_commit(nvs_handle_t) { g_commits++; return ESP_OK; }

static uint8_t g_flash[2 * IMG_SIZE];
static const esp_partition_t PART = {sizeof(g_flash)};
const esp_partition_t* esp_partition_find_first(int, int, const char*) { return &PART; }
esp_err_t esp_partition_mmap(const esp_partition_t*, size_t at, size_t, int, const void** out, esp_partition_mmap_handle_t*) { *out = g_flash + at; return ESP_OK; }
esp_err_t esp_partition_erase_range(const esp_partition_t*, size_t at, size_t n) { memset(g_flash + at, 0xFF, n); return ESP_OK; }
esp_err_t esp_partition_write(const esp_partition_t*, size_t at, const void* b, size_t n) {   // flash can only clear bits
  for (size_t i = 0; i < n; i++) g_flash[at + i] &= ((const uint8_t*)b)[i];
  return ESP_OK;
}
static int64_t g_now = 5000000;
int64_t esp_timer_get_time() { return g_now; }

// ---------- parts of the firmware that are not tested here ----------
volatile uint32_t g_rxLastMs = 0;
volatile int g_txState = 0;
volatile uint16_t g_txPos = 0;
static Str g_log, g_midi;
static uint32_t g_gap = 0;
static int g_restarts = 0, g_netStarts = 0;
static bool g_ota = false;
static size_t g_otaAt = 0;
static Str g_otaErr;
void blogBegin() {}
void blog(const char* f, ...) { char b[300]; va_list ap; va_start(ap, f); vsnprintf(b, sizeof(b), f, ap); va_end(ap); g_log += Str(b) + "\n"; }
void blogDump(Out& out, const char* prefix) { out.print(prefix); out.println("eine Zeile"); }
bool linkStartSend(uint32_t gap) { if (g_txState == 1 || !g_imgValid) return false; g_gap = gap; g_txState = 1; return true; }
void linkAbortSend() { g_txState = 3; }
void linkLevels(uint32_t* dm, uint32_t* dp) { *dm = 12; *dp = 3300; }
void midiSend(const uint8_t* b, size_t n) { for (size_t i = 0; i < n; i++) g_midi += fmt("%02X", b[i]); }
void netStart() { g_netStarts++; }
Str netScanJson(Str& err) { err = "WLAN der Bridge ist aus"; return ""; }
Str statusJson() { return "{}"; }
bool otaBegin(size_t n) { g_ota = n < 1000000; g_otaAt = 0; g_otaErr = g_ota ? "" : "zu gross"; return g_ota; }
static Str g_otaData;
bool otaWrite(const uint8_t* b, size_t n) { g_otaAt += n; g_otaData.append((const char*)b, n); return true; }
bool otaEnd() { if (!g_ota) g_otaErr = "kein Update aktiv"; const bool ok = g_ota; g_ota = false; return ok; }
void otaAbort(const char*) { g_ota = false; }
bool otaActive() { return g_ota; }
size_t otaPos() { return g_otaAt; }
const Str& otaError() { return g_otaErr; }
void scheduleRestart(uint32_t) { g_restarts++; }

// ---------- tests ----------
struct StrOut : Out {
  Str s;
  void write(const char* b, size_t n) override { s.append(b, n); }
};
static Str run(const Str& line) { StrOut o; handleLine(line, o); return o.s; }
static Str file(const char* name) {
  std::ifstream f(name, std::ios::binary);
  return Str(std::istreambuf_iterator<char>(f), {});
}
static Str image() { return Str((const char*)g_img, IMG_SIZE); }
static Str g_events;

static void testParser(const Str& raw, const Str& want) {
  printf("console data stream\n");
  linkSetEventHandler([](const char* ev, int a, int b) { if (strcmp(ev, "rx")) g_events += fmt("%s %d %d;", ev, a, b); });
  CHECK(!g_imgValid);
  for (size_t at = 0, step = 1; at < raw.size(); at += step, step = step % 700 + 13) linkFeed(raw.data() + at, std::min(step, raw.size() - at));
  SAME(g_events, "rxend 512 1;");
  CHECK(g_imgValid && g_rxComplete && g_rxPackets == 512);
  CHECK(image() == want);

  // noise before, between and inside of packets
  g_events = "";
  const size_t cut = raw.find("5A5A5A5A1000");
  CHECK(cut != Str::npos);
  linkResetReceive();
  const Str noisy = "xx5A5A5" + raw.substr(0, cut) + "\x01\xff 5A5" + raw.substr(cut);
  linkFeed(noisy.data(), noisy.size());
  SAME(g_events, "rxend 512 1;");
  CHECK(image() == want);

  // a missing packet: the last complete image stays
  g_events = "";
  linkResetReceive();
  Str other = raw;
  other[other.find("5A5A5A5A0100") + 12] = 'x';
  linkFeed(other.data(), other.size());
  SAME(g_events, "rxend 511 0;");
  CHECK(!g_rxComplete && g_imgValid && image() == want);

  // the next transfer starts without a command and replaces the unfinished one
  g_events = "";
  linkFeed(raw.data(), raw.size());
  linkFeed(raw.data(), raw.size());
  CHECK(g_rxComplete && image() == want);
}

static void testCommands(const Str& want) {
  printf("command line\n");
  SAME(run("INFO"), "# INFO {}\r\n");
  SAME(run("  i"), "# ERR unknown (INFO CFG SET LOG WIFISCAN GET PUT SEND ABORT RX MIDI LVL OTA RESTART FACTORY)\r\n");
  SAME(run("  \r"), "");
  SAME(run("LOG"), "# L eine Zeile\r\n# LOG END\r\n");
  SAME(run("WIFISCAN"), "# ERR scan: WLAN der Bridge ist aus\r\n");
  SAME(run("MIDI 90 40 7f"), "# OK midi 3\n");
  SAME(g_midi, "90407F");
  SAME(run("LVL"), "# LVL dm=12 dp=3300\n");
  SAME(run("RX"), "# OK rx\r\n");
  SAME(run("FEED 5A5A"), "# OK feed\r\n");

  const Str get = run("GET");
  Str expect = "# IMG BEGIN\r\n";
  for (uint32_t a = 0; a < IMG_SIZE; a += 128) {
    expect += fmt("P %04X ", (unsigned)a);
    for (int i = 0; i < 128; i++) expect += fmt("%02X", (uint8_t)want[a + i]);
    expect += "\r\n";
  }
  CHECK(get == expect + "# IMG END\r\n");

  bool ok = true;
  for (uint32_t a = 0; a < IMG_SIZE; a += 128) {
    Str hex;
    for (int i = 0; i < 128; i++) hex += fmt("%02x", (uint8_t)~want[a + i]);
    ok = ok && run(fmt("PUT %04X ", (unsigned)a) + hex) == fmt("# OK %04X\n", (unsigned)a);
    if (a == 0x8000) ok = ok && image() == want && run(fmt("PUT %04X ", (unsigned)a) + hex) == "# OK 8000\n";   // repeated
  }
  CHECK(ok);
  ok = true;
  for (uint32_t i = 0; i < IMG_SIZE; i++) ok = ok && g_img[i] == (uint8_t)~want[i];
  CHECK(ok);
  SAME(run("PUT 0080 " + Str(256, '0')), "# OK 0080\n");
  SAME(run("PUT 0200 " + Str(256, '0')), "# ERR put\r\n");    // not in order
  SAME(run("PUT 0001 " + Str(256, '0')), "# ERR put\r\n");
  SAME(run("PUT 0000 00"), "# ERR put\r\n");

  SAME(run("SEND"), "# OK send\r\n");
  CHECK(g_gap == (uint32_t)g_cfg.txGap);
  SAME(run("SEND 7"), "# ERR busy\r\n");
  SAME(run("PUT 0000 " + Str(256, '0')), "# ERR put\r\n");
  SAME(run("ABORT"), "# OK abort\r\n");
  SAME(run("SEND 7"), "# OK send\r\n");
  CHECK(g_gap == 7);
  g_txState = 0;

  SAME(run("OTA W 0 E9"), "# ERR ota: kein Update aktiv\r\n");
  SAME(run("OTA BEGIN 2000000"), "# ERR ota: zu gross\r\n");
  SAME(run("OTA BEGIN 1000"), "# OK ota begin\r\n");
  SAME(run("OTA W 0 E901"), "# OK ota 0\n");
  SAME(run("OTA W 0 E901"), "# ERR ota: Position 2 erwartet\n");
  SAME(run("OTA W 2 " + Str(1024, 'A')), "# OK ota 2\n");
  SAME(run("OTA W 202"), "# ERR ota: Position 202 erwartet\n");
  SAME(run("OTA END"), "# OK ota end\r\n");
  SAME(run("OTA END"), "# ERR ota: kein Update aktiv\r\n");
  SAME(run("OTA ABORT"), "# OK ota abort\r\n");
  SAME(run("OTA X"), "# ERR ota: unbekannt\r\n");
  SAME(run("RESTART"), "# OK restart\r\n");
  CHECK(g_restarts == 1);
}

static void testSession(const Str& want) {
  printf("binary blocks\n");
  Session se;
  StrOut o;
  auto feed = [&](const Str& d, size_t step) { for (size_t i = 0; i < d.size(); i += step) se.feed(d.substr(i, step), o); };
  auto said = [&] { Str s = o.s; o.s.clear(); return s; };
  feed("BIN\r\nINFO\n", 3);
  SAME(said(), "# OK bin 2048\n# INFO {}\r\n");

  Str all, acks;
  for (uint32_t a = 0; a < IMG_SIZE; a += 2048) {
    all += fmt("PUTB %X 2048\n", (unsigned)a) + want.substr(a, 2048);
    acks += fmt("# OK %04X\n", (unsigned)a);
  }
  feed(all, 509);                       // in pieces as over Bluetooth
  SAME(said(), acks);
  CHECK(image() == want);
  feed("GETB\nINFO\n", 100);
  CHECK(said() == "# IMGB 65536\n" + want + "# IMG END\r\n# INFO {}\r\n");

  feed("PUTB 1000 2048\n" + Str(2048, '\n') + "INFO\n", 700);   // not in order; the block is not taken for commands
  SAME(said(), "# ERR put\r\n# INFO {}\r\n");
  feed("PUTB 0 0\nPUTB 0 2049\nPUTB 0\n", 100);
  SAME(said(), "# ERR bin: Laenge\r\n# ERR bin: Laenge\r\n# ERR bin: Laenge\r\n");

  const Str fw = want.substr(5000, 3000);
  feed("OTA BEGIN 3000\nOTAB 0 2048\n" + fw.substr(0, 2048) + "OTAB 800 952\n" + fw.substr(2048) + "OTA END\n", 333);
  SAME(said(), "# OK ota begin\r\n# OK ota 0\n# OK ota 800\n# OK ota end\r\n");
  CHECK(g_otaData.size() >= 3000 && g_otaData.substr(g_otaData.size() - 3000) == fw);
  feed("OTAB 0 1\nx", 100);
  SAME(said(), "# ERR ota: kein Update aktiv\r\n");

  feed("PUTB 0 2048\nabc", 100);       // the rest never comes
  se.feed("", o);
  SAME(said(), "");
  g_now += 6000000;
  se.feed("", o);
  SAME(said(), "# ERR bin: unvollstaendig\r\n");
  feed("INFO\n", 100);
  SAME(said(), "# INFO {}\r\n");
  feed("PUTB 0 10\nab", 100);
  se.reset();
  feed("INFO\n", 100);
  SAME(said(), "# INFO {}\r\n");
}

static void testConfig() {
  printf("settings\n");
  SAME(cfgJson(), "{\"board\":\"ESP32-C3\",\"host\":\"dc192\",\"ble_name\":\"DC192-Bridge\",\"wifi\":1,\"ble\":1,\"ssid\":\"\",\"pass_set\":false,\"ap\":1,"
       "\"ap_ssid\":\"DC192-Bridge\",\"ap_pass_set\":true,\"tx_gap\":0,\"baud\":37500,\"midi_pin\":0,\"midi_pin_default\":0}");
  SAME(run("SET ssid Mein Netz 5"), "# OK set ssid\r\n");
  SAME(run("SET pass geheim 12"), "# OK set pass\r\n");
  CHECK(g_log.find("geheim") == Str::npos && g_log.find("pass = ***") != Str::npos);
  SAME(run("SET ble_name Br\"1"), "# OK set ble_name\r\n");
  SAME(run("SET tx_gap 20"), "# OK set tx_gap\r\n");
  SAME(run("SET ble aus"), "# OK set ble\r\n");
  SAME(run("SET wifi 0"), "# ERR set wifi: WLAN und Bluetooth koennen nicht beide aus sein\r\n");
  SAME(run("SET ap nein"), "# OK set ap\r\n");
  SAME(run("SET host a b"), "# ERR set host: Hostname: 1-31 Zeichen, nur Buchstaben, Ziffern und Bindestrich\r\n");
  SAME(run("SET ap_pass kurz"), "# ERR set ap_pass: Access-Point-Passwort: leer (offen) oder 8-63 Zeichen\r\n");
  SAME(run("SET ap_pass"), "# OK set ap_pass\r\n");
  SAME(run("SET baud 37501x"), "# ERR set baud: Baudrate: 1200-250000\r\n");
  SAME(run("SET midi_pin 18"), "# ERR set midi_pin: Dieser GPIO ist als MIDI-Ausgang nicht erlaubt\r\n");
  SAME(run("SET foo 1"), "# ERR set foo: Unbekannte Einstellung: foo\r\n");
  const Str now = cfgJson();
  g_cfg = BridgeConfig();
  cfgLoad();
  SAME(cfgJson(), now);
  // names and types in the settings store as in every firmware before
  CHECK(g_nvs["dc192/s/ssid"] == "Mein Netz 5" && g_nvs["dc192/s/pass"] == "geheim 12" && g_nvs["dc192/i/tx_gap"] == "20" && g_nvs["dc192/b/ble"] == "0");
  CHECK(g_nvs.count("image/b/slot") == 1);
  SAME(run("WIFI Anderes Netz\tpw mit leer"), "# OK wifi\r\n");
  CHECK(g_cfg.ssid == "Anderes Netz" && g_cfg.pass == "pw mit leer" && g_netStarts == 1);
  SAME(run("WIFIOFF"), "# OK wifioff\r\n");
  CHECK(g_cfg.ssid.empty() && g_cfg.pass.empty());
  SAME(run("FACTORY"), "# OK factory\r\n");
  cfgLoad();
  CHECK(g_cfg.host == "dc192" && g_cfg.txGap == 0 && g_cfg.bleOn && g_cfg.apPass == "dc192bridge");
  CHECK(g_nvs.count("image/b/slot") == 1);   // the console image is not a setting
}

static void testImage() {
  printf("image in the flash\n");
  const Str before = image();
  uint8_t b[128] = {1, 2, 3};
  imgNew();
  CHECK(imgWrite(0, b, 128) && image() == before);
  CHECK(imgWrite(0, b, 128));          // the same again
  b[0] = 9;
  CHECK(!imgWrite(0, b, 128));         // other data on top
  CHECK(!imgWrite(IMG_SIZE - 64, b, 128));
  {
    ImgView v;                         // an app still reads the old image while two new ones arrive
    const Str old((const char*)v.data, IMG_SIZE);
    auto put = [](uint8_t x) { uint8_t p[128]; memset(p, x, 128); imgNew(); bool ok = true; for (uint32_t a = 0; a < IMG_SIZE; a += 128) ok = imgWrite(a, p, 128) && ok; return ok && imgCommit(); };
    CHECK(put(7) && Str((const char*)v.data, IMG_SIZE) == old);
    imgIdle();
    CHECK(!put(8) && Str((const char*)v.data, IMG_SIZE) == old && g_img[5] == 7);
  }
  CHECK(image() == Str(IMG_SIZE, 7));
  imgNew();
  CHECK(imgWrite(0, b, 128));
  imgBegin();                          // restart in the middle of a transfer
  CHECK(g_imgValid && image() == Str(IMG_SIZE, 7));
}

static void testArgs() {
  printf("HTTP parameters\n");
  Args q;
  q.parse("gap=5&hex=90%2040+7F&leer=&x", "", false);
  CHECK(q.v.size() == 3 && q.get("gap") == "5" && q.get("hex") == "90 40 7F" && q.has("leer") && !q.has("x") && !q.has("plain"));
  q.parse("a=1", "a=2&name=B%C3%BChne%26Co&pass=%2B%", true);
  CHECK(q.v.size() == 4 && q.get("a") == "1" && q.get("name") == "B\xC3\xBChne&Co" && q.get("pass") == "+%");
  q.parse("", "90 40 7F=&", false);
  CHECK(q.v.size() == 1 && q.get("plain") == "90 40 7F=&");
}

int main(int argc, char** argv) {
  if (argc < 3) return 2;
  const Str raw = file(argv[1]), want = file(argv[2]);
  memset(g_flash, 0x55, sizeof(g_flash));   // as after the first installation: anything may be there
  cfgLoad();
  imgBegin();
  CHECK(want.size() == IMG_SIZE && raw.size() > IMG_SIZE * 2);
  testParser(raw, want);
  testCommands(want);
  testSession(want);
  testConfig();
  testImage();
  testArgs();
  printf(g_failed ? "%d failed\n" : "all passed\n", g_failed);
  return g_failed ? 1 : 0;
}
