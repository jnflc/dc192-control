#pragma once
// Settings store in memory, see host_test.cpp.
#include <stddef.h>
#include <stdint.h>
typedef int esp_err_t;
typedef uint32_t nvs_handle_t;
enum { ESP_OK = 0, ESP_FAIL = -1, ESP_ERR_NVS_NOT_FOUND = 0x1102 };
enum nvs_open_mode_t { NVS_READONLY, NVS_READWRITE };
const char* esp_err_to_name(esp_err_t e);
esp_err_t nvs_open(const char* space, nvs_open_mode_t mode, nvs_handle_t* h);
void nvs_close(nvs_handle_t h);
esp_err_t nvs_get_str(nvs_handle_t h, const char* k, char* out, size_t* n);
esp_err_t nvs_set_str(nvs_handle_t h, const char* k, const char* v);
esp_err_t nvs_get_u8(nvs_handle_t h, const char* k, uint8_t* v);
esp_err_t nvs_set_u8(nvs_handle_t h, const char* k, uint8_t v);
esp_err_t nvs_get_i32(nvs_handle_t h, const char* k, int32_t* v);
esp_err_t nvs_set_i32(nvs_handle_t h, const char* k, int32_t v);
esp_err_t nvs_erase_all(nvs_handle_t h);
esp_err_t nvs_commit(nvs_handle_t h);
