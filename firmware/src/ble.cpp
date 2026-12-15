#include "ble.h"
#include <NimBLEDevice.h>

static const char* SVC_UUID = "0d1c0001-8b8e-4f6a-9c2b-3f1d2c192000";
static const char* RX_UUID = "0d1c0002-8b8e-4f6a-9c2b-3f1d2c192000";
static const char* TX_UUID = "0d1c0003-8b8e-4f6a-9c2b-3f1d2c192000";
static const char* MIDI_SVC_UUID = "03b80e5a-ede8-4b33-a751-6ce34ec4c700";
static const char* MIDI_CHR_UUID = "7772e5db-3868-4112-a1a9-f2669d106bf3";

BleOut g_bleOut;
static NimBLECharacteristic* g_tx = nullptr;
static volatile bool g_conn = false;
static volatile uint16_t g_connHandle = 0xFFFF;
static volatile uint16_t g_mtu = 23;
static volatile uint16_t g_interval = 0;
static BleMidiFn g_midi = nullptr;
static String g_name;

static portMUX_TYPE g_mux = portMUX_INITIALIZER_UNLOCKED;
static String g_in;            // received command text, guarded by g_mux
static uint8_t g_outBuf[512];
static size_t g_outN = 0;

class ServerCb : public NimBLEServerCallbacks {
  void onConnect(NimBLEServer* s, NimBLEConnInfo& ci) override {
    g_connHandle = ci.getConnHandle();
    g_mtu = 23;
    g_interval = ci.getConnInterval();
    g_conn = true;
    s->updateConnParams(ci.getConnHandle(), 6, 12, 0, 300);  // 7.5-15 ms interval for throughput
  }
  void onDisconnect(NimBLEServer*, NimBLEConnInfo&, int) override {
    g_conn = false;
    g_interval = 0;
    g_connHandle = 0xFFFF;
    portENTER_CRITICAL(&g_mux); g_in = ""; portEXIT_CRITICAL(&g_mux);
    NimBLEDevice::startAdvertising();
  }
  void onMTUChange(uint16_t mtu, NimBLEConnInfo&) override { g_mtu = mtu; }
  void onConnParamsUpdate(NimBLEConnInfo& ci) override { g_interval = ci.getConnInterval(); }
};

class RxCb : public NimBLECharacteristicCallbacks {
  void onWrite(NimBLECharacteristic* c, NimBLEConnInfo&) override {
    NimBLEAttValue v = c->getValue();
    portENTER_CRITICAL(&g_mux);
    if (g_in.length() < 8192) g_in.concat((const char*)v.data(), v.length());
    portEXIT_CRITICAL(&g_mux);
  }
};

// BLE-MIDI packet: header, then [timestamp] status data... ; timestamps have bit 7 set.
class MidiCb : public NimBLECharacteristicCallbacks {
  void onWrite(NimBLECharacteristic* c, NimBLEConnInfo&) override {
    NimBLEAttValue v = c->getValue();
    const uint8_t* d = v.data();
    size_t n = v.length();
    if (n < 2 || !g_midi) return;
    uint8_t out[64];
    size_t k = 0;
    size_t i = 1;  // skip header
    while (i < n) {
      if (d[i] & 0x80) {
        i++;  // timestamp low byte
        if (i < n && (d[i] & 0x80)) out[k++] = d[i++];  // status byte (else running status)
      }
      while (i < n && !(d[i] & 0x80) && k < sizeof(out)) out[k++] = d[i++];
      if (k >= sizeof(out) - 4) { g_midi(out, k); k = 0; }
    }
    if (k) g_midi(out, k);
  }
};

void bleBegin(const String& name, BleMidiFn midi) {
  g_midi = midi;
  g_name = name;
  bleStart();
}

void bleEnd() {
  g_tx = nullptr;
  g_conn = false;
  g_interval = 0;
  g_outN = 0;
  NimBLEDevice::deinit(true);
}

