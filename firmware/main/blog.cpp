#include "blog.h"
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <esp_attr.h>
#include <esp_rom_crc.h>
#include <esp_system.h>
#include <stdio.h>
#include <string.h>
#include <utility>

static const int LINES = 80, LEN = 120;
static char g_lines[LINES][LEN];
static int g_count = 0;
static uint32_t g_total = 0;               // lines written since the start; line n is in g_lines[n % LINES]
static SemaphoreHandle_t g_mtx = nullptr;

// The last lines also stay in RTC memory, which survives every restart except a power cut: after a crash or a
// watchdog restart the new log starts with them. Another firmware version has this memory in another place, so after an
// update lines can be overwritten: each has a checksum. 3.6.0 used the magic number DC192106 and had none.
static const int KEEP = 16;
static const uint32_t KEEP_MAGIC = 0xDC192107;
static RTC_NOINIT_ATTR char g_keep[KEEP][LEN];
static RTC_NOINIT_ATTR uint32_t g_keepCrc[KEEP], g_keepMagic, g_keepNext;

static uint32_t lineCrc(const char* l) { return esp_rom_crc32_le(0, (const uint8_t*)l, LEN); }

void blogBegin() {
  if (g_mtx) return;
  g_mtx = xSemaphoreCreateMutex();
  if (esp_reset_reason() != ESP_RST_POWERON && g_keepMagic == KEEP_MAGIC && g_keepNext < (uint32_t)KEEP) {
    for (int i = 0; i < KEEP; i++) {
      const int at = (g_keepNext + i) % KEEP;
      const char* l = g_keep[at];
      if (!l[0] || l[LEN - 1] || g_keepCrc[at] != lineCrc(l)) continue;
      snprintf(g_lines[g_total++ % LINES], LEN, "(vorher) %.*s", LEN - 10, l);
      g_count++;
    }
  }
  memset(g_keep, 0, sizeof(g_keep));
  g_keepNext = 0;
  g_keepMagic = KEEP_MAGIC;
}

void blog(const char* fmt, ...) {
  if (!g_mtx) blogBegin();
  char msg[LEN] = {};
  uint32_t ms = millis();
  int n = snprintf(msg, sizeof(msg), "%5lu.%03lu ", (unsigned long)(ms / 1000), (unsigned long)(ms % 1000));
  va_list ap;
  va_start(ap, fmt);
  vsnprintf(msg + n, sizeof(msg) - n, fmt, ap);
  va_end(ap);
  xSemaphoreTake(g_mtx, portMAX_DELAY);
  memcpy(g_lines[g_total++ % LINES], msg, LEN);
  if (g_count < LINES) g_count++;
  memcpy(g_keep[g_keepNext], msg, LEN);
  g_keepCrc[g_keepNext] = lineCrc(msg);
  g_keepNext = (g_keepNext + 1) % KEEP;
  xSemaphoreGive(g_mtx);
}

void blogDump(Out& out, const char* prefix) {
  if (!g_mtx) blogBegin();
  // Line by line: the output can be slow (Bluetooth), and a copy of the whole log would cost 10 KB of RAM.
  xSemaphoreTake(g_mtx, portMAX_DELAY);
  const uint32_t end = g_total, first = end - g_count;
  xSemaphoreGive(g_mtx);
  for (uint32_t n = first; n != end; n++) {
    char line[LEN];
    xSemaphoreTake(g_mtx, portMAX_DELAY);
    const bool gone = g_total - n > (uint32_t)LINES;   // overwritten by newer lines meanwhile
    if (!gone) memcpy(line, g_lines[n % LINES], LEN);
    xSemaphoreGive(g_mtx);
    if (gone) continue;
    out.print(prefix);
    out.println(line);
  }
}

Str blogText() {
  struct StrOut : Out {
    Str s;
    void write(const char* b, size_t n) override { s.append(b, n); }
  } o;
  o.s.reserve(LINES * 60);
  blogDump(o, "");
  return std::move(o.s);
}
