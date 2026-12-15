// RS-485 link to the Botex DC-192 front "USB PORT" (it is not USB: D+ = A, D- = B, 37500 baud 8N1).
// D+ (A) and D- (B) are the chip's native USB pads used as plain GPIO (pins in board.h).
// RX: UART1 reads D+. TX: UART1 TXD routed to D+ and inverted to D-, only while sending.
//
// Stream format (both directions):
//   for addr 0x0000..0xFF80 step 0x80:  "5A5A5A5A" + "%04X" addr + 128 bytes as uppercase hex + "NNNNNNNNNN"
//   trailer: "5A5A5A5A" "A5A5A5A5" "END"

#include <Arduino.h>
#include "driver/gpio.h"
#include "driver/uart.h"
#include "soc/usb_serial_jtag_reg.h"
#include "soc/gpio_sig_map.h"
#include "esp_rom_gpio.h"
#include "link.h"
#include "board.h"

static const int PIN_DM = PIN_USB_DM;
static const int PIN_DP = PIN_USB_DP;
static const uart_port_t LINK = UART_NUM_1;

static uint8_t g_have[IMG_PACKETS / 8];   // which packets were received since the last reset
volatile uint16_t g_rxPackets = 0;
volatile bool g_rxComplete = false;
volatile uint32_t g_rxLastMs = 0;
static bool g_rxDone = false;             // the last transfer was complete, the next packet starts a new one
volatile int g_txState = 0;               // 0 idle, 1 sending, 2 done, 3 aborted
volatile uint16_t g_txPos = 0;
static volatile bool g_txAbort = false;
static uint32_t g_txGapMs = 50;
static LinkEventFn g_evt = nullptr;

static void releaseUsbPads() {
  CLEAR_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_USB_PAD_ENABLE);
  CLEAR_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_DP_PULLUP);
  CLEAR_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_DM_PULLUP);
  CLEAR_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_DP_PULLDOWN);
  CLEAR_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_DM_PULLDOWN);
  SET_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_PAD_PULL_OVERRIDE);
}

static void pinsListen() {
  gpio_config_t io = {};
  io.pin_bit_mask = (1ULL << PIN_DM) | (1ULL << PIN_DP);
  io.mode = GPIO_MODE_INPUT;
  io.pull_up_en = GPIO_PULLUP_DISABLE;
  io.pull_down_en = GPIO_PULLDOWN_DISABLE;
  io.intr_type = GPIO_INTR_DISABLE;
  gpio_config(&io);
  esp_rom_gpio_connect_out_signal(PIN_DP, SIG_GPIO_OUT_IDX, false, false);
  esp_rom_gpio_connect_out_signal(PIN_DM, SIG_GPIO_OUT_IDX, false, false);
  gpio_set_direction((gpio_num_t)PIN_DP, GPIO_MODE_INPUT);
  gpio_set_direction((gpio_num_t)PIN_DM, GPIO_MODE_INPUT);
  uart_set_pin(LINK, UART_PIN_NO_CHANGE, PIN_DP, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE);
}

static void pinsDrive() {
  gpio_set_level((gpio_num_t)PIN_DP, 1);
  gpio_set_level((gpio_num_t)PIN_DM, 0);
  gpio_set_direction((gpio_num_t)PIN_DP, GPIO_MODE_OUTPUT);
  gpio_set_direction((gpio_num_t)PIN_DM, GPIO_MODE_OUTPUT);
  esp_rom_gpio_connect_out_signal(PIN_DP, U1TXD_OUT_IDX, false, false);
  esp_rom_gpio_connect_out_signal(PIN_DM, U1TXD_OUT_IDX, true, false);
}

void linkSetEventHandler(LinkEventFn fn) { g_evt = fn; }
static void emit(const char* ev, int a, int b) { if (g_evt) g_evt(ev, a, b); }

void linkBegin(uint32_t baud) {
  imgBegin();
  releaseUsbPads();
  uart_config_t cfg = {};
  cfg.baud_rate = (int)baud;
  cfg.data_bits = UART_DATA_8_BITS;
  cfg.parity = UART_PARITY_DISABLE;
  cfg.stop_bits = UART_STOP_BITS_1;
  cfg.flow_ctrl = UART_HW_FLOWCTRL_DISABLE;
  cfg.source_clk = UART_SCLK_APB;
  uart_driver_install(LINK, 32768, 1024, 0, nullptr, 0);
  uart_param_config(LINK, &cfg);
  pinsListen();
}

void linkResetReceive() {
  imgNew();
  g_rxDone = false;
  memset(g_have, 0, sizeof(g_have));
  g_rxPackets = 0;
  g_rxComplete = false;
}

static int hexv(char c) {
  if (c >= '0' && c <= '9') return c - '0';
  if (c >= 'A' && c <= 'F') return c - 'A' + 10;
  if (c >= 'a' && c <= 'f') return c - 'a' + 10;
  return -1;
}

// ---------- receive parser ----------
static char g_pk[300];
static int g_pkN = 0;
static const char HDR[] = "5A5A5A5A";

