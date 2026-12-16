#include "ble.h"
#include <sdkconfig.h>

BleOut g_bleOut;

#if CONFIG_DC192_EMULATOR   // no Bluetooth in QEMU
void bleBegin(const Str&, BleMidiFn) {}
void bleEnd() {}
void bleStart() {}
bool bleConnected() { return false; }
uint32_t bleClient() { return 0; }
bool bleRead(Str&) { return false; }
void BleOut::write(const char*, size_t) {}
void BleOut::flush() {}
#else

#include <esp_bt.h>
#include <esp_err.h>
#include <esp_task_wdt.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <host/ble_hs.h>
#include <host/util/util.h>
#include <nimble/nimble_port.h>
#include <nimble/nimble_port_freertos.h>
#include <services/gap/ble_svc_gap.h>
#include <services/gatt/ble_svc_gatt.h>
#include <string.h>
#include "blog.h"

// UUIDs are stored with the last byte first.
static const ble_uuid128_t SVC_UUID = BLE_UUID128_INIT(0x00, 0x20, 0x19, 0x2c, 0x1d, 0x3f, 0x2b, 0x9c, 0x6a, 0x4f, 0x8e, 0x8b, 0x01, 0x00, 0x1c, 0x0d);
static const ble_uuid128_t RX_UUID = BLE_UUID128_INIT(0x00, 0x20, 0x19, 0x2c, 0x1d, 0x3f, 0x2b, 0x9c, 0x6a, 0x4f, 0x8e, 0x8b, 0x02, 0x00, 0x1c, 0x0d);
static const ble_uuid128_t TX_UUID = BLE_UUID128_INIT(0x00, 0x20, 0x19, 0x2c, 0x1d, 0x3f, 0x2b, 0x9c, 0x6a, 0x4f, 0x8e, 0x8b, 0x03, 0x00, 0x1c, 0x0d);
static const ble_uuid128_t MIDI_SVC_UUID = BLE_UUID128_INIT(0x00, 0xc7, 0xc4, 0x4e, 0xe3, 0x6c, 0x51, 0xa7, 0x33, 0x4b, 0xe8, 0xed, 0x5a, 0x0e, 0xb8, 0x03);
static const ble_uuid128_t MIDI_CHR_UUID = BLE_UUID128_INIT(0xf3, 0x6b, 0x10, 0x9d, 0x66, 0xf2, 0xa9, 0xa1, 0x12, 0x41, 0x68, 0x38, 0xdb, 0xe5, 0x72, 0x77);

static Str g_name;
static BleMidiFn g_midi = nullptr;
static bool g_on = false;
static volatile bool g_conn = false;
static volatile uint32_t g_clients = 0;     // connections since the start
static volatile uint16_t g_connHandle = BLE_HS_CONN_HANDLE_NONE;
static volatile uint16_t g_mtu = 23;
static uint16_t g_txHandle = 0;
static uint8_t g_ownAddr = 0;

static SemaphoreHandle_t g_mtx = nullptr;   // guards g_in
static SemaphoreHandle_t g_synced = nullptr;
static Str g_in;                            // received, not yet fetched by the main loop
static const size_t IN_MAX = 16384;         // the apps have at most 8 KB on the way
static uint8_t g_outBuf[512];
static size_t g_outN = 0;

