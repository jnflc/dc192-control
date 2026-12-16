#include "http.h"
#include <esp_http_server.h>
#include <esp_task_wdt.h>
#include <freertos/FreeRTOS.h>
#include <freertos/queue.h>
#include <freertos/semphr.h>
#include <lwip/sockets.h>
#include <stdlib.h>
#include <string.h>
#include "args.h"
#include "blog.h"
#include "commands.h"
#include "config.h"
#include "link.h"
#include "live.h"
#include "midi.h"
#include "net.h"
#include "ota.h"
#include "status.h"

extern const char g_page[] asm("_binary_index_html_start");
extern const char g_pageEnd[] asm("_binary_index_html_end");

static const char JSON[] = "application/json", TEXT[] = "text/plain", TEXT8[] = "text/plain; charset=utf-8";
static const size_t MAX_BODY = 16384;
static const size_t PIECE = 1436;

// ---------- answers ----------
static Str g_headers;   // further header lines of the answer being prepared; there is one request at a time

static bool sendAll(httpd_req_t* r, const char* b, size_t n) {
  while (n) {
    const int k = httpd_send(r, b, n);
    if (k <= 0) return false;
    b += k;
    n -= k;
  }
  return true;
}

// Head and beginning of the body leave in one packet. httpd_resp_send() passes them on in more than 20 parts, and the
// network waits for the other side's confirmation after the first one.
static void send(httpd_req_t* r, int code, const char* type, const char* b, size_t n) {
  const char* status = code == 200 ? "200 OK" : code == 204 ? "204 No Content" : code == 400 ? "400 Bad Request" :
                       code == 404 ? "404 Not Found" : "409 Conflict";
  Str head = fmt("HTTP/1.1 %s\r\nContent-Type: %s\r\nContent-Length: %u\r\n", status, type, (unsigned)n) + g_headers + "Connection: close\r\n\r\n";
  const size_t first = head.size() < PIECE ? (n < PIECE - head.size() ? n : PIECE - head.size()) : 0;
  head.append(b, first);
  if (sendAll(r, head.data(), head.size())) sendAll(r, b + first, n - first);
}
static void send(httpd_req_t* r, int code, const char* type, const Str& s) { send(r, code, type, s.data(), s.size()); }

static void cors() {
  netUsed();
  g_headers += "Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET,POST,PUT,OPTIONS\r\n"
               "Access-Control-Allow-Headers: Content-Type\r\n";
}

// ---------- uploads ----------
// With a weak signal an upload can stall for many seconds; the usual 5 s would abort firmware updates.
static void patient(httpd_req_t* r) {
  timeval tv = {20, 0};
  setsockopt(httpd_req_to_sockfd(r), SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));
}

// Passes the body on piece by piece; false if the connection broke or stalled.
template <class F> static bool receive(httpd_req_t* r, F piece) {
  uint8_t b[PIECE];
  for (size_t left = r->content_len; left;) {
    const int n = httpd_req_recv(r, (char*)b, left < PIECE ? left : PIECE);
    if (n <= 0) return false;
    esp_task_wdt_reset();
    piece(b, (size_t)n);
    left -= n;
  }
  return true;
}

static void putImage(httpd_req_t* r) {
  patient(r);
  ImgLock l;            // data from the console waits meanwhile
  size_t at = 0;
  bool ok = g_txState != 1;
  if (ok) linkResetReceive();
  if (!receive(r, [&](const uint8_t* b, size_t n) {
        ok = ok && at + n <= IMG_SIZE && imgWrite(at, b, n);
        at += n;
      })) return;
  cors();
  if (ok && at == IMG_SIZE && imgCommit()) send(r, 200, TEXT, "OK");
  else send(r, 400, TEXT, "Abbild muss genau 65536 Byte haben");
}