static void handlePacket() {
  int a0 = hexv(g_pk[8]), a1 = hexv(g_pk[9]), a2 = hexv(g_pk[10]), a3 = hexv(g_pk[11]);
  if ((a0 | a1 | a2 | a3) < 0) return;
  uint32_t addr = (a0 << 12) | (a1 << 8) | (a2 << 4) | a3;
  if (addr & 0x7F) return;
  uint8_t buf[IMG_PACKET];
  for (int i = 0; i < IMG_PACKET; i++) {
    int h = hexv(g_pk[12 + i * 2]), l = hexv(g_pk[13 + i * 2]);
    if ((h | l) < 0) return;
    buf[i] = (h << 4) | l;
  }
  if (g_rxDone) { g_rxDone = false; memset(g_have, 0, sizeof(g_have)); g_rxPackets = 0; g_rxComplete = false; }
  if (!imgWrite(addr, buf, IMG_PACKET)) {
    // Other data than in an unfinished transfer before: start over. Erasing costs some packets, so the user must repeat it.
    linkResetReceive();
    if (!imgWrite(addr, buf, IMG_PACKET)) return;
  }
  int idx = addr / IMG_PACKET;
  if (!(g_have[idx >> 3] & (1 << (idx & 7)))) { g_have[idx >> 3] |= 1 << (idx & 7); g_rxPackets++; }
  if ((g_rxPackets & 31) == 0 || idx == IMG_PACKETS - 1) emit("rx", g_rxPackets, idx);
}

static void feed(char c) {
  if (g_pkN < (int)sizeof(g_pk)) g_pk[g_pkN++] = c;
  // keep the buffer aligned on the header
  if (g_pkN <= 8) {
    if (c != HDR[g_pkN - 1]) {
      // restart: the current char may begin a new header
      g_pkN = 0;
      if (c == HDR[0]) g_pk[g_pkN++] = c;
    }
    return;
  }
  if (g_pkN == 16 && memcmp(g_pk + 8, "A5A5A5A5", 8) == 0) {
    if (!g_rxDone) g_rxComplete = g_rxDone = g_rxPackets == IMG_PACKETS && imgCommit();
    emit("rxend", g_rxPackets, g_rxComplete);
    g_pkN = 0;
    return;
  }
  if (g_pkN == 12 + IMG_PACKET * 2) { handlePacket(); g_pkN = 0; }
}

void linkFeed(const char* s, size_t n) { for (size_t i = 0; i < n; i++) feed(s[i]); }

void linkPoll() {
  static uint8_t buf[512];
  if (g_txState == 1) return;
  size_t avail = 0;
  uart_get_buffered_data_len(LINK, &avail);
  while (avail) {
    int n = uart_read_bytes(LINK, buf, avail > sizeof(buf) ? sizeof(buf) : avail, 0);
    if (n <= 0) break;
    for (int i = 0; i < n; i++) feed((char)buf[i]);
    g_rxLastMs = millis();
    avail -= n;
  }
  if (millis() - g_rxLastMs > 1000) imgIdle();
}

// ---------- send ----------
static void sendTask(void*) {
  static const char* hx = "0123456789ABCDEF";
  static char pk[8 + 4 + IMG_PACKET * 2 + 10];
  pinsDrive();
  delay(5);
  for (int i = 0; i < IMG_PACKETS && !g_txAbort; i++) {
    uint32_t a = i * IMG_PACKET;
    int k = 0;
    memcpy(pk, HDR, 8); k = 8;
    pk[k++] = hx[(a >> 12) & 15]; pk[k++] = hx[(a >> 8) & 15]; pk[k++] = hx[(a >> 4) & 15]; pk[k++] = hx[a & 15];
    for (int j = 0; j < IMG_PACKET; j++) { uint8_t v = g_img[a + j]; pk[k++] = hx[v >> 4]; pk[k++] = hx[v & 15]; }
    memset(pk + k, 'N', 10); k += 10;
    uart_write_bytes(LINK, pk, k);
    uart_wait_tx_done(LINK, pdMS_TO_TICKS(2000));
    g_txPos = i + 1;
    if ((i & 15) == 15) emit("tx", g_txPos, IMG_PACKETS + 1);
    if (g_txGapMs) delay(g_txGapMs);
  }
  if (!g_txAbort) {
    static const char tr[] = "5A5A5A5AA5A5A5A5END";
    uart_write_bytes(LINK, tr, sizeof(tr) - 1);
    uart_wait_tx_done(LINK, pdMS_TO_TICKS(2000));
    g_txPos = IMG_PACKETS + 1;
  }
  delayMicroseconds(100);
  pinsListen();
  uart_flush_input(LINK);
  g_txState = g_txAbort ? 3 : 2;
  emit("txend", g_txPos, g_txAbort ? 0 : 1);
  vTaskDelete(nullptr);
}

bool linkStartSend(uint32_t gapMs) {
  if (g_txState == 1 || !g_imgValid) return false;
  g_txGapMs = gapMs;
  g_txAbort = false;
  g_txPos = 0;
  g_txState = 1;
  xTaskCreatePinnedToCore(sendTask, "dc192tx", 6144, nullptr, 5, nullptr, portNUM_PROCESSORS > 1 ? 1 : 0);
  return true;
}

void linkAbortSend() { g_txAbort = true; }

void linkLevels(uint32_t* dm, uint32_t* dp) {
#if HAS_LEVEL_ADC
  if (g_txState == 1) { *dm = *dp = 0; return; }
  *dm = analogReadMilliVolts(PIN_DM);
  *dp = analogReadMilliVolts(PIN_DP);
  pinsListen();
#else
  *dm = *dp = 0;  // USB pads have no ADC on this chip
#endif  // analogRead moves the pads to the RTC domain; give them back to the UART
}
