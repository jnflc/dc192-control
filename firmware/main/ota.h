#pragma once
#include "util.h"

// Firmware update over WLAN or Bluetooth into the other app slot. All functions are for the main loop only.
bool otaBegin(size_t size);                  // 0 = size unknown
bool otaWrite(const uint8_t* b, size_t n);
bool otaEnd();                               // checks the image, makes it the boot image and schedules the restart
void otaAbort(const char* why = nullptr);    // why: new error text
bool otaActive();
size_t otaPos();                             // bytes written so far
const Str& otaError();

// The bootloader returns to the previous firmware if a freshly installed one restarts before it has confirmed itself.
// Called once the bridge has run for a while and an app has reached it, and before everything that restarts it on
// purpose. So if an update leaves the bridge unreachable, unplugging it brings the previous firmware back.
void fwConfirm();

void scheduleRestart(uint32_t ms = 600);
bool restartPending();
bool restartDue();
