cmake_minimum_required(VERSION 3.22.1)
project(antidetect_gpu_spoofer LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Modular shared library loaded into target Android processes (arm64-v8a / x86_64)
add_library(antidetect_gpu SHARED
    src/gpu_config.cpp
    src/extension_filter.cpp
    src/gles_hook.cpp
    src/egl_hook.cpp
    src/vulkan_hook.cpp
    src/zygisk_entry.cpp
)

target_include_directories(antidetect_gpu PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

find_library(log-lib log)
find_library(dl-lib dl)

target_link_libraries(antidetect_gpu
    ${log-lib}
    ${dl-lib}
)

target_compile_options(antidetect_gpu PRIVATE -O2 -fvisibility=hidden -Wall -Wextra)
