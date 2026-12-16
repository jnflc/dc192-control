#pragma once
#include <stddef.h>
#include <stdint.h>

// Low-latency MIDI over UDP ("live mode").
//
// The ESP32 must keep WLAN modem sleep on while Bluetooth runs, which delays every incoming packet by up to
// a few beacon intervals (~100 ms each). While an app sends live packets, Bluetooth is therefore paused and modem
// sleep is off; 60 s after the last packet everything goes back to normal. A connected Bluetooth app has priority.
//
// Datagram (port 1920): 'D' 'L' type seqLo seqHi [MIDI bytes]   type: 'K' keep-alive, 'M' MIDI
// Reply:                'D' 'L' 'A'  seqLo seqHi live(0/1) [arrival time, micros(), 4 bytes LSB first]
// Senders repeat a datagram until it is acknowledged; repeated MIDI datagrams are acknowledged but played once.
static const uint16_t LIVE_PORT = 1920;

typedef void (*LiveMidiFn)(const uint8_t* b, size_t n);

void liveBegin(LiveMidiFn midi);
void livePoll(bool busy);   // call from the main loop; busy = no mode change now (transfer or update running)
bool liveActive();
// Pauses Bluetooth and WLAN modem sleep (frees ~60 KB RAM) or restores them; used by live mode and WLAN updates.
void radioQuiet(bool on);
