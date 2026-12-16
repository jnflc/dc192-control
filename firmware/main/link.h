#pragma once
#include <stdint.h>
#include "image.h"

extern volatile uint16_t g_rxPackets;
extern volatile bool g_rxComplete;
extern volatile uint32_t g_rxLastMs;
extern volatile int g_txState;
extern volatile uint16_t g_txPos;

typedef void (*LinkEventFn)(const char* ev, int a, int b);

// Starts the link task. It alone works with the RS-485 pins: it listens all the time, and sends when asked to.
void linkBegin(uint32_t baud);
void linkFeed(const char* s, size_t n);  // received characters (link_parser.cpp)
void linkEmit(const char* ev, int a, int b);
void linkResetReceive();
bool linkStartSend(uint32_t gapMs);
void linkAbortSend();
void linkLevels(uint32_t* dm, uint32_t* dp);
void linkSetEventHandler(LinkEventFn fn);
