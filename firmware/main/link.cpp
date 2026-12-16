// RS-485 link to the Botex DC-192 front "USB PORT" (it is not USB: D+ = A, D- = B, 37500 baud 8N1).
// D+ (A) and D- (B) are the chip's native USB pads used as plain GPIO (pins in board.h).
// RX: UART1 reads D+. TX: UART1 TXD routed to D+ and inverted to D-, only while sending.
// Stream format and receiver: link_parser.cpp

#include <string.h>
#include <freertos/FreeRTOS.h>
#include <freertos/queue.h>
#include <freertos/task.h>
#include "driver/gpio.h"
#include "driver/uart.h"
#include "soc/usb_serial_jtag_reg.h"
#include "soc/gpio_sig_map.h"
#include "esp_rom_gpio.h"
#include "esp_rom_sys.h"
#include "link.h"
#include "board.h"
#include "util.h"
#if HAS_LEVEL_ADC
#include "esp_adc/adc_cali_scheme.h"
#include "esp_adc/adc_oneshot.h"
#endif

static const int PIN_DM = PIN_USB_DM;
static const int PIN_DP = PIN_USB_DP;
static const uart_port_t LINK = UART_NUM_1;

volatile uint32_t g_rxLastMs = 0;
volatile int g_txState = 0;               // 0 idle, 1 sending, 2 done, 3 aborted
volatile uint16_t g_txPos = 0;
static volatile bool g_txAbort = false;
static uint32_t g_txGapMs = 50;

#if DC192_KEEP_USB
// Test build for a C3 that is plugged into a PC instead of the console (python build.py --usb c3): the pads stay with
// USB, so esptool can always get in. Switched on again explicitly, because a software restart keeps these registers.
static void releaseUsbPads() {
  gpio_set_direction((gpio_num_t)PIN_DP, GPIO_MODE_DISABLE);
  gpio_set_direction((gpio_num_t)PIN_DM, GPIO_MODE_DISABLE);
  CLEAR_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_DP_PULLUP);
  SET_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_PAD_PULL_OVERRIDE);
  delayMs(50);
  SET_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_DP_PULLUP);
  CLEAR_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_PAD_PULL_OVERRIDE);
  SET_PERI_REG_MASK(USB_SERIAL_JTAG_CONF0_REG, USB_SERIAL_JTAG_USB_PAD_ENABLE);
}
static void pinsListen() { esp_rom_gpio_connect_in_signal(GPIO_MATRIX_CONST_ONE_INPUT, U1RXD_IN_IDX, false); }   // idle line
static void pinsDrive() {}
#else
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
  gpio_set_pull_mode((gpio_num_t)PIN_DP, GPIO_PULLUP_ONLY);   // up to 3.6.0 the UART driver switched it on by itself
}

static void pinsDrive() {
  gpio_set_level((gpio_num_t)PIN_DP, 1);
  gpio_set_level((gpio_num_t)PIN_DM, 0);
  gpio_set_direction((gpio_num_t)PIN_DP, GPIO_MODE_OUTPUT);
  gpio_set_direction((gpio_num_t)PIN_DM, GPIO_MODE_OUTPUT);
  esp_rom_gpio_connect_out_signal(PIN_DP, U1TXD_OUT_IDX, false, false);
  esp_rom_gpio_connect_out_signal(PIN_DM, U1TXD_OUT_IDX, true, false);
}
#endif

static QueueHandle_t g_events = nullptr;   // from the UART driver, and from linkStartSend()

static void listen() {
  static uint8_t buf[512];
  uart_event_t e;
  xQueueReceive(g_events, &e, pdMS_TO_TICKS(500));
  for (int n; g_txState != 1 && (n = uart_read_bytes(LINK, buf, sizeof(buf), 0)) > 0;) {
    linkFeed((const char*)buf, n);
    g_rxLastMs = millis();
  }
  if (millis() - g_rxLastMs > 1000) imgIdle();
}

