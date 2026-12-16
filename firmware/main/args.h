#pragma once
#include <utility>
#include <vector>
#include "util.h"

// Parameters of an HTTP request: those in the address, then the body. A body that is not a web form ("application/
// x-www-form-urlencoded") becomes one parameter named "plain".
struct Args {
  std::vector<std::pair<Str, Str>> v;
  void parse(const Str& query, const Str& body, bool form);
  bool has(const char* name) const;
  Str get(const char* name) const;   // "" if missing
};
