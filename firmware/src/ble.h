#pragma once
#include <Arduino.h>

// Bluetooth LE: a text command channel (same line protocol as the USB serial console) and a
// standard BLE-MIDI service whose messages go to the DIN MIDI output.
//
// Service  "DC192 Bridge"  0d1c0001-8b8e-4f6a-9c2b-3f1d2c192000
//   RX  0d1c0002-...  write / write without response: command text, lines end with '\n'
//   TX  0d1c0003-...  notify: reply lines ('\n'-terminated), split into MTU-sized chunks
// Advertising: BLE-MIDI service UUID + manufacturer data FF FF 'D' 'C'; scan response: full name.
// BLE-MIDI 03b80e5a-ede8-4b33-a751-6ce34ec4c700, characteristic 7772e5db-3868-4112-a1a9-f2669d106bf3

typedef void (*BleMidiFn)(const uint8_t* b, size_t n);

void bleBegin(const String& name, BleMidiFn midi);
// Pause / resume (see live.cpp): bleEnd frees the radio and memory, bleStart uses the values of bleBegin.
void bleEnd();
void bleStart();
bool bleConnected();
// Connection interval in units of 1.25 ms: how often the radios meet, which sets the delay. 0 = not connected.
uint16_t bleInterval();
void bleRequestInterval(uint16_t units);
// Next complete command line received over BLE (without '\n'); false if none.
bool bleReadLine(String& line);

// Print target that sends to the connected BLE client.
class BleOut : public Print {
 public:
  size_t write(uint8_t c) override;
  size_t write(const uint8_t* b, size_t n) override;
  void flush() override;
};
extern BleOut g_bleOut;
