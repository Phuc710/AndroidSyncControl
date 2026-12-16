cmake_minimum_required(VERSION 3.22.1)
project(antidetect_gpu_spoofer LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Build shared library loaded by Zygisk into target app processes (arm64-v8a / x86_64)
add_library(antidetect_gpu SHARED
    src/gpu_hook.cpp
)

find_library(log-lib log)
find_library(dl-lib dl)

target_link_libraries(antidetect_gpu
    ${log-lib}
    ${dl-lib}
)

target_compile_options(antidetect_gpu PRIVATE -O2 -fvisibility=hidden -Wall -Wextra)

