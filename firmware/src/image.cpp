#include "image.h"
#include <Arduino.h>
#include <Preferences.h>
#include <esp_partition.h>
#include "blog.h"

static uint8_t g_blank[1] = {0xFF};
const uint8_t* g_img = g_blank;
volatile bool g_imgValid = false;

static const esp_partition_t* g_part = nullptr;
static const uint8_t* g_map = nullptr;   // both slots
static uint8_t g_cur = 0;
static bool g_dirty = false;             // the free slot is not erased
static bool g_open = false;              // a new image is being written

static uint32_t freeAt() { return (g_cur ^ 1) * IMG_SIZE; }

static bool isBlank(const uint8_t* p, size_t n) {
  for (size_t i = 0; i < n; i++) if (p[i] != 0xFF) return false;
  return true;
}

static void eraseFree() {
  esp_err_t e = esp_partition_erase_range(g_part, freeAt(), IMG_SIZE);
  if (e == ESP_OK) g_dirty = false;
  else blog("Abbild: Loeschen fehlgeschlagen (%s)", esp_err_to_name(e));
}

void imgBegin() {
  g_part = esp_partition_find_first(ESP_PARTITION_TYPE_DATA, ESP_PARTITION_SUBTYPE_DATA_SPIFFS, nullptr);
  spi_flash_mmap_handle_t h;
  const void* m = nullptr;
  if (!g_part || g_part->size < 2 * IMG_SIZE || esp_partition_mmap(g_part, 0, 2 * IMG_SIZE, SPI_FLASH_MMAP_DATA, &m, &h) != ESP_OK) {
    g_part = nullptr;
    blog("Abbild: kein Speicherbereich im Flash");
    return;
  }
  g_map = (const uint8_t*)m;
  Preferences p;
  p.begin("image", true);
  uint8_t s = p.getUChar("slot", 0xFF);
  p.end();
  g_imgValid = s < 2;
  g_cur = g_imgValid ? s : 0;
  g_img = g_map + g_cur * IMG_SIZE;
  g_dirty = !isBlank(g_map + freeAt(), IMG_SIZE);
  if (g_dirty) eraseFree();
  if (g_imgValid) blog("Abbild: letztes Pult-Abbild aus dem Flash geladen");
}

void imgNew() {
  if (!g_part) return;
  g_open = true;
  if (g_dirty) eraseFree();
}

bool imgWrite(uint32_t at, const uint8_t* b, size_t n) {
  if (!g_part || at + n > IMG_SIZE) return false;
  const uint8_t* f = g_map + freeAt() + at;
  g_open = true;
  if (!isBlank(f, n)) return memcmp(f, b, n) == 0;   // flash can only be written once after an erase
  g_dirty = true;
  return esp_partition_write(g_part, freeAt() + at, b, n) == ESP_OK && memcmp(f, b, n) == 0;
}

bool imgCommit() {
  if (!g_part) return false;
  uint8_t s = g_cur ^ 1;
  Preferences p;
  p.begin("image", false);
  bool ok = p.putUChar("slot", s) == 1;
  p.end();
  if (!ok) { blog("Abbild: Speichern fehlgeschlagen"); return false; }
  g_cur = s;
  g_img = g_map + s * IMG_SIZE;
  g_imgValid = true;
  g_dirty = true;    // the old image; erased by imgIdle()
  g_open = false;
  return true;
}

void imgIdle() {
  if (g_part && g_dirty && !g_open) eraseFree();
}
