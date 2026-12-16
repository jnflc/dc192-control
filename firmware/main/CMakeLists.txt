idf_component_register(
    SRCS main.cpp commands.cpp status.cpp config.cpp blog.cpp image.cpp link_parser.cpp link.cpp midi.cpp
         net.cpp http.cpp args.cpp live.cpp ble.cpp ota.cpp util.cpp
    INCLUDE_DIRS .
    EMBED_FILES index.html
    PRIV_REQUIRES app_update bootloader_support bt esp_adc esp_driver_gpio esp_driver_uart esp_eth esp_event
                  esp_http_server esp_netif esp_partition esp_rom esp_timer esp_wifi lwip nvs_flash soc)
target_compile_definitions(${COMPONENT_LIB} PRIVATE FW_VERSION="${PROJECT_VER}")
target_compile_options(${COMPONENT_LIB} PRIVATE -Wall -Wextra -Werror)
if(DC192_KEEP_USB)
    target_compile_definitions(${COMPONENT_LIB} PRIVATE DC192_KEEP_USB=1)
endif()
