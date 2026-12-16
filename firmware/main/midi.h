#pragma once
#include <stddef.h>
#include <stdint.h>

// DIN MIDI output, 31250 baud 8N1.
void midiBegin(int pin);
void midiSend(const uint8_t* b, size_t n);   // returns at once; the UART FIFO (128 bytes) sends in the background
