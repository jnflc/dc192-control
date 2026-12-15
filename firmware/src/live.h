#pragma once
#include <Arduino.h>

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
void livePoll(bool busy);   // call from loop(); busy = no mode change now (transfer or update running)
bool liveActive();
// Pauses Bluetooth and WLAN modem sleep (frees ~60 KB RAM) or restores them; used by live mode and WLAN updates.
void radioQuiet(bool on);

// Live mode over Bluetooth (no WLAN needed): while an app sends "LIVE <interval> <rtt>" every second, the bridge asks for
// a short connection interval and pauses WLAN, so the radio belongs to Bluetooth alone. WLAN stays on (state 2) while
// another app uses it. Ends with "LIVE 0", on disconnect, or 15 s after the last "LIVE".
//   interval: units of 1.25 ms (6 = 7.5 ms; Apple devices accept 12 = 15 ms at best), rtt: last measured answer time in ms
// Returns the state: 0 off, 1 on with WLAN paused, 2 on with WLAN running.
int bleLiveKeep(uint16_t units, uint32_t rttMs);
void bleLivePoll(bool busy);   // call from loop()
void bleLiveEnd();
bool wlanPaused();
void wlanPause(bool on);       // main.cpp: stops / restarts the WLAN radio
bool wlanInUse();              // main.cpp: an app talked to the bridge over WLAN in the last seconds
