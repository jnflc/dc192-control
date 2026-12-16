// DC-192 Bridge firmware v4 (ESP32-C3 or ESP32-S3), native ESP-IDF
//  - RS-485 link to the DC-192 front "USB PORT": receive memory dumps, send memory images (link.cpp, link_parser.cpp)
//  - command line protocol (commands.cpp) over USB serial (S3 only, 921600 baud) and Bluetooth LE (ble.cpp)
//  - WLAN (station, access point fallback), mDNS <host>.local / _dc192._tcp (net.cpp), HTTP API (http.cpp)
//  - MIDI out (DIN, 31250 baud, midi.cpp), also fed by the BLE-MIDI service and by UDP with low latency (live.cpp)
//  - all settings in NVS, changeable with SET/CFG or /api/config (config.cpp)
//  - firmware update over the air: POST /api/update or OTA BEGIN/W/END on the command line (ota.cpp)
//
// Tasks, besides those of the system (WLAN, Bluetooth, HTTP server):
//  - main: everything the apps ask for, one after the other, and the watch over the radio; sleeps until there is work
//  - link: the RS-485 pins, receiving and sending (link.cpp); it shares the image with the main task (image.h)
//  - live: MIDI over UDP, with high priority (live.cpp)

#include <driver/gpio.h>
#include <driver/uart.h>
#include <driver/uart_select.h>
#include <esp_system.h>
#include <esp_task_wdt.h>
#include <nvs_flash.h>
#include <string.h>
#include "ble.h"
#include "blog.h"
#include "board.h"
#include "commands.h"
#include "config.h"
#include "http.h"
#include "link.h"
#include "live.h"
#include "midi.h"
#include "net.h"
#include "ota.h"
#include "status.h"

// Marker the apps search for in a firmware file to show its version and board before updating.
static const char FW_TAG[] = "DC192-FW:" FW_VERSION ":" BOARD_KEY ";";

static bool g_reached = false;   // an app has got through to this firmware since the start

// ---------- PC connection (S3) ----------
#if HAS_SERIAL_CONSOLE
static const uart_port_t PC = UART_NUM_0;
static const int PIN_PC_TX = 43, PIN_PC_RX = 44;   // fixed by the chip's ROM and the board's USB converter

static struct : Out {
  void write(const char* b, size_t n) override { uart_write_bytes(PC, b, n); }
} g_pc;

static void pcBegin() {
  uart_config_t cfg = {};
  cfg.baud_rate = 921600;
  cfg.data_bits = UART_DATA_8_BITS;
  cfg.parity = UART_PARITY_DISABLE;
  cfg.stop_bits = UART_STOP_BITS_1;
  cfg.flow_ctrl = UART_HW_FLOWCTRL_DISABLE;
  cfg.source_clk = UART_SCLK_APB;
  uart_driver_install(PC, 16384, 4096, 0, nullptr, 0);
  uart_param_config(PC, &cfg);
  uart_set_select_notif_callback(PC, [](uart_port_t, uart_select_notif_t what, BaseType_t* woken) { if (what == UART_SELECT_READ_NOTIF) mainWakeFromIsr(woken); });
  uart_set_pin(PC, PIN_PC_TX, PIN_PC_RX, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE);
  gpio_set_pull_mode((gpio_num_t)PIN_PC_RX, GPIO_PULLUP_ONLY);   // no noise when nothing is connected
}

static void pcPoll() {
  static Session session;
  static Str data;
  data.resize(512);
  int n;
  while ((n = uart_read_bytes(PC, &data[0], data.size(), 0)) > 0) {
    data.resize(n);
    if (data.find('\n') != Str::npos) g_reached = true;
    session.feed(data, g_pc);
    data.resize(512);
  }
  session.feed("", g_pc);
}
#endif

