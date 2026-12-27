#pragma once

#include <cstdint>
#include <string>

namespace antidetect {

struct MobileGpuConfig {
    std::string gl_vendor;
    std::string gl_renderer;
    std::string gl_version;
    std::string glsl_version;
    std::string vulkan_device_name;
    uint32_t vulkan_vendor_id = 0;
    uint32_t vulkan_device_id = 0;
    uint32_t vulkan_device_type = 1;  // VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU
};

bool load_runtime_config(const char* path = "/data/local/tmp/antidetect_gpu.json");
bool is_config_loaded();
const MobileGpuConfig& get_gpu_config();

}  // namespace antidetect

