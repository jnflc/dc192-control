#include "midi.h"
#include <driver/uart.h>
#include "board.h"

// S3: UART0 is the PC connection. C3: UART0 is free because the only USB connector is plugged into the console.
#if HAS_SERIAL_CONSOLE
static const uart_port_t MIDI = UART_NUM_2;
#else
static const uart_port_t MIDI = UART_NUM_0;
#endif

void midiBegin(int pin) {
  uart_config_t cfg = {};
  cfg.baud_rate = 31250;
  cfg.data_bits = UART_DATA_8_BITS;
  cfg.parity = UART_PARITY_DISABLE;
  cfg.stop_bits = UART_STOP_BITS_1;
  cfg.flow_ctrl = UART_HW_FLOWCTRL_DISABLE;
  cfg.source_clk = UART_SCLK_APB;
  uart_driver_install(MIDI, 256, 0, 0, nullptr, 0);
  uart_param_config(MIDI, &cfg);
  uart_set_pin(MIDI, pin, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE);
}

void midiSend(const uint8_t* b, size_t n) { if (n) uart_write_bytes(MIDI, b, n); }
