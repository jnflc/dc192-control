#pragma once
#include "util.h"

// All bridge settings, stored in NVS (namespace "dc192"). Changed via "SET key value" (serial/BLE)
// or POST /api/config. Most take effect after a restart; tx_gap applies immediately.
struct BridgeConfig {
  Str host;       // mDNS / DHCP host name (host.local)
  Str bleName;    // Bluetooth device name
  bool wifiOn;       // WLAN enabled
  bool bleOn;        // Bluetooth LE enabled
  Str ssid;       // home network (station); empty = access point only
  Str pass;
  bool apFallback;   // open own access point when the home network is not reachable
  Str apSsid;
  Str apPass;     // empty = open network, otherwise 8..63 characters
  int txGap;         // pause between packets when sending to the console (ms)
  int baud;          // console link baud rate
  int midiPin;       // GPIO of the DIN MIDI output
};

extern BridgeConfig g_cfg;

void cfgLoad();
// Sets one key; returns "" on success, otherwise a German error message.
Str cfgSet(const Str& key, const Str& value);
// All settings as JSON (passwords are never returned, only "pass_set").
Str cfgJson();
void cfgFactoryReset();
// Turns WLAN, Bluetooth and the access point fallback back on (BOOT button at power-up).
void cfgRescue();
