#pragma once
#include "util.h"

// The command line of USB serial and Bluetooth: one command per line, replies start with "# ".
void handleLine(const Str& line, Out& out);
// Setting value for the log: passwords are hidden.
Str maskValue(const Str& key, const Str& value);
