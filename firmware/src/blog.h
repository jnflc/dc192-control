#pragma once
#include <Arduino.h>

// Small in-RAM event log for debugging from the apps (LOG command, /api/log).
// Thread-safe (WLAN events arrive from another task); not for use in interrupts.
void blogBegin();
void blog(const char* fmt, ...) __attribute__((format(printf, 1, 2)));
// Writes all lines, oldest first, each prefixed with `prefix`.
void blogDump(Print& out, const char* prefix);
String blogText();
