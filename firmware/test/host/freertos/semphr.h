#pragma once
// One thread only: nothing to wait for.
typedef int* SemaphoreHandle_t;
#define portMAX_DELAY 0
inline SemaphoreHandle_t xSemaphoreCreateRecursiveMutex() { static int m; return &m; }
inline SemaphoreHandle_t xSemaphoreCreateBinary() { static int m; return &m; }
inline int xSemaphoreTakeRecursive(SemaphoreHandle_t, int) { return 1; }
inline int xSemaphoreGiveRecursive(SemaphoreHandle_t) { return 1; }
inline int xSemaphoreTake(SemaphoreHandle_t, int) { return 1; }
inline int xSemaphoreGive(SemaphoreHandle_t) { return 1; }
inline int xSemaphoreGiveFromISR(SemaphoreHandle_t, int*) { return 1; }
