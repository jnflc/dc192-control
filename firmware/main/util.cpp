#include "util.h"
#include <stdio.h>
#include <string.h>
#include <esp_timer.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <freertos/task.h>

uint32_t millis() { return (uint32_t)(esp_timer_get_time() / 1000); }
void delayMs(uint32_t ms) { vTaskDelay(pdMS_TO_TICKS(ms)); }

static SemaphoreHandle_t g_wake = nullptr;
void mainWaitBegin() { g_wake = xSemaphoreCreateBinary(); }
void mainWait(uint32_t ms) { xSemaphoreTake(g_wake, pdMS_TO_TICKS(ms)); }
void mainWake() { if (g_wake) xSemaphoreGive(g_wake); }
void mainWakeFromIsr(int* woken) { if (g_wake) xSemaphoreGiveFromISR(g_wake, woken); }

static bool isBlankCh(char c) { return c == ' ' || (c >= '\t' && c <= '\r'); }

Str trim(const Str& s) {
  size_t a = 0, b = s.size();
  while (a < b && isBlankCh(s[a])) a++;
  while (b > a && isBlankCh(s[b - 1])) b--;
  return s.substr(a, b - a);
}

Str lower(Str s) {
  for (char& c : s) if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
  return s;
}

bool startsWith(const Str& s, const char* p) { return s.compare(0, strlen(p), p) == 0; }

Str sub(const Str& s, size_t from, size_t to) {
  if (from >= s.size() || to <= from) return "";
  return s.substr(from, to == Str::npos ? to : to - from);
}

static Str vfmt(const char* f, va_list ap) {
  char b[160];
  va_list again;
  va_copy(again, ap);
  int n = vsnprintf(b, sizeof(b), f, ap);
  Str s;
  if (n > 0 && n < (int)sizeof(b)) s.assign(b, n);
  else if (n > 0) { s.resize(n); vsnprintf(&s[0], n + 1, f, again); }
  va_end(again);
  return s;
}

Str fmt(const char* f, ...) {
  va_list ap;
  va_start(ap, f);
  Str s = vfmt(f, ap);
  va_end(ap);
  return s;
}

void Out::printf(const char* f, ...) {
  va_list ap;
  va_start(ap, f);
  Str s = vfmt(f, ap);
  va_end(ap);
  print(s);
}

int hexv(char c) {
  if (c >= '0' && c <= '9') return c - '0';
  if (c >= 'A' && c <= 'F') return c - 'A' + 10;
  if (c >= 'a' && c <= 'f') return c - 'a' + 10;
  return -1;
}

size_t parseHex(const Str& s, uint8_t* out, size_t max) {
  size_t n = 0;
  int hi = -1;
  for (size_t i = 0; i < s.size() && n < max; i++) {
    int v = hexv(s[i]);
    if (v < 0) continue;
    if (hi < 0) hi = v;
    else { out[n++] = (uint8_t)((hi << 4) | v); hi = -1; }
  }
  return n;
}
