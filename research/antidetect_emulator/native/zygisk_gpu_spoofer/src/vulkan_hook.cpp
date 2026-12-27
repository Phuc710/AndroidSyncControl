#include "gpu_config.hpp"
#include "gpu_hooks.hpp"

#include <cstring>
#include <dlfcn.h>

namespace antidetect {

using vkGetPhysicalDeviceProperties_t = void (*)(void*, VkPhysicalDevicePropertiesCompat*);
using vkGetPhysicalDeviceProperties2_t = void (*)(void*, VkPhysicalDeviceProperties2Compat*);

static vkGetPhysicalDeviceProperties_t g_orig_vkProps = nullptr;
static vkGetPhysicalDeviceProperties2_t g_orig_vkProps2 = nullptr;

void set_orig_vk_get_properties(void* fn) {
    if (fn) g_orig_vkProps = reinterpret_cast<vkGetPhysicalDeviceProperties_t>(fn);
}

void set_orig_vk_get_properties2(void* fn) {
    if (fn) g_orig_vkProps2 = reinterpret_cast<vkGetPhysicalDeviceProperties2_t>(fn);
}

static void patch_vk_properties(VkPhysicalDevicePropertiesCompat* props) {
    if (!is_config_loaded() || props == nullptr) return;
    const auto& cfg = get_gpu_config();
    if (cfg.vulkan_vendor_id != 0) props->vendorID = cfg.vulkan_vendor_id;
    if (cfg.vulkan_device_id != 0) props->deviceID = cfg.vulkan_device_id;
    props->deviceType = cfg.vulkan_device_type;
    if (!cfg.vulkan_device_name.empty()) {
        std::strncpy(props->deviceName, cfg.vulkan_device_name.c_str(), sizeof(props->deviceName) - 1);
        props->deviceName[sizeof(props->deviceName) - 1] = '\0';
    }
}

}  // namespace antidetect

extern "C" __attribute__((visibility("default")))
void hooked_vkGetPhysicalDeviceProperties(void* physicalDevice, antidetect::VkPhysicalDevicePropertiesCompat* props) {
    using namespace antidetect;
    if (!g_orig_vkProps) {
        g_orig_vkProps = reinterpret_cast<vkGetPhysicalDeviceProperties_t>(
            dlsym(RTLD_NEXT, "vkGetPhysicalDeviceProperties"));
    }
    if (g_orig_vkProps) g_orig_vkProps(physicalDevice, props);
    patch_vk_properties(props);
}

extern "C" __attribute__((visibility("default")))
void hooked_vkGetPhysicalDeviceProperties2(void* physicalDevice, antidetect::VkPhysicalDeviceProperties2Compat* props2) {
    using namespace antidetect;
    if (!g_orig_vkProps2) {
        g_orig_vkProps2 = reinterpret_cast<vkGetPhysicalDeviceProperties2_t>(
            dlsym(RTLD_NEXT, "vkGetPhysicalDeviceProperties2"));
    }
    if (g_orig_vkProps2) g_orig_vkProps2(physicalDevice, props2);
    if (props2 != nullptr) patch_vk_properties(&props2->properties);
}

