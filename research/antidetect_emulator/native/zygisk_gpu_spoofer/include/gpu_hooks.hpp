#pragma once

#include <cstdint>

namespace antidetect {

struct VkPhysicalDevicePropertiesCompat {
    uint32_t apiVersion;
    uint32_t driverVersion;
    uint32_t vendorID;
    uint32_t deviceID;
    uint32_t deviceType;
    char deviceName[256];
};

struct VkPhysicalDeviceProperties2Compat {
    uint32_t sType;
    void* pNext;
    VkPhysicalDevicePropertiesCompat properties;
};

void set_orig_gl_get_string(void* fn);
void set_orig_egl_query_string(void* fn);
void set_orig_vk_get_properties(void* fn);
void set_orig_vk_get_properties2(void* fn);

}  // namespace antidetect

extern "C" {
const unsigned char* hooked_glGetString(uint32_t name);
const char* hooked_eglQueryString(void* dpy, int32_t name);
void hooked_vkGetPhysicalDeviceProperties(void* physicalDevice, antidetect::VkPhysicalDevicePropertiesCompat* props);
void hooked_vkGetPhysicalDeviceProperties2(void* physicalDevice, antidetect::VkPhysicalDeviceProperties2Compat* props2);
bool antidetect_gpu_init(const char* config_path);
void antidetect_gpu_register_originals(void* orig_gl, void* orig_vk);
void antidetect_gpu_register_originals_v2(void* orig_gl, void* orig_egl, void* orig_vk, void* orig_vk2);
}