static void sendImage() {
  static const char* hx = "0123456789ABCDEF";
  static const char HDR[] = "5A5A5A5A";
  static char pk[8 + 4 + IMG_PACKET * 2 + 10];
  ImgView img;
  uart_set_stop_bits(LINK, UART_STOP_BITS_2);   // like the original software, which sends without pauses
  pinsDrive();
  delayMs(5);
  for (int i = 0; i < (int)IMG_PACKETS && !g_txAbort; i++) {
    uint32_t a = i * IMG_PACKET;
    int k = 0;
    memcpy(pk, HDR, 8); k = 8;
    pk[k++] = hx[(a >> 12) & 15]; pk[k++] = hx[(a >> 8) & 15]; pk[k++] = hx[(a >> 4) & 15]; pk[k++] = hx[a & 15];
    for (int j = 0; j < (int)IMG_PACKET; j++) { uint8_t v = img.data[a + j]; pk[k++] = hx[v >> 4]; pk[k++] = hx[v & 15]; }
    memset(pk + k, 'N', 10); k += 10;
    uart_write_bytes(LINK, pk, k);
    uart_wait_tx_done(LINK, pdMS_TO_TICKS(2000));
    g_txPos = i + 1;
    if ((i & 15) == 15) linkEmit("tx", g_txPos, IMG_PACKETS + 1);
    if (g_txGapMs) delayMs(g_txGapMs);
  }
  if (!g_txAbort) {
    static const char tr[] = "5A5A5A5AA5A5A5A5END";
    uart_write_bytes(LINK, tr, sizeof(tr) - 1);
    uart_wait_tx_done(LINK, pdMS_TO_TICKS(2000));
    g_txPos = IMG_PACKETS + 1;
  }
  esp_rom_delay_us(100);
  pinsListen();
  uart_set_stop_bits(LINK, UART_STOP_BITS_1);
  uart_flush_input(LINK);
  xQueueReset(g_events);
  const bool aborted = g_txAbort;
  g_txState = aborted ? 3 : 2;
  linkEmit("txend", g_txPos, aborted ? 0 : 1);
}

static void linkTask(void*) {
  for (;;) {
    if (g_txState == 1) sendImage();
    else listen();
  }
}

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
  uart_driver_install(LINK, 8192, 1024, 20, &g_events, 0);   // 2 s of data: erasing flash can hold up the task that long
  uart_param_config(LINK, &cfg);
  pinsListen();
  xTaskCreatePinnedToCore(linkTask, "link", 5120, nullptr, 5, nullptr, portNUM_PROCESSORS > 1 ? 1 : 0);
}

bool linkStartSend(uint32_t gapMs) {
  if (g_txState == 1 || !g_imgValid) return false;
  g_txGapMs = gapMs;
  g_txAbort = false;
  g_txPos = 0;
  g_txState = 1;
  const uart_event_t wake = {};
  xQueueSend(g_events, &wake, 0);   // if the queue is full, the link task is awake anyway
  return true;
}

void linkAbortSend() { g_txAbort = true; }

#if HAS_LEVEL_ADC
static uint32_t milliVolts(adc_oneshot_unit_handle_t adc, int pin) {
  adc_unit_t unit;
  adc_channel_t ch;
  if (adc_oneshot_io_to_channel(pin, &unit, &ch) != ESP_OK || unit != ADC_UNIT_2) return 0;
  adc_oneshot_chan_cfg_t cfg = {};
  cfg.atten = ADC_ATTEN_DB_12;
  cfg.bitwidth = ADC_BITWIDTH_12;
  if (adc_oneshot_config_channel(adc, ch, &cfg) != ESP_OK) return 0;
  adc_cali_curve_fitting_config_t cc = {};
  cc.unit_id = ADC_UNIT_2;
  cc.chan = ch;
  cc.atten = ADC_ATTEN_DB_12;
  cc.bitwidth = ADC_BITWIDTH_12;
  adc_cali_handle_t cali = nullptr;
  if (adc_cali_create_scheme_curve_fitting(&cc, &cali) != ESP_OK) return 0;
  int mv = 0;
  for (int i = 0; i < 20 && adc_oneshot_get_calibrated_result(adc, cali, ch, &mv) != ESP_OK; i++) delayMs(1);  // shared with WLAN
  adc_cali_delete_scheme_curve_fitting(cali);
  return mv > 0 ? mv : 0;
}
#endif

void linkLevels(uint32_t* dm, uint32_t* dp) {
  *dm = *dp = 0;   // C3: the USB pads have no ADC
#if HAS_LEVEL_ADC
  if (g_txState == 1) return;
  adc_oneshot_unit_handle_t adc = nullptr;
  adc_oneshot_unit_init_cfg_t cfg = {};
  cfg.unit_id = ADC_UNIT_2;
  if (adc_oneshot_new_unit(&cfg, &adc) != ESP_OK) return;
  *dm = milliVolts(adc, PIN_DM);
  *dp = milliVolts(adc, PIN_DP);
  adc_oneshot_del_unit(adc);
  pinsListen();   // measuring moves the pads to the RTC domain; give them back to the UART
#endif
}