static void postUpdate(httpd_req_t* r) {
  patient(r);
  radioQuiet(true);     // the whole radio for the upload, and Bluetooth must not start anything meanwhile
  otaBegin(0);
  const bool whole = receive(r, [](const uint8_t* b, size_t n) { otaWrite(b, n); });   // a rejected file is read to the end
  if (!whole) otaAbort("Upload abgebrochen");
  else if (cors(), otaEnd()) { send(r, 200, TEXT8, "OK, Bridge startet neu"); return; }
  else send(r, 400, TEXT8, otaError());
  if (!liveActive()) radioQuiet(false);
}

// ---------- other requests ----------
static Str jsonStr(const Str& s) {
  Str o = "\"";
  for (char c : s) { if (c == '"' || c == '\\') o += '\\'; o += c; }
  return o + "\"";
}

static Str postConfig(const Args& q) {
  Str errs;
  const bool both = q.has("wifi") && q.has("ble");
  // wifi/ble are checked together so that switching one off and the other on in one request works
  if (both) {
    const Str a = q.get("wifi"), b = q.get("ble");
    if (a == "0" && b == "0") errs += jsonStr("WLAN und Bluetooth koennen nicht beide aus sein") + ",";
    else if (a == "1") { cfgSet("wifi", a); cfgSet("ble", b); }
    else { cfgSet("ble", b); cfgSet("wifi", a); }
  }
  for (const auto& [k, v] : q.v) {
    if (k == "plain" || (both && (k == "wifi" || k == "ble"))) continue;
    const Str e = cfgSet(k, v);
    if (e.length()) { errs += jsonStr(e) + ","; blog("Einstellung %s abgelehnt: %s", k.c_str(), e.c_str()); }
    else blog("Einstellung %s = %s (WLAN)", k.c_str(), maskValue(k, v).c_str());
  }
  if (errs.length()) errs.pop_back();
  return Str("{\"ok\":") + (errs.length() ? "false" : "true") + ",\"errors\":[" + errs + "]}";
}

static bool readArgs(httpd_req_t* r, const Str& query, Args& q) {
  Str body;
  if (r->content_len > MAX_BODY) return false;
  body.reserve(r->content_len);
  if (!receive(r, [&](const uint8_t* b, size_t n) { body.append((const char*)b, n); })) return false;
  char type[64] = "";
  httpd_req_get_hdr_value_str(r, "Content-Type", type, sizeof(type));   // a longer value arrives cut off
  q.parse(query, body, startsWith(lower(type), "application/x-www-form-urlencoded"));
  return true;
}

