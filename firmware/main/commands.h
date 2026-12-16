#pragma once
#include "util.h"

// The command line of USB serial and Bluetooth: one command per line, replies start with "# ".
void handleLine(const Str& line, Out& out);

// What one connection sends: command lines, and binary blocks, which need half the data of the hex commands:
//   BIN                            -> # OK bin <largest block>      (firmware before 4.0.0: # ERR unknown)
//   PUTB <address hex> <n>\n<n bytes>   like PUT                    -> # OK <address, 4 digits>
//   OTAB <offset hex> <n>\n<n bytes>    like OTA W                  -> # OK ota <offset>
//   GETB                           -> # IMGB 65536\n<65536 bytes># IMG END
class Session {
  Str in, head;
  size_t need = 0;       // length of the block being received, 0 = waiting for a line
  uint32_t lastMs = 0;
 public:
  static const size_t BLOCK = 2048;
  void feed(const Str& data, Out& out);   // call with empty data now and then, so that it gives up unfinished blocks
  void reset();                           // new connection
};

// Setting value for the log: passwords are hidden.
Str maskValue(const Str& key, const Str& value);
