#pragma once
#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>
#include <string>

using Str = std::string;

uint32_t millis();
void delayMs(uint32_t ms);

// The main loop sleeps until something has to be done. Everything that leaves work for it calls mainWake().
void mainWaitBegin();
void mainWait(uint32_t ms);    // until mainWake(), at most ms
void mainWake();
void mainWakeFromIsr(int* woken);

Str trim(const Str& s);
Str lower(Str s);
bool startsWith(const Str& s, const char* p);
Str sub(const Str& s, size_t from, size_t to = Str::npos);   // characters from..to-1; never out of range
Str fmt(const char* f, ...) __attribute__((format(printf, 1, 2)));
size_t parseHex(const Str& s, uint8_t* out, size_t max);     // ignores everything that is not a hex digit
int hexv(char c);

// Where replies of the command line go (USB serial or Bluetooth).
class Out {
 public:
  virtual ~Out() {}
  virtual void write(const char* b, size_t n) = 0;
  void print(const Str& s) { write(s.data(), s.size()); }
  void println(const Str& s) { print(s + "\r\n"); }   // in one piece, other tasks write to the serial port as well
  void printf(const char* f, ...) __attribute__((format(printf, 2, 3)));
};
