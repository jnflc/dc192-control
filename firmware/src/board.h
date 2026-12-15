#pragma once
// Board-specific pins. The DC-192 front "USB PORT" is RS-485 on the USB D+/D- wires, so the bridge
// plugs its own native-USB connector into the console and drives the USB pads as plain GPIOs.
#include <sdkconfig.h>

#if CONFIG_IDF_TARGET_ESP32S3
  #define BOARD_NAME "ESP32-S3"
  #define BOARD_KEY "s3"                  // firmware file dc192-bridge-s3-*.bin
  static const int PIN_USB_DM = 19;       // native USB D-  -> console B
  static const int PIN_USB_DP = 20;       // native USB D+  -> console A
  static const int PIN_BOOT_BTN = 0;
  static const int DEFAULT_MIDI_PIN = 17;
  #define HAS_SERIAL_CONSOLE 1            // second USB port (CH343 UART) for the PC
  #define HAS_PSRAM_IMAGE 1
  #define HAS_LEVEL_ADC 1
#elif CONFIG_IDF_TARGET_ESP32C3
  #define BOARD_NAME "ESP32-C3"
  #define BOARD_KEY "c3"
  static const int PIN_USB_DM = 18;
  static const int PIN_USB_DP = 19;
  static const int PIN_BOOT_BTN = 9;
  static const int DEFAULT_MIDI_PIN = 0;  // not GPIO21: the ROM bootloader prints on U0TXD at power-up
  #define HAS_SERIAL_CONSOLE 0            // the only USB connector is plugged into the console
  #define HAS_PSRAM_IMAGE 0
  #define HAS_LEVEL_ADC 0
#else
  #error "Unsupported chip: use ESP32-S3 or ESP32-C3 (native USB pads needed)"
#endif