// BLE-MIDI packet: header, then [timestamp] status data... ; timestamps have bit 7 set.
static void midiPacket(const uint8_t* d, size_t n) {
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

static int onAccess(uint16_t, uint16_t, ble_gatt_access_ctxt* ctxt, void* arg) {
  if (ctxt->op == BLE_GATT_ACCESS_OP_READ_CHR) return 0;   // BLE-MIDI: reading gives an empty value
  if (ctxt->op != BLE_GATT_ACCESS_OP_WRITE_CHR) return BLE_ATT_ERR_UNLIKELY;
  static uint8_t b[BLE_ATT_ATTR_MAX_LEN];                  // only used by the Bluetooth task
  uint16_t n = 0;
  if (ble_hs_mbuf_to_flat(ctxt->om, b, sizeof(b), &n) != 0) return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;
  if (arg) { midiPacket(b, n); return 0; }
  xSemaphoreTake(g_mtx, portMAX_DELAY);
  if (g_in.length() + n <= IN_MAX) g_in.append((const char*)b, n);
  xSemaphoreGive(g_mtx);
  mainWake();
  return 0;
}

static ble_gatt_chr_def chr(const ble_uuid128_t& u, uint16_t flags, uint16_t* handle, void* arg) {
  ble_gatt_chr_def c = {};
  c.uuid = &u.u;
  c.access_cb = onAccess;
  c.arg = arg;
  c.flags = flags;
  c.val_handle = handle;
  return c;
}
static ble_gatt_svc_def svc(const ble_uuid128_t& u, const ble_gatt_chr_def* c) {
  ble_gatt_svc_def s = {};
  s.type = BLE_GATT_SVC_TYPE_PRIMARY;
  s.uuid = &u.u;
  s.characteristics = c;
  return s;
}
static const ble_gatt_chr_def CMD_CHRS[] = {
  chr(RX_UUID, BLE_GATT_CHR_F_WRITE | BLE_GATT_CHR_F_WRITE_NO_RSP, nullptr, nullptr), chr(TX_UUID, BLE_GATT_CHR_F_NOTIFY, &g_txHandle, nullptr), {}};
static const ble_gatt_chr_def MIDI_CHRS[] = {
  chr(MIDI_CHR_UUID, BLE_GATT_CHR_F_READ | BLE_GATT_CHR_F_WRITE_NO_RSP | BLE_GATT_CHR_F_NOTIFY, nullptr, &g_midi), {}};
static const ble_gatt_svc_def SVCS[] = {svc(SVC_UUID, CMD_CHRS), svc(MIDI_SVC_UUID, MIDI_CHRS), {}};

static int onGap(ble_gap_event* ev, void*);

static void advertise() {
  // 31-byte limits: advertising data = flags + BLE-MIDI service (so MIDI apps find us) + manufacturer
  // data FFFF "DC" (so our apps find us); scan response = the full name (up to 29 characters).
  static const uint8_t mfg[] = {0xFF, 0xFF, 'D', 'C'};
  ble_hs_adv_fields ad = {};
  ad.flags = BLE_HS_ADV_F_DISC_GEN | BLE_HS_ADV_F_BREDR_UNSUP;
  ad.uuids128 = &MIDI_SVC_UUID;
  ad.num_uuids128 = 1;
  ad.uuids128_is_complete = 1;
  ad.mfg_data = mfg;
  ad.mfg_data_len = sizeof(mfg);
  ble_hs_adv_fields sr = {};
  sr.name = (const uint8_t*)g_name.data();
  sr.name_len = g_name.size() < 29 ? g_name.size() : 29;
  sr.name_is_complete = 1;
  ble_gap_adv_params p = {};
  p.conn_mode = BLE_GAP_CONN_MODE_UND;
  p.disc_mode = BLE_GAP_DISC_MODE_GEN;
  int rc = ble_gap_adv_set_fields(&ad);
  if (!rc) rc = ble_gap_adv_rsp_set_fields(&sr);
  if (!rc) rc = ble_gap_adv_start(g_ownAddr, nullptr, BLE_HS_FOREVER, &p, onGap, nullptr);
  if (rc && rc != BLE_HS_EALREADY) blog("Bluetooth: nicht sichtbar (Fehler %d)", rc);
}

static int onGap(ble_gap_event* ev, void*) {
  switch (ev->type) {
    case BLE_GAP_EVENT_CONNECT:
      if (ev->connect.status != 0) { if (g_on) advertise(); break; }
      g_connHandle = ev->connect.conn_handle;
      g_mtu = 23;
      g_clients = g_clients + 1;
      g_conn = true;
      mainWake();
      {
        ble_gap_upd_params p = {};
        p.itvl_min = 6; p.itvl_max = 12;          // 7.5-15 ms interval for throughput
        p.latency = 0; p.supervision_timeout = 300;
        ble_gap_update_params(g_connHandle, &p);
      }
      break;
    case BLE_GAP_EVENT_DISCONNECT:
      g_conn = false;
      g_connHandle = BLE_HS_CONN_HANDLE_NONE;
      xSemaphoreTake(g_mtx, portMAX_DELAY);
      g_in.clear();
      xSemaphoreGive(g_mtx);
      mainWake();
      if (g_on) advertise();
      break;
    case BLE_GAP_EVENT_ADV_COMPLETE: if (g_on && !g_conn) advertise(); break;
    case BLE_GAP_EVENT_MTU: g_mtu = ev->mtu.value; break;
    default: break;
  }
  return 0;
}

static void onSync() {
  ble_hs_util_ensure_addr(0);
  ble_hs_id_infer_auto(0, &g_ownAddr);
  advertise();
  xSemaphoreGive(g_synced);
}

static void hostTask(void*) {
  nimble_port_run();                // returns after nimble_port_stop()
  nimble_port_freertos_deinit();
}

void bleBegin(const Str& name, BleMidiFn midi) {
  g_midi = midi;
  g_name = name;
  g_mtx = xSemaphoreCreateMutex();
  g_synced = xSemaphoreCreateBinary();
  bleStart();
}

void bleStart() {
  if (g_on) return;
  const esp_err_t e = nimble_port_init();
  if (e != ESP_OK) { blog("Bluetooth: Start fehlgeschlagen (%s)", esp_err_to_name(e)); return; }
  esp_ble_tx_power_set(ESP_BLE_PWR_TYPE_ADV, ESP_PWR_LVL_P12);
  esp_ble_tx_power_set(ESP_BLE_PWR_TYPE_DEFAULT, ESP_PWR_LVL_P12);
  ble_hs_cfg.sync_cb = onSync;
  ble_hs_cfg.sm_io_cap = BLE_HS_IO_NO_INPUT_OUTPUT;
  ble_hs_cfg.sm_bonding = 0;
  ble_hs_cfg.sm_mitm = 0;
  ble_hs_cfg.sm_sc = 0;
  ble_hs_cfg.sm_our_key_dist = BLE_SM_PAIR_KEY_DIST_ENC;
  ble_hs_cfg.sm_their_key_dist = BLE_SM_PAIR_KEY_DIST_ENC;
  ble_att_set_preferred_mtu(517);
  ble_svc_gap_init();
  ble_svc_gatt_init();
  int rc = ble_gatts_count_cfg(SVCS);
  if (!rc) rc = ble_gatts_add_svcs(SVCS);
  if (!rc) rc = ble_svc_gap_device_name_set(g_name.c_str());
  if (rc) blog("Bluetooth: Dienste fehlerhaft (Fehler %d)", rc);
  g_on = true;
  nimble_port_freertos_init(hostTask);
  if (xSemaphoreTake(g_synced, pdMS_TO_TICKS(3000)) != pdTRUE) blog("Bluetooth: Funkteil antwortet nicht");
}

void bleEnd() {
  if (!g_on) return;
  g_on = false;
  const int rc = nimble_port_stop();      // ends connections and advertising
  const esp_err_t e = rc ? ESP_FAIL : nimble_port_deinit();
  if (e != ESP_OK) blog("Bluetooth: Anhalten fehlgeschlagen (%d, %s)", rc, esp_err_to_name(e));
  g_conn = false;
  g_connHandle = BLE_HS_CONN_HANDLE_NONE;
  g_outN = 0;
}

bool bleConnected() { return g_conn; }
uint32_t bleClient() { return g_conn ? g_clients : 0; }

bool bleRead(Str& data) {
  data.clear();
  if (!g_mtx) return false;
  xSemaphoreTake(g_mtx, portMAX_DELAY);
  data.swap(g_in);
  xSemaphoreGive(g_mtx);
  return !data.empty();
}

static bool sendChunk(const uint8_t* d, size_t n) {
  esp_task_wdt_reset();   // a whole image can take longer than the watchdog allows
  for (int tries = 0; tries < 400 && g_conn; tries++) {
    os_mbuf* om = ble_hs_mbuf_from_flat(d, n);
    if (om && ble_gatts_notify_custom(g_connHandle, g_txHandle, om) == 0) return true;   // takes the buffer in any case
    delayMs(5);  // buffers full: wait for the next connection events
  }
  return false;
}

static size_t chunkSize() {
  const size_t c = g_mtu > 3 ? g_mtu - 3 : 20;
  return c < sizeof(g_outBuf) ? c : sizeof(g_outBuf);
}

void BleOut::write(const char* b, size_t n) {
  const size_t chunk = chunkSize();
  while (n && !lost) {
    if (g_outN >= chunk) { lost = !sendChunk(g_outBuf, g_outN); g_outN = 0; continue; }
    const size_t k = n < chunk - g_outN ? n : chunk - g_outN;
    memcpy(g_outBuf + g_outN, b, k);
    g_outN += k; b += k; n -= k;
  }
}

void BleOut::flush() {
  if (g_outN && !lost) sendChunk(g_outBuf, g_outN);
  g_outN = 0;
  lost = false;
}
#endif
