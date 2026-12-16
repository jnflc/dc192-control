#pragma once
#include "util.h"

Str jsonEsc(const Str& v);          // drops control characters
const char* resetReasonText();
Str statusJson();                   // INFO command, /api/status
