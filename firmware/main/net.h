#pragma once
#include "util.h"

// WLAN: home network with access point fallback, mDNS, and the watch over the connection.
void netStart();               // connects with the current settings; returns at once, netWatch() does the rest
bool netUp();                  // started (home network, access point or still trying)
bool netConnected();           // in the home network, with an IP address
bool netAp();                  // own access point open
Str netIp();
Str netApIp();
int netRssi();
Str netMac();
Str netErrorText();            // why the home network is not reached, in plain words
Str netScanJson(Str& err);     // networks in range, strongest first, one entry per name
void netUsed();                // an app just reached the bridge over WLAN
bool netReached();             // that has happened since the start
void netWatch(bool busy);      // call from the main loop
void netSleep(bool on);        // modem sleep; must be on while Bluetooth runs
void netTxPower(int8_t quarterDbm);
