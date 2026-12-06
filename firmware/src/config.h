#pragma once
#include <Arduino.h>

// All bridge settings, stored in NVS (namespace "dc192"). Changed via "SET key value" (serial/BLE)
// or POST /api/config. Most take effect after a restart; tx_gap applies immediately.
struct BridgeConfig {
  String host;       // mDNS / DHCP host name (host.local)
  String bleName;    // Bluetooth device name
  bool wifiOn;       // WLAN enabled
  bool bleOn;        // Bluetooth LE enabled
  String ssid;       // home network (station); empty = access point only
  String pass;
  bool apFallback;   // open own access point when the home network is not reachable
  String apSsid;
  String apPass;     // empty = open network, otherwise 8..63 characters
  int txGap;         // pause between packets when sending to the console (ms)
  int baud;          // console link baud rate
  int midiPin;       // GPIO of the DIN MIDI output
};

extern BridgeConfig g_cfg;

void cfgLoad();
// Sets one key; returns "" on success, otherwise a German error message.
String cfgSet(const String& key, const String& value);
// All settings as JSON (passwords are never returned, only "pass_set").
String cfgJson();
void cfgFactoryReset();
// Turns WLAN, Bluetooth and the access point fallback back on (BOOT button at power-up).
void cfgRescue();
