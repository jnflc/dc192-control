#include "ota.h"
#include <esp_ota_ops.h>
#include <esp_partition.h>
#include <esp_task_wdt.h>
#include <stdlib.h>
#include <string.h>
#include "blog.h"
#include "link.h"

// Writes sector by sector and erases only 64 KB ahead: erasing the whole slot first would take several seconds, in which
// the sender gives up. The first bytes are written last, so an unfinished update can never be started.
static const size_t SECTOR = 4096, BLOCK = 65536, HEAD = 16;
static const esp_partition_t* g_part = nullptr;
static uint8_t* g_buf = nullptr;
static size_t g_bufN = 0, g_done = 0, g_size = 0;   // bytes in g_buf, bytes in flash, announced size
static uint8_t g_head[HEAD];
static const char* g_err = "No Error";

static bool g_active = false;
static size_t g_pos = 0;
static Str g_error;
static uint32_t g_restartAt = 0;

static void release() { free(g_buf); g_buf = nullptr; g_bufN = 0; }
static bool fail(const char* e) { g_err = e; release(); return false; }

static bool partBegin(size_t size) {
  release();
  g_err = "No Error";
  g_done = 0;
  g_part = esp_ota_get_next_update_partition(nullptr);
  if (!g_part) return fail("Partition Could Not be Found");
  if (size > g_part->size) return fail("Bad Size Given");
  g_size = size ? size : g_part->size;
  g_buf = (uint8_t*)malloc(SECTOR);
  if (!g_buf) return fail("Not Enough Memory");
  return true;
}

static bool flushSector() {
  if (!g_bufN) return true;
  size_t skip = 0;
  if (!g_done) {
    if (g_buf[0] != 0xE9) return fail("Wrong Magic Byte");
    if (g_bufN < HEAD) return fail("Bad Size Given");
    memcpy(g_head, g_buf, HEAD);
    skip = HEAD;
  }
  if (g_done % BLOCK == 0) {
    const size_t left = g_part->size - g_done;
    if (esp_partition_erase_range(g_part, g_done, left < BLOCK ? left : BLOCK) != ESP_OK) return fail("Flash Erase Failed");
  }
  if (esp_partition_write(g_part, g_done + skip, g_buf + skip, g_bufN - skip) != ESP_OK) return fail("Flash Write Failed");
  g_done += g_bufN;
  g_bufN = 0;
  return true;
}

static bool partWrite(const uint8_t* b, size_t n) {
  if (g_done + g_bufN + n > g_size) return fail("Not Enough Space");
  while (n) {
    size_t k = SECTOR - g_bufN;
    if (k > n) k = n;
    memcpy(g_buf + g_bufN, b, k);
    g_bufN += k; b += k; n -= k;
    if (g_bufN == SECTOR && !flushSector()) return false;
  }
  return true;
}

static bool partEnd() {
  if (!flushSector()) return false;
  release();
  if (!g_done) return fail("Bad Size Given");
  if (esp_partition_write(g_part, 0, g_head, HEAD) != ESP_OK) return fail("Flash Write Failed");
  if (esp_ota_set_boot_partition(g_part) != ESP_OK) return fail("Could Not Activate The Firmware");   // checks the whole image
  return true;
}

bool otaBegin(size_t size) {
  release();
  g_active = false; g_pos = 0; g_error = "";
  if (g_txState == 1) { g_error = "Bridge sendet gerade an das Pult"; return false; }
  fwConfirm();   // the slot of the previous firmware is overwritten now
  if (!partBegin(size)) {
    g_error = Str("Update nicht moeglich: ") + g_err;
    blog("Update: %s", g_error.c_str());
    return false;
  }
  g_active = true;
  blog("Update: gestartet (%u Byte)", (unsigned)size);
  return true;
}

bool otaWrite(const uint8_t* b, size_t n) {
  if (!g_active) return false;
  esp_task_wdt_reset();   // a slow upload keeps the main loop busy for longer than the watchdog allows
  if (!partWrite(b, n)) {
    g_error = Str("Schreiben fehlgeschlagen: ") + g_err;
    blog("Update: %s", g_error.c_str());
    g_active = false;
    return false;
  }
  g_pos += n;
  return true;
}

bool otaEnd() {
  if (!g_active) { if (!g_error.length()) g_error = "kein Update aktiv"; return false; }
  g_active = false;
  if (!partEnd()) {
    g_error = Str("Firmware abgelehnt: ") + g_err;
    blog("Update: %s", g_error.c_str());
    return false;
  }
  blog("Update: %u Byte geschrieben, starte neu", (unsigned)g_pos);
  scheduleRestart(800);
  return true;
}

void otaAbort(const char* why) {
  if (!g_active) return;
  release();
  g_active = false;
  if (why) g_error = why;
  blog("Update: abgebrochen");
}

bool otaActive() { return g_active; }
size_t otaPos() { return g_pos; }
const Str& otaError() { return g_error; }

void fwConfirm() {
  static bool done = false;
  if (done) return;
  done = true;
  esp_ota_img_states_t st;
  if (esp_ota_get_state_partition(esp_ota_get_running_partition(), &st) == ESP_OK && st == ESP_OTA_IMG_PENDING_VERIFY)
    blog("Update: neue Firmware %s", esp_ota_mark_app_valid_cancel_rollback() == ESP_OK ? "bestaetigt" : "konnte nicht bestaetigt werden");
}

void scheduleRestart(uint32_t ms) { fwConfirm(); g_restartAt = (millis() + ms) | 1; }
bool restartPending() { return g_restartAt != 0; }
bool restartDue() { return g_restartAt && (int32_t)(millis() - g_restartAt) >= 0; }
