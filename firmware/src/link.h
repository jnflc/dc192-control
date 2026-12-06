#pragma once
#include <stdint.h>

static const uint32_t IMG_SIZE = 65536;
static const uint32_t IMG_PACKET = 128;
static const uint32_t IMG_PACKETS = IMG_SIZE / IMG_PACKET;  // 512

extern uint8_t* g_img;
extern volatile uint16_t g_rxPackets;
extern volatile bool g_rxComplete;
extern volatile uint32_t g_rxLastMs;
extern volatile bool g_imgValid;
extern volatile int g_txState;
extern volatile uint16_t g_txPos;

typedef void (*LinkEventFn)(const char* ev, int a, int b);

void linkBegin(uint32_t baud);
void linkPoll();
void linkFeed(const char* s, size_t n);  // test hook: inject received characters
void linkResetReceive();
bool linkStartSend(uint32_t gapMs);
void linkAbortSend();
void linkLevels(uint32_t* dm, uint32_t* dp);
void linkSetEventHandler(LinkEventFn fn);
