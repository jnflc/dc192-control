# DC-192 Bridge firmware (native ESP-IDF). Build both boards with: python build.py
cmake_minimum_required(VERSION 3.22)
set(PROJECT_VER "4.0.0")   # the version the apps see (marker DC192-FW:<version>:<board>;)
include($ENV{IDF_PATH}/tools/cmake/project.cmake)
idf_build_set_property(MINIMAL_BUILD ON)
idf_build_set_property(DEPENDENCIES_LOCK "${CMAKE_CURRENT_LIST_DIR}/dependencies.lock.${IDF_TARGET}")
project(dc192-bridge)
