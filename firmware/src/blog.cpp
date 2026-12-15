#include "blog.h"
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <stdarg.h>

static const int LINES = 80, LEN = 120;
static char g_lines[LINES][LEN];
static int g_next = 0, g_count = 0;
static SemaphoreHandle_t g_mtx = nullptr;

// The last lines also stay in RTC memory, which survives every restart except a power cut: after a crash or a
// watchdog restart the new log starts with them.
static const int KEEP = 16;
static const uint32_t KEEP_MAGIC = 0xDC192106;
static RTC_NOINIT_ATTR char g_keep[KEEP][LEN];
static RTC_NOINIT_ATTR uint32_t g_keepMagic, g_keepNext;

void blogBegin() {
  if (g_mtx) return;
  g_mtx = xSemaphoreCreateMutex();
  if (esp_reset_reason() != ESP_RST_POWERON && g_keepMagic == KEEP_MAGIC && g_keepNext < (uint32_t)KEEP) {
    for (int i = 0; i < KEEP; i++) {
      char* l = g_keep[(g_keepNext + i) % KEEP];
      l[LEN - 1] = 0;
      if (!l[0]) continue;
      snprintf(g_lines[g_next], LEN, "(vorher) %s", l);
      g_next = (g_next + 1) % LINES;
      g_count++;
    }
  }
  memset(g_keep, 0, sizeof(g_keep));
  g_keepNext = 0;
  g_keepMagic = KEEP_MAGIC;
}

void blog(const char* fmt, ...) {
  if (!g_mtx) blogBegin();
  char msg[LEN];
  uint32_t ms = millis();
  int n = snprintf(msg, sizeof(msg), "%5lu.%03lu ", (unsigned long)(ms / 1000), (unsigned long)(ms % 1000));
  va_list ap;
  va_start(ap, fmt);
  vsnprintf(msg + n, sizeof(msg) - n, fmt, ap);
  va_end(ap);
  xSemaphoreTake(g_mtx, portMAX_DELAY);
  memcpy(g_lines[g_next], msg, LEN);
  g_next = (g_next + 1) % LINES;
  if (g_count < LINES) g_count++;
  memcpy(g_keep[g_keepNext], msg, LEN);
  g_keepNext = (g_keepNext + 1) % KEEP;
  xSemaphoreGive(g_mtx);
}

void blogDump(Print& out, const char* prefix) {
  if (!g_mtx) blogBegin();
  static char copy[LINES][LEN];
  xSemaphoreTake(g_mtx, portMAX_DELAY);
  int count = g_count, first = (g_next - g_count + LINES) % LINES;
  for (int i = 0; i < count; i++) memcpy(copy[i], g_lines[(first + i) % LINES], LEN);
  xSemaphoreGive(g_mtx);
  for (int i = 0; i < count; i++) { out.print(prefix); out.println(copy[i]); }
}

String blogText() {
  String s;
  class StrPrint : public Print {
   public:
    String& s;
    explicit StrPrint(String& t) : s(t) {}
    size_t write(uint8_t c) override { s += (char)c; return 1; }
  } p(s);
  s.reserve(LINES * 60);
  blogDump(p, "");
  return s;
}
