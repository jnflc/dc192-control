#include "status.h"
#include <esp_heap_caps.h>
#include <esp_system.h>
#include "ble.h"
#include "board.h"
#include "config.h"
#include "link.h"
#include "live.h"
#include "net.h"

const char* resetReasonText() {
  switch (esp_reset_reason()) {
    case ESP_RST_POWERON: return "Einschalten";
    case ESP_RST_SW: return "Neustart (Software)";
    case ESP_RST_PANIC: return "Absturz";
    case ESP_RST_INT_WDT: case ESP_RST_TASK_WDT: case ESP_RST_WDT: return "Watchdog";
    case ESP_RST_BROWNOUT: return "Unterspannung";
    case ESP_RST_DEEPSLEEP: return "Tiefschlaf";
    case ESP_RST_EXT: return "Reset-Taste";
    default: return "unbekannt";
  }
}

Str jsonEsc(const Str& v) {
  Str o;
  for (char c : v) {
    if (c == '"' || c == '\\') { o += '\\'; o += c; }
    else if ((uint8_t)c >= 0x20) o += c;
  }
  return o;
}

static const char* yes(bool b) { return b ? "true" : "false"; }

Str statusJson() {
  const bool up = netUp(), sta = up && netConnected(), ap = netAp();
  const uint32_t last = g_rxLastMs, now = millis();
  Str s = "{\"fw\":\"" FW_VERSION "\",\"board\":\"" BOARD_NAME "\",\"board_key\":\"" BOARD_KEY "\",\"ota\":true";
  s += fmt(",\"image_valid\":%s,\"rx_packets\":%u,\"rx_complete\":%s,\"rx_idle_ms\":%lu", yes(g_imgValid), (unsigned)g_rxPackets,
           yes(g_rxComplete), (unsigned long)(last ? now - last : 0));
  s += fmt(",\"tx_state\":%d,\"tx_pos\":%u,\"tx_total\":%u", g_txState, (unsigned)g_txPos, (unsigned)IMG_PACKETS + 1);
  s += fmt(",\"wifi\":\"%s\"", !up ? "off" : sta ? "sta" : ap ? "ap" : "connecting");
  s += ",\"ip\":\"" + (!up ? Str() : sta ? netIp() : ap ? netApIp() : Str()) + "\"";
  s += ",\"ssid\":\"" + jsonEsc(sta || !ap ? g_cfg.ssid : g_cfg.apSsid) + "\"";
  s += ",\"ap_ip\":\"" + (up && ap ? netApIp() : Str()) + "\"";
  s += ",\"wifi_error\":\"" + jsonEsc(sta || !g_cfg.ssid.length() ? Str() : netErrorText()) + "\"";
  s += fmt(",\"rssi\":%d,\"uptime_s\":%lu,\"heap\":%u,\"reset\":\"%s\"", sta ? netRssi() : 0, (unsigned long)(now / 1000),
           (unsigned)heap_caps_get_free_size(MALLOC_CAP_INTERNAL), resetReasonText());
  s += ",\"host\":\"" + jsonEsc(g_cfg.host) + "\"";
  s += ",\"mac\":\"" + netMac() + "\"";
  s += fmt(",\"ble\":\"%s\"", !g_cfg.bleOn ? "off" : liveActive() ? "paused" : bleConnected() ? "connected" : "advertising");
  s += fmt(",\"live\":%s", yes(up && liveActive()));
  s += ",\"ble_name\":\"" + jsonEsc(g_cfg.bleName) + "\"}";
  return s;
}
