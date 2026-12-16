// AntiDetectEmulator — Native Mobile GPU Spoofer (OpenGL ES + Vulkan)
// Reads dynamic Guest Mobile GPU profile from /data/local/tmp/antidetect_gpu.json (Zero Hardcoding)
// Intended for Zygisk PLT/GOT hook integration (libGLESv2.so + libvulkan.so).

#include <android/log.h>
#include <cstdint>
#include <cstring>
#include <fstream>
#include <sstream>
#include <string>

#define LOG_TAG "AntiDetectGPU"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, LOG_TAG, __VA_ARGS__)

namespace antidetect {

constexpr uint32_t GL_VENDOR_ENUM = 0x1F00;
constexpr uint32_t GL_RENDERER_ENUM = 0x1F01;
constexpr uint32_t GL_VERSION_ENUM = 0x1F02;
constexpr uint32_t GL_SHADING_LANGUAGE_VERSION_ENUM = 0x8B8C;

struct MobileGpuConfig {
    std::string gl_vendor;
    std::string gl_renderer;
    std::string gl_version;
    std::string glsl_version;
    std::string vulkan_device_name;
    uint32_t vulkan_vendor_id = 0;
    uint32_t vulkan_device_id = 0;
    uint32_t vulkan_device_type = 1;  // VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU
    bool loaded = false;
};

static MobileGpuConfig g_cfg;

static std::string extract_json_string(const std::string& json, const std::string& key) {
    const std::string needle = "\"" + key + "\"";
    auto pos = json.find(needle);
    if (pos == std::string::npos) return {};
    pos = json.find(':', pos + needle.size());
    if (pos == std::string::npos) return {};
    pos = json.find('"', pos);
    if (pos == std::string::npos) return {};
    auto end = json.find('"', pos + 1);
    if (end == std::string::npos) return {};
    return json.substr(pos + 1, end - pos - 1);
}

static uint32_t extract_json_uint(const std::string& json, const std::string& key) {
    const std::string needle = "\"" + key + "\"";
    auto pos = json.find(needle);
    if (pos == std::string::npos) return 0;
    pos = json.find(':', pos + needle.size());
    if (pos == std::string::npos) return 0;
    while (pos + 1 < json.size() && (json[pos + 1] == ' ' || json[pos + 1] == '\t')) ++pos;
    return static_cast<uint32_t>(std::strtoul(json.c_str() + pos + 1, nullptr, 10));
}

bool load_runtime_config(const char* path = "/data/local/tmp/antidetect_gpu.json") {
    std::ifstream ifs(path);
    if (!ifs.is_open()) return false;
    std::stringstream ss;
    ss << ifs.rdbuf();
    const std::string body = ss.str();

    g_cfg.gl_vendor = extract_json_string(body, "gl_vendor");
    g_cfg.gl_renderer = extract_json_string(body, "gl_renderer");
    g_cfg.gl_version = extract_json_string(body, "gl_version");
    g_cfg.glsl_version = extract_json_string(body, "glsl_version");
    g_cfg.vulkan_device_name = extract_json_string(body, "vulkan_device_name");
    g_cfg.vulkan_vendor_id = extract_json_uint(body, "vulkan_vendor_id");
    g_cfg.vulkan_device_id = extract_json_uint(body, "vulkan_device_id");
    g_cfg.vulkan_device_type = extract_json_uint(body, "vulkan_device_type");
    g_cfg.loaded = !g_cfg.gl_renderer.empty();
    if (g_cfg.loaded) {
        LOGI("Loaded Mobile GPU profile: %s / %s (Vulkan vendor=0x%X)",
             g_cfg.gl_vendor.c_str(), g_cfg.gl_renderer.c_str(), g_cfg.vulkan_vendor_id);
    }
    return g_cfg.loaded;
}

// --- OpenGL ES Hook (libGLESv2.so -> glGetString) ---
using glGetString_t = const unsigned char* (*)(uint32_t);
static glGetString_t orig_glGetString = nullptr;

extern "C" __attribute__((visibility("default")))
const unsigned char* hooked_glGetString(uint32_t name) {
    if (g_cfg.loaded) {
        if (name == GL_VENDOR_ENUM && !g_cfg.gl_vendor.empty())
            return reinterpret_cast<const unsigned char*>(g_cfg.gl_vendor.c_str());
        if (name == GL_RENDERER_ENUM && !g_cfg.gl_renderer.empty())
            return reinterpret_cast<const unsigned char*>(g_cfg.gl_renderer.c_str());
        if (name == GL_VERSION_ENUM && !g_cfg.gl_version.empty())
            return reinterpret_cast<const unsigned char*>(g_cfg.gl_version.c_str());
        if (name == GL_SHADING_LANGUAGE_VERSION_ENUM && !g_cfg.glsl_version.empty())
            return reinterpret_cast<const unsigned char*>(g_cfg.glsl_version.c_str());
    }
    return orig_glGetString ? orig_glGetString(name) : nullptr;
}

// --- Vulkan Hook (libvulkan.so -> vkGetPhysicalDeviceProperties) ---
struct VkPhysicalDevicePropertiesCompat {
    uint32_t apiVersion;
    uint32_t driverVersion;
    uint32_t vendorID;
    uint32_t deviceID;
    uint32_t deviceType;
    char deviceName[256];
};

using vkGetPhysicalDeviceProperties_t = void (*)(void*, VkPhysicalDevicePropertiesCompat*);
static vkGetPhysicalDeviceProperties_t orig_vkGetPhysicalDeviceProperties = nullptr;

extern "C" __attribute__((visibility("default")))
void hooked_vkGetPhysicalDeviceProperties(void* physicalDevice, VkPhysicalDevicePropertiesCompat* props) {
    if (orig_vkGetPhysicalDeviceProperties) {
        orig_vkGetPhysicalDeviceProperties(physicalDevice, props);
    }
    if (g_cfg.loaded && props != nullptr) {
        if (g_cfg.vulkan_vendor_id != 0) props->vendorID = g_cfg.vulkan_vendor_id;
        if (g_cfg.vulkan_device_id != 0) props->deviceID = g_cfg.vulkan_device_id;
        props->deviceType = g_cfg.vulkan_device_type;
        if (!g_cfg.vulkan_device_name.empty()) {
            std::strncpy(props->deviceName, g_cfg.vulkan_device_name.c_str(), sizeof(props->deviceName) - 1);
            props->deviceName[sizeof(props->deviceName) - 1] = '\0';
        }
    }
}

}  // namespace antidetect

