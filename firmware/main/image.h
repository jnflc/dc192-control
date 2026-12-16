#pragma once
#include <stddef.h>
#include <stdint.h>

// The console's 64 KiB memory image, kept in flash (data partition "spiffs", otherwise unused): that leaves 64 KB more RAM
// for WLAN and Bluetooth, and the image survives a power cut.
//
// Two slots of 64 KiB. g_img shows the last complete image; a new one is written to the other slot, which is erased
// beforehand: the console sends without a break, and an erase takes longer than the UART's FIFO can hold. Only a
// complete image becomes the current one.
//
// The link task (console) and the main task (apps) both work with the image: every function takes the lock itself; hold
// an ImgLock over several calls that belong together. Reading over a longer time needs an ImgView.
static const uint32_t IMG_SIZE = 65536;
static const uint32_t IMG_PACKET = 128;
static const uint32_t IMG_PACKETS = IMG_SIZE / IMG_PACKET;  // 512

extern const uint8_t* g_img;        // current image, mapped from flash; never null
extern volatile bool g_imgValid;    // false: no complete image yet

void imgBegin();
void imgNew();                                             // start a new image, dropping an unfinished one
bool imgWrite(uint32_t at, const uint8_t* b, size_t n);    // repeating the same data is allowed
bool imgCommit();                                          // the new image is complete: make it the current one
void imgIdle();                                            // call when nothing is being transferred: erases ahead

struct ImgLock {                                           // may be nested
  ImgLock();
  ~ImgLock();
  ImgLock(const ImgLock&) = delete;
};

// The current image, protected against being erased as long as the object lives, even if a new image arrives meanwhile.
class ImgView {
  uint8_t slot;
 public:
  const uint8_t* data;
  ImgView();
  ~ImgView();
  ImgView(const ImgView&) = delete;
};