static void handle(httpd_req_t* r) {
  const Str uri = r->uri;
  const size_t qm = uri.find('?');
  const Str path = uri.substr(0, qm), query = qm == Str::npos ? Str() : uri.substr(qm + 1);
  const int m = r->method;
  const bool get = m == HTTP_GET, post = m == HTTP_POST;

  if (m == HTTP_PUT && path == "/api/image") { putImage(r); return; }
  if (post && path == "/api/update") { postUpdate(r); return; }
  Args q;
  if (!readArgs(r, query, q)) return;

  if (get && path == "/") { send(r, 200, "text/html; charset=utf-8", g_page, g_pageEnd - g_page); return; }
  if (m == HTTP_OPTIONS) { cors(); send(r, 204, "text/html", ""); return; }
  struct Route { bool method; const char* path; void (*fn)(httpd_req_t*, const Args&); };
  const Route routes[] = {
    {get, "/api/status", [](httpd_req_t* r, const Args&) { send(r, 200, JSON, statusJson()); }},
    {get, "/api/image", [](httpd_req_t* r, const Args&) {
      if (!g_imgValid) { send(r, 404, TEXT, "Die Bridge hat noch kein Abbild"); return; }
      g_headers += "Content-Disposition: attachment; filename=dc192.bin\r\n";
      ImgView img;
      send(r, 200, "application/octet-stream", (const char*)img.data, IMG_SIZE);
    }},
    {post, "/api/receive", [](httpd_req_t* r, const Args&) { linkResetReceive(); send(r, 200, TEXT, "OK"); }},
    {post, "/api/send", [](httpd_req_t* r, const Args& q) {
      const uint32_t gap = q.has("gap") ? atol(q.get("gap").c_str()) : g_cfg.txGap;
      if (linkStartSend(gap)) send(r, 200, TEXT, "OK");
      else send(r, 409, TEXT, g_imgValid ? "Senden läuft bereits" : "Die Bridge hat noch kein Abbild");
    }},
    {post, "/api/abort", [](httpd_req_t* r, const Args&) { linkAbortSend(); send(r, 200, TEXT, "OK"); }},
    {post, "/api/midi", [](httpd_req_t* r, const Args& q) {
      uint8_t b[256];
      const size_t n = parseHex(q.get(q.has("hex") ? "hex" : "plain"), b, sizeof(b));
      midiSend(b, n);
      send(r, 200, TEXT, std::to_string(n));
    }},
    {get, "/api/log", [](httpd_req_t* r, const Args&) { send(r, 200, TEXT8, blogText()); }},
    {get, "/api/scan", [](httpd_req_t* r, const Args&) {
      Str err;
      const Str j = netScanJson(err);
      if (err.length()) send(r, 409, TEXT8, err);
      else send(r, 200, JSON, j);
    }},
    {get, "/api/config", [](httpd_req_t* r, const Args&) { send(r, 200, JSON, cfgJson()); }},
    {post, "/api/config", [](httpd_req_t* r, const Args& q) { send(r, 200, JSON, postConfig(q)); }},
    {post, "/api/restart", [](httpd_req_t* r, const Args&) {
      send(r, 200, TEXT, "OK");
      blog("Neustart angefordert (WLAN)");
      scheduleRestart();
    }},
    {post, "/api/wifi", [](httpd_req_t* r, const Args& q) {  // kept for older app versions
      cfgSet("ssid", q.get("ssid"));
      cfgSet("pass", q.get("pass"));
      send(r, 200, TEXT, "Gespeichert, Bridge startet neu");
      scheduleRestart();
    }},
  };
  for (const Route& t : routes) if (t.method && path == t.path) { cors(); t.fn(r, q); return; }
  send(r, 404, TEXT, "not found");
}

// ---------- server ----------
// The server has its own task, but every request is carried out by the main loop: image, settings, update and console
// link are only used from there. The server task waits meanwhile, so there is one request at a time.
static QueueHandle_t g_jobs = nullptr;
static SemaphoreHandle_t g_done = nullptr;

static esp_err_t onRequest(httpd_req_t* r) {
  xQueueSend(g_jobs, &r, portMAX_DELAY);
  mainWake();
  xSemaphoreTake(g_done, portMAX_DELAY);
  return ESP_FAIL;   // closes the connection
}

void httpPoll() {
  httpd_req_t* r;
  if (!g_jobs || xQueueReceive(g_jobs, &r, 0) != pdTRUE) return;
  g_headers.clear();
  handle(r);
  xSemaphoreGive(g_done);
}

void httpBegin() {
  g_jobs = xQueueCreate(1, sizeof(httpd_req_t*));
  g_done = xSemaphoreCreateBinary();
  httpd_config_t c = HTTPD_DEFAULT_CONFIG();
  c.lru_purge_enable = true;
  c.recv_wait_timeout = 5;
  c.send_wait_timeout = 5;
  c.max_uri_handlers = 1;
  c.uri_match_fn = httpd_uri_match_wildcard;
  httpd_handle_t h = nullptr;
  httpd_uri_t all = {};
  all.uri = "/*";
  all.method = (httpd_method_t)HTTP_ANY;
  all.handler = onRequest;
  const esp_err_t e = httpd_start(&h, &c);
  if (e != ESP_OK || httpd_register_uri_handler(h, &all) != ESP_OK) blog("Webserver: Start fehlgeschlagen (%s)", esp_err_to_name(e));
}