void bleStart() {
  const String& name = g_name;
  NimBLEDevice::init(name.c_str());
  NimBLEDevice::setMTU(517);
  NimBLEDevice::setPower(ESP_PWR_LVL_P9);
  NimBLEServer* srv = NimBLEDevice::createServer();
  srv->setCallbacks(new ServerCb());

  NimBLEService* svc = srv->createService(SVC_UUID);
  NimBLECharacteristic* rx = svc->createCharacteristic(RX_UUID, NIMBLE_PROPERTY::WRITE | NIMBLE_PROPERTY::WRITE_NR);
  rx->setCallbacks(new RxCb());
  g_tx = svc->createCharacteristic(TX_UUID, NIMBLE_PROPERTY::NOTIFY);
  svc->start();

  NimBLEService* ms = srv->createService(MIDI_SVC_UUID);
  NimBLECharacteristic* mc = ms->createCharacteristic(MIDI_CHR_UUID,
      NIMBLE_PROPERTY::READ | NIMBLE_PROPERTY::WRITE_NR | NIMBLE_PROPERTY::NOTIFY);
  mc->setCallbacks(new MidiCb());
  ms->start();

  // 31-byte limits: advertising data = flags + BLE-MIDI service (so MIDI apps find us) + manufacturer
  // data FFFF "DC" (so our apps find us); scan response = the full name (up to 29 characters).
  NimBLEAdvertising* adv = NimBLEDevice::getAdvertising();
  NimBLEAdvertisementData ad;
  ad.setFlags(BLE_HS_ADV_F_DISC_GEN | BLE_HS_ADV_F_BREDR_UNSUP);
  ad.addServiceUUID(NimBLEUUID(MIDI_SVC_UUID));
  const uint8_t mfg[] = {0xFF, 0xFF, 'D', 'C'};
  ad.setManufacturerData(mfg, sizeof(mfg));
  adv->setAdvertisementData(ad);
  NimBLEAdvertisementData sr;
  sr.setName(name.substring(0, 29).c_str());
  adv->setScanResponseData(sr);
  adv->start();
}

bool bleConnected() { return g_conn; }
uint16_t bleInterval() { return g_interval; }
void bleRequestInterval(uint16_t units) {
  if (g_conn) NimBLEDevice::getServer()->updateConnParams(g_connHandle, units, units, 0, 300);
}

bool bleReadLine(String& line) {
  bool ok = false;
  portENTER_CRITICAL(&g_mux);
  int nl = g_in.indexOf('\n');
  if (nl >= 0) {
    line = g_in.substring(0, nl);
    g_in.remove(0, nl + 1);
    ok = true;
  }
  portEXIT_CRITICAL(&g_mux);
  if (ok && line.endsWith("\r")) line.remove(line.length() - 1);
  return ok;
}

static void sendChunk(const uint8_t* d, size_t n) {
  for (int tries = 0; tries < 400 && g_conn; tries++) {
    if (g_tx->notify(d, n, g_connHandle)) return;
    delay(5);  // controller buffers full: wait for the next connection events
  }
}

void BleOut::flush() {
  if (!g_outN) return;
  if (g_conn && g_tx) {
    size_t chunk = g_mtu > 3 ? g_mtu - 3 : 20;
    if (chunk > sizeof(g_outBuf)) chunk = sizeof(g_outBuf);
    for (size_t o = 0; o < g_outN; o += chunk) sendChunk(g_outBuf + o, min(chunk, g_outN - o));
  }
  g_outN = 0;
}

size_t BleOut::write(uint8_t c) {
  g_outBuf[g_outN++] = c;
  size_t chunk = g_mtu > 3 ? g_mtu - 3 : 20;
  if (g_outN >= sizeof(g_outBuf) || g_outN >= chunk || c == '\n') flush();
  return 1;
}

size_t BleOut::write(const uint8_t* b, size_t n) {
  for (size_t i = 0; i < n; i++) write(b[i]);
  return n;
}
