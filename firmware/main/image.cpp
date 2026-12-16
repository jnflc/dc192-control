#include "image.h"
#include <esp_partition.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <nvs.h>
#include <sdkconfig.h>
#include <string.h>
#include "blog.h"

static uint8_t g_blank[1] = {0xFF};
const uint8_t* g_img = g_blank;
volatile bool g_imgValid = false;

static const esp_partition_t* g_part = nullptr;
static const uint8_t* g_map = nullptr;   // both slots
static esp_partition_mmap_handle_t g_mapH;
static uint8_t g_cur = 0;
static bool g_dirty = false;             // the free slot is not erased
static bool g_open = false;              // a new image is being written

static uint8_t g_views[2] = {0, 0};      // ImgView objects per slot
static SemaphoreHandle_t g_mtx = nullptr;

ImgLock::ImgLock() { xSemaphoreTakeRecursive(g_mtx, portMAX_DELAY); }
ImgLock::~ImgLock() { xSemaphoreGiveRecursive(g_mtx); }
ImgView::ImgView() { ImgLock l; slot = g_cur; data = g_img; g_views[slot]++; }
ImgView::~ImgView() { ImgLock l; g_views[slot]--; }

static bool mapFlash() {
  const void* m = nullptr;
  if (esp_partition_mmap(g_part, 0, 2 * IMG_SIZE, ESP_PARTITION_MMAP_DATA, &m, &g_mapH) != ESP_OK) return false;
  g_map = (const uint8_t*)m;
  return true;
}

static void flashChanged() {
#if CONFIG_DC192_EMULATOR   // QEMU keeps showing the old contents until the flash is mapped anew
  esp_partition_munmap(g_mapH);
  mapFlash();
#endif
}

static uint32_t freeAt() { return (g_cur ^ 1) * IMG_SIZE; }

static bool isBlank(const uint8_t* p, size_t n) {
  for (size_t i = 0; i < n; i++) if (p[i] != 0xFF) return false;
  return true;
}

static void eraseFree() {
  if (g_views[g_cur ^ 1]) return;        // still being read; imgWrite() refuses meanwhile
  esp_err_t e = esp_partition_erase_range(g_part, freeAt(), IMG_SIZE);
  flashChanged();
  if (e == ESP_OK) g_dirty = false;
  else blog("Abbild: Loeschen fehlgeschlagen (%s)", esp_err_to_name(e));
}

void imgBegin() {
  if (!g_mtx) g_mtx = xSemaphoreCreateRecursiveMutex();
  g_part = esp_partition_find_first(ESP_PARTITION_TYPE_DATA, ESP_PARTITION_SUBTYPE_DATA_SPIFFS, nullptr);
  if (!g_part || g_part->size < 2 * IMG_SIZE || !mapFlash()) {
    g_part = nullptr;
    blog("Abbild: kein Speicherbereich im Flash");
    return;
  }
  uint8_t s = 0xFF;
  nvs_handle_t p;
  if (nvs_open("image", NVS_READONLY, &p) == ESP_OK) { if (nvs_get_u8(p, "slot", &s) != ESP_OK) s = 0xFF; nvs_close(p); }
  g_imgValid = s < 2;
  g_cur = g_imgValid ? s : 0;
  g_img = g_map + g_cur * IMG_SIZE;
  g_dirty = !isBlank(g_map + freeAt(), IMG_SIZE);
  if (g_dirty) eraseFree();
  if (g_imgValid) blog("Abbild: letztes Pult-Abbild aus dem Flash geladen");
}

void imgNew() {
  ImgLock l;
  if (!g_part) return;
  g_open = true;
  if (g_dirty) eraseFree();
}

bool imgWrite(uint32_t at, const uint8_t* b, size_t n) {
  ImgLock l;
  if (!g_part || at + n > IMG_SIZE || g_views[g_cur ^ 1]) return false;
  const uint8_t* f = g_map + freeAt() + at;
  g_open = true;
  if (!isBlank(f, n)) return memcmp(f, b, n) == 0;   // flash can only be written once after an erase
  g_dirty = true;
  const esp_err_t e = esp_partition_write(g_part, freeAt() + at, b, n);
  flashChanged();
  return e == ESP_OK && memcmp(f, b, n) == 0;
}

bool imgCommit() {
  ImgLock l;
  if (!g_part) return false;
  uint8_t s = g_cur ^ 1;
  nvs_handle_t p;
  bool ok = nvs_open("image", NVS_READWRITE, &p) == ESP_OK;
  if (ok) { ok = nvs_set_u8(p, "slot", s) == ESP_OK && nvs_commit(p) == ESP_OK; nvs_close(p); }
  if (!ok) { blog("Abbild: Speichern fehlgeschlagen"); return false; }
  g_cur = s;
  g_img = g_map + s * IMG_SIZE;
  g_imgValid = true;
  g_dirty = true;    // the old image; erased by imgIdle()
  g_open = false;
  return true;
}

void imgIdle() {
  ImgLock l;
  if (g_part && g_dirty && !g_open) eraseFree();
}
