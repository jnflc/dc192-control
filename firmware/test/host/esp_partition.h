#pragma once
// Flash in memory, see host_test.cpp.
#include "nvs.h"
struct esp_partition_t { size_t size; };
typedef int esp_partition_mmap_handle_t;
enum { ESP_PARTITION_TYPE_DATA, ESP_PARTITION_SUBTYPE_DATA_SPIFFS, ESP_PARTITION_MMAP_DATA };
const esp_partition_t* esp_partition_find_first(int type, int subtype, const char* label);
esp_err_t esp_partition_mmap(const esp_partition_t* p, size_t at, size_t n, int kind, const void** out, esp_partition_mmap_handle_t* h);
esp_err_t esp_partition_erase_range(const esp_partition_t* p, size_t at, size_t n);
esp_err_t esp_partition_write(const esp_partition_t* p, size_t at, const void* b, size_t n);