static void onLinkEvent(const char* ev, int a, int b) {
  if (!strcmp(ev, "rx") && a <= 32) blog("Pult: Empfang laeuft");
  else if (!strcmp(ev, "rxend")) blog("Pult: Empfang beendet, %d Pakete%s", a, b ? ", vollstaendig" : ", UNVOLLSTAENDIG");
  else if (!strcmp(ev, "txend")) blog("Pult: Senden %s (%d Pakete)", b ? "fertig" : "abgebrochen", a);
#if HAS_SERIAL_CONSOLE
  g_pc.printf("# EV %s %d %d\n", ev, a, b);
#endif
}

// BOOT button pressed for 1 s within 10 s after start: WLAN, Bluetooth and access point back on.
static void rescueCheck() {
#if !CONFIG_DC192_EMULATOR   // there the button always counts as pressed
  static uint32_t downSince = 0;
  static bool done = false;
  if (done || millis() > 10000) return;
  if (gpio_get_level((gpio_num_t)PIN_BOOT_BTN) == 0) {
    if (!downSince) downSince = millis();
    else if (millis() - downSince > 1000) { cfgRescue(); blog("BOOT-Taste: WLAN und Bluetooth wieder an"); done = true; scheduleRestart(200); }
  } else downSince = 0;
#endif
}

static void setup() {
  mainWaitBegin();
#if HAS_SERIAL_CONSOLE
  pcBegin();
#endif
  esp_err_t e = nvs_flash_init();
  if (e == ESP_ERR_NVS_NO_FREE_PAGES || e == ESP_ERR_NVS_NEW_VERSION_FOUND) { nvs_flash_erase(); nvs_flash_init(); }
  blogBegin();
  cfgLoad();
  blog("Start: Firmware %s (%s), Grund: %s", FW_TAG + 9, BOARD_NAME, resetReasonText());
  blog("Einstellungen: WLAN %s, Bluetooth %s, Heimnetz %s", g_cfg.wifiOn ? "an" : "aus", g_cfg.bleOn ? "an" : "aus",
       g_cfg.ssid.length() ? g_cfg.ssid.c_str() : "(keins)");
  midiBegin(g_cfg.midiPin);
  gpio_config_t btn = {};
  btn.pin_bit_mask = 1ULL << PIN_BOOT_BTN;
  btn.mode = GPIO_MODE_INPUT;
  btn.pull_up_en = GPIO_PULLUP_ENABLE;
  gpio_config(&btn);
  linkSetEventHandler(onLinkEvent);
  linkBegin(g_cfg.baud);
#if HAS_SERIAL_CONSOLE
  g_pc.printf("# DC192 bridge %s (%s)\n", FW_VERSION, BOARD_NAME);
#endif
  if (g_cfg.bleOn) bleBegin(g_cfg.bleName, midiSend);
  netStart();
  if (netUp()) { httpBegin(); liveBegin(midiSend); }
  esp_task_wdt_add(nullptr);   // restarts the bridge if the main loop hangs
#if HAS_SERIAL_CONSOLE
  g_pc.println("# READY");
#endif
}

static void loop() {
  static const uint32_t readyMs = millis();
  esp_task_wdt_reset();
#if HAS_SERIAL_CONSOLE
  pcPoll();
#endif
  static uint32_t client = 0;
  static Session ble;
  if (bleClient() != client) {
    if (client) blog("Bluetooth: App getrennt");
    client = bleClient();
    if (client) blog("Bluetooth: App verbunden");
    ble.reset();
  }
  if (client) {
    static Str data;
    bleRead(data);
    ble.feed(data, g_bleOut);
    g_bleOut.flush();
  }
  const bool busy = g_txState == 1 || otaActive() || restartPending();
  if (netUp()) { httpPoll(); livePoll(busy); }
  netWatch(busy);
  rescueCheck();
  if (netReached() || client) g_reached = true;
  if (g_reached && millis() - readyMs > 15000) fwConfirm();
  if (restartDue()) esp_restart();
  mainWait(100);
}

extern "C" void app_main() {
  setup();
  for (;;) loop();
}
