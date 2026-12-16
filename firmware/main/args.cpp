#include "args.h"

static Str urlDecode(const Str& s) {
  Str o;
  for (size_t i = 0; i < s.size(); i++) {
    if (s[i] == '+') o += ' ';
    else if (s[i] == '%' && i + 2 < s.size() && hexv(s[i + 1]) >= 0 && hexv(s[i + 2]) >= 0) {
      o += (char)(hexv(s[i + 1]) << 4 | hexv(s[i + 2]));
      i += 2;
    } else o += s[i];
  }
  return o;
}

static void addAll(std::vector<std::pair<Str, Str>>& v, const Str& s) {
  for (size_t a = 0; a < s.size();) {
    size_t e = s.find('&', a);
    if (e == Str::npos) e = s.size();
    const Str one = s.substr(a, e - a);
    const size_t eq = one.find('=');
    if (eq != Str::npos) v.push_back({urlDecode(one.substr(0, eq)), urlDecode(one.substr(eq + 1))});
    a = e + 1;
  }
}

void Args::parse(const Str& query, const Str& body, bool form) {
  v.clear();
  addAll(v, query);
  if (form) addAll(v, body);
  else if (body.size()) v.push_back({"plain", body});
}

bool Args::has(const char* name) const {
  for (const auto& a : v) if (a.first == name) return true;
  return false;
}

Str Args::get(const char* name) const {
  for (const auto& a : v) if (a.first == name) return a.second;
  return "";
}
